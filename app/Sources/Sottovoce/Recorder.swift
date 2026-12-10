import AVFoundation
import Accelerate
import CoreAudio

struct AudioInputDevice: Identifiable, Hashable {
    let id: AudioDeviceID
    let uid: String
    let name: String
}

/// Microphone recording. Audio is converted to 16 kHz mono on the fly, which is exactly the format the server
/// decodes to, and keeps uploads small.
///
/// An input-only capture session avoids AVAudioEngine's hardware-format negotiation on inputNode.
/// Keep the microphone warm between takes (or continuously in always-on mode) and retain a short preroll.
final class Recorder: NSObject, AVCaptureAudioDataOutputSampleBufferDelegate {
    /// Result of stopping a take: always carries the full recording as a safety fallback, plus the
    /// uncommitted tail when background VAD chunking already dispatched earlier speech segments.
    struct StopResult {
        let fullWav: Data
        let totalSeconds: Double
        /// True when one or more segments were already cut and sent via `onSpeechSegment` during this take
        let hadBackgroundSegments: Bool
        /// Audio remaining after the last background cut (nil when no cut happened or no speech remains)
        let tailWav: Data?
        let tailSeconds: Double
    }

    /// Mean square, audio duration and take ID for each buffer, delivered on the main thread
    var onAudioLevel: ((Double, TimeInterval, Int) -> Void)?
    /// Complete WAV segment cut at a natural silence pause while recording, delivered on the main thread
    var onSpeechSegment: ((Data, Int) -> Void)?

    private let queue = DispatchQueue(label: "sottovoce.recorder")
    private let captureQueue = DispatchQueue(label: "sottovoce.audio-capture")
    /// Serial WAV encoder queue so background VAD segments always reach the main thread strictly before `stop()`
    private let encodeQueue = DispatchQueue(label: "sottovoce.wav-encode", qos: .userInitiated)
    private static let sampleRate = 16_000.0
    private let warmSeconds: TimeInterval = 120
    private let prerollSeconds: Double = 0.3

    // Accessed only on queue
    private var session: AVCaptureSession?
    private var alwaysOn = false
    private var idleStop: DispatchWorkItem?

    // Guarded by lock. Never call into the capture session while holding it.
    private let lock = NSLock()
    private var requestedTake: Int?
    private var recordingTake: Int?
    private var activeOutput: AVCaptureAudioDataOutput?
    private var samples: [Float] = []
    private var preroll: [Float] = []

    // Adaptive VAD chunking state (guarded by lock)
    private var vadEnabled = false
    private var committedCount = 0
    private var segmentCount = 0
    private var noiseFloor: Double = 0.0002
    private var segmentSpeech: TimeInterval = 0
    private var segmentSilence: TimeInterval = 0
    private static let minChunkSeconds: Double = 2.8
    private static let minSegmentSpeech: TimeInterval = 0.6
    private static let pauseToCutSeconds: TimeInterval = 0.42
    private static let cutBackoffSamples = Int(0.15 * sampleRate)
    private static let overlapSilenceSamples = Int(0.10 * sampleRate)

    /// Prepare without opening the microphone unless always-on is enabled
    func prepare(deviceUID: String, alwaysOn: Bool) {
        queue.async { [self] in
            self.alwaysOn = alwaysOn
            guard let session = try? captureSession(uid: deviceUID) else { return }
            if alwaysOn {
                if !session.isRunning { session.startRunning() }
            } else if lock.withLock({ requestedTake == nil }) {
                scheduleIdleStop()
            }
        }
    }

    /// An empty deviceUID follows the system default input.
    /// When `enableVAD` is true, completed phrases followed by a clear silence pause are emitted through
    /// `onSpeechSegment` so ASR runs while the user is still speaking.
    func start(deviceUID: String, take: Int, enableVAD: Bool = false, completion: @escaping (Error?) -> Void) {
        lock.withLock { requestedTake = take }
        queue.async { [self] in
            guard lock.withLock({ requestedTake == take }) else { return }
            let error: Error?
            do {
                let session = try captureSession(uid: deviceUID)
                let warm = session.isRunning
                let stillRequested = lock.withLock {
                    guard requestedTake == take else { return false }
                    samples = warm ? preroll : []
                    recordingTake = take
                    vadEnabled = enableVAD
                    committedCount = 0
                    segmentCount = 0
                    noiseFloor = 0.0002
                    segmentSpeech = 0
                    segmentSilence = 0
                    return true
                }
                guard stillRequested else { return }
                idleStop?.cancel()
                if !warm { session.startRunning() }
                error = session.isRunning ? nil : RecorderError(String(localized: "Microphone failed to start"))
            } catch let setupError {
                error = setupError
            }
            DispatchQueue.main.async { completion(error) }
        }
    }

    /// Finish from buffered audio, without waiting for a hardware call on the session queue
    func stop(completion: @escaping (StopResult) -> Void) {
        let state = takeSamples()
        queue.async { [self] in scheduleIdleStop() }
        encodeQueue.async {
            let fullWav = Self.wav(state.full[...])
            let totalSeconds = Double(state.full.count) / Self.sampleRate
            let tailWav: Data?
            let tailSeconds: Double
            if let tail = state.tail, !tail.isEmpty {
                tailWav = Self.wav(tail[...])
                tailSeconds = Double(tail.count) / Self.sampleRate
            } else {
                tailWav = nil
                tailSeconds = 0
            }
            let result = StopResult(
                fullWav: fullWav,
                totalSeconds: totalSeconds,
                hadBackgroundSegments: state.hadSegments,
                tailWav: tailWav,
                tailSeconds: tailSeconds
            )
            DispatchQueue.main.async { completion(result) }
        }
    }

    func cancel(resetSession: Bool) {
        _ = takeSamples()
        queue.async { [self] in
            if resetSession {
                // A session that started but didn't produce audio should be rebuilt on the next attempt.
                tearDownSession()
            } else {
                scheduleIdleStop()
            }
        }
    }

    /// Snapshot the last maxSeconds and total duration for live preview
    func snapshot(maxSeconds: Double) -> (wav: Data, total: Double)? {
        let snap: (ArraySlice<Float>, Double)? = lock.withLock {
            guard recordingTake != nil else { return nil }
            return (samples.suffix(Int(maxSeconds * Self.sampleRate)), Double(samples.count) / Self.sampleRate)
        }
        guard let (tail, total) = snap else { return nil }
        return (Self.wav(tail), total)
    }

    private func takeSamples() -> (full: [Float], tail: [Float]?, hadSegments: Bool) {
        lock.withLock {
            requestedTake = nil
            recordingTake = nil
            let full = samples
            let hadSegments = segmentCount > 0
            // Only send the trailing slice if it actually contains speech; trailing silence after a fresh
            // pause cut needs no extra ASR call at all
            let tail: [Float]?
            if hadSegments, committedCount < full.count, segmentSpeech >= 0.15 {
                tail = Array(full[committedCount...])
            } else {
                tail = nil
            }
            samples = []
            preroll = []
            vadEnabled = false
            committedCount = 0
            segmentCount = 0
            segmentSpeech = 0
            segmentSilence = 0
            return (full, tail, hadSegments)
        }
    }

    private func scheduleIdleStop() {
        idleStop?.cancel()
        guard session?.isRunning == true, !alwaysOn else { return }
        let item = DispatchWorkItem { [weak self] in
            guard let self, !self.alwaysOn, self.lock.withLock({ self.requestedTake == nil }) else { return }
            self.session?.stopRunning()
            self.lock.withLock { self.preroll = [] }
        }
        idleStop = item
        queue.asyncAfter(deadline: .now() + warmSeconds, execute: item)
    }

    /// Resolve the device again for each take, including after a default-device change or reconnection
    private func captureSession(uid: String) throws -> AVCaptureSession {
        let selected = uid.isEmpty ? nil : AVCaptureDevice(uniqueID: uid)
        let device = selected?.isConnected == true ? selected : AVCaptureDevice.default(for: .audio)
        if let device, let session, let input = session.inputs.first as? AVCaptureDeviceInput,
           input.device.isConnected, input.device.uniqueID == device.uniqueID { return session }

        tearDownSession()
        guard let device else { throw RecorderError(String(localized: "No microphone available")) }

        let session = AVCaptureSession()
        let input = try AVCaptureDeviceInput(device: device)
        let output = AVCaptureAudioDataOutput()
        output.audioSettings = [
            AVFormatIDKey: kAudioFormatLinearPCM,
            AVSampleRateKey: Self.sampleRate,
            AVNumberOfChannelsKey: 1,
            AVLinearPCMBitDepthKey: 32,
            AVLinearPCMIsFloatKey: true,
        ]
        guard session.canAddInput(input), session.canAddOutput(output) else {
            throw RecorderError(String(localized: "Microphone failed to start"))
        }
        output.setSampleBufferDelegate(self, queue: captureQueue)
        session.addInput(input)
        session.addOutput(output)
        self.session = session
        lock.withLock { activeOutput = output }
        return session
    }

    private func tearDownSession() {
        idleStop?.cancel()
        lock.withLock {
            activeOutput = nil
            preroll = []
        }
        if session?.isRunning == true { session?.stopRunning() }
        session = nil
    }

    func captureOutput(_ output: AVCaptureOutput, didOutput sampleBuffer: CMSampleBuffer, from connection: AVCaptureConnection) {
        guard sampleBuffer.numSamples > 0,
              let format = sampleBuffer.formatDescription?.audioStreamBasicDescription,
              format.mFormatID == kAudioFormatLinearPCM, format.mFormatFlags & kAudioFormatFlagIsFloat != 0,
              format.mFormatFlags & kAudioFormatFlagIsBigEndian == 0,
              format.mBitsPerChannel == 32, format.mChannelsPerFrame == 1,
              format.mSampleRate == Self.sampleRate else { return }
        _ = try? sampleBuffer.withAudioBufferList { buffers, _ in
            guard let buffer = buffers.first, let data = buffer.mData,
                  Int(buffer.mDataByteSize) >= sampleBuffer.numSamples * MemoryLayout<Float>.stride else { return }
            append(UnsafeBufferPointer(start: data.assumingMemoryBound(to: Float.self), count: sampleBuffer.numSamples),
                   from: output)
        }
    }

    private func append(_ chunk: UnsafeBufferPointer<Float>, from output: AVCaptureOutput) {
        guard let base = chunk.baseAddress, !chunk.isEmpty else { return }
        var sumSq: Float = 0
        vDSP_svesq(base, 1, &sumSq, vDSP_Length(chunk.count))
        let meanSquare = Double(sumSq) / Double(chunk.count)
        let duration = Double(chunk.count) / Self.sampleRate

        let (take, cutSegment): (Int?, [Float]?) = lock.withLock {
            guard activeOutput === output else { return (nil, nil) }
            if let recordingTake {
                samples.append(contentsOf: chunk)
                var emitted: [Float]? = nil
                if vadEnabled {
                    // Track ambient noise floor conservatively so fan/AC hum doesn't block silence detection
                    if meanSquare < noiseFloor {
                        noiseFloor = 0.85 * noiseFloor + 0.15 * meanSquare
                    } else if meanSquare < noiseFloor * 3.0 {
                        noiseFloor = 0.99 * noiseFloor + 0.01 * meanSquare
                    }
                    noiseFloor = min(max(noiseFloor, 1e-5), 0.0008)

                    let speechThresh = max(0.001, noiseFloor * 6.0)
                    let silenceThresh = max(0.00025, noiseFloor * 2.5)
                    if meanSquare >= speechThresh {
                        segmentSpeech += duration
                        segmentSilence = 0
                    } else if meanSquare < silenceThresh {
                        segmentSilence += duration
                    } else {
                        segmentSilence = 0
                    }

                    let pendingSeconds = Double(samples.count - committedCount) / Self.sampleRate
                    if pendingSeconds >= Self.minChunkSeconds,
                       segmentSpeech >= Self.minSegmentSpeech,
                       segmentSilence >= Self.pauseToCutSeconds {
                        let minEnd = committedCount + Int(Self.sampleRate)
                        let cut = max(minEnd, samples.count - Self.cutBackoffSamples)
                        if cut <= samples.count, cut > committedCount {
                            emitted = Array(samples[committedCount..<cut])
                            // Overlap 100 ms of leading silence into the next segment so initial consonants stay intact
                            committedCount = max(committedCount, cut - Self.overlapSilenceSamples)
                            segmentCount += 1
                            segmentSpeech = 0
                            segmentSilence = 0
                        }
                    }
                }
                return (recordingTake, emitted)
            }
            preroll.append(contentsOf: chunk)
            let keep = Int(prerollSeconds * Self.sampleRate)
            if preroll.count > keep { preroll.removeFirst(preroll.count - keep) }
            return (nil, nil)
        }
        guard let take else { return }

        if let cutSegment {
            encodeQueue.async { [weak self] in
                let wav = Self.wav(cutSegment[...])
                DispatchQueue.main.async { [weak self] in self?.onSpeechSegment?(wav, take) }
            }
        }
        DispatchQueue.main.async { [weak self] in self?.onAudioLevel?(meanSquare, duration, take) }
    }

    /// Encode Float32 samples as 16-bit PCM WAV using Accelerate/vDSP
    static func wav(_ pcm: ArraySlice<Float>) -> Data {
        let rate = UInt32(sampleRate)
        let count = pcm.count
        let dataSize = UInt32(count * 2)
        var d = Data(capacity: 44 + Int(dataSize))
        func u32(_ v: UInt32) { withUnsafeBytes(of: v.littleEndian) { d.append(contentsOf: $0) } }
        func u16(_ v: UInt16) { withUnsafeBytes(of: v.littleEndian) { d.append(contentsOf: $0) } }
        d.append(contentsOf: Array("RIFF".utf8)); u32(36 + dataSize)
        d.append(contentsOf: Array("WAVE".utf8))
        d.append(contentsOf: Array("fmt ".utf8)); u32(16); u16(1); u16(1); u32(rate); u32(rate * 2); u16(2); u16(16)
        d.append(contentsOf: Array("data".utf8)); u32(dataSize)
        guard count > 0 else { return d }
        var scaled = [Float](repeating: 0, count: count)
        var ints = [Int16](repeating: 0, count: count)
        var lo: Float = -1
        var hi: Float = 1
        var scale = Float(Int16.max)
        pcm.withUnsafeBufferPointer { src in
            guard let base = src.baseAddress else { return }
            vDSP_vclip(base, 1, &lo, &hi, &scaled, 1, vDSP_Length(count))
            vDSP_vsmul(scaled, 1, &scale, &scaled, 1, vDSP_Length(count))
            vDSP_vfix16(scaled, 1, &ints, 1, vDSP_Length(count))
        }
        ints.withUnsafeBytes { d.append(contentsOf: $0) }
        return d
    }

    /// Enumerate all audio devices with input channels
    static func inputDevices() -> [AudioInputDevice] {
        var addr = AudioObjectPropertyAddress(mSelector: kAudioHardwarePropertyDevices,
                                              mScope: kAudioObjectPropertyScopeGlobal,
                                              mElement: kAudioObjectPropertyElementMain)
        var size: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(AudioObjectID(kAudioObjectSystemObject), &addr, 0, nil, &size) == noErr else { return [] }
        var ids = [AudioDeviceID](repeating: 0, count: Int(size) / MemoryLayout<AudioDeviceID>.size)
        guard AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &addr, 0, nil, &size, &ids) == noErr else { return [] }

        return ids.compactMap { id in
            guard inputChannels(id) > 0,
                  let uid = stringProperty(id, kAudioDevicePropertyDeviceUID),
                  let name = stringProperty(id, kAudioObjectPropertyName) else { return nil }
            return AudioInputDevice(id: id, uid: uid, name: name)
        }
    }

    private static func inputChannels(_ id: AudioDeviceID) -> Int {
        var addr = AudioObjectPropertyAddress(mSelector: kAudioDevicePropertyStreamConfiguration,
                                              mScope: kAudioDevicePropertyScopeInput,
                                              mElement: kAudioObjectPropertyElementMain)
        var size: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(id, &addr, 0, nil, &size) == noErr, size > 0 else { return 0 }
        let raw = UnsafeMutableRawPointer.allocate(byteCount: Int(size), alignment: MemoryLayout<AudioBufferList>.alignment)
        defer { raw.deallocate() }
        guard AudioObjectGetPropertyData(id, &addr, 0, nil, &size, raw) == noErr else { return 0 }
        let list = UnsafeMutableAudioBufferListPointer(raw.assumingMemoryBound(to: AudioBufferList.self))
        return list.reduce(0) { $0 + Int($1.mNumberChannels) }
    }

    private static func stringProperty(_ id: AudioDeviceID, _ selector: AudioObjectPropertySelector) -> String? {
        var addr = AudioObjectPropertyAddress(mSelector: selector,
                                              mScope: kAudioObjectPropertyScopeGlobal,
                                              mElement: kAudioObjectPropertyElementMain)
        var value: Unmanaged<CFString>?
        var size = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
        guard AudioObjectGetPropertyData(id, &addr, 0, nil, &size, &value) == noErr,
              let s = value?.takeRetainedValue() else { return nil }
        return s as String
    }
}

struct RecorderError: LocalizedError {
    let message: String
    init(_ message: String) { self.message = message }
    var errorDescription: String? { message }
}
