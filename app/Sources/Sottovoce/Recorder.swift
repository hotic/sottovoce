import AVFoundation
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
    /// Live level (0...1), audio duration and take ID, delivered on the main thread
    var onLevel: ((Float, TimeInterval, Int) -> Void)?

    private let queue = DispatchQueue(label: "sottovoce.recorder")
    private let captureQueue = DispatchQueue(label: "sottovoce.audio-capture")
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

    /// An empty deviceUID follows the system default input
    func start(deviceUID: String, take: Int, completion: @escaping (Error?) -> Void) {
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
    func stop(completion: @escaping (Data, Double) -> Void) {
        let pcm = takeSamples()
        queue.async { [self] in scheduleIdleStop() }
        DispatchQueue.global(qos: .userInitiated).async {
            let wav = Self.wav(pcm[...])
            let seconds = Double(pcm.count) / Self.sampleRate
            DispatchQueue.main.async { completion(wav, seconds) }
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

    private func takeSamples() -> [Float] {
        lock.withLock {
            requestedTake = nil
            recordingTake = nil
            let pcm = samples
            samples = []
            preroll = []
            return pcm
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
        let take: Int? = lock.withLock {
            guard activeOutput === output else { return nil }
            if let recordingTake {
                samples.append(contentsOf: chunk)
                return recordingTake
            }
            preroll.append(contentsOf: chunk)
            let keep = Int(prerollSeconds * Self.sampleRate)
            if preroll.count > keep { preroll.removeFirst(preroll.count - keep) }
            return nil
        }
        guard let take else { return }

        // RMS to dB, mapped to 0...1; below -50 dB counts as silence
        var sum: Float = 0
        for v in chunk { sum += v * v }
        let rms = sqrt(sum / Float(chunk.count))
        let db = 20 * log10(max(rms, 1e-6))
        let level = min(max((db + 50) / 50, 0), 1)
        let duration = Double(chunk.count) / Self.sampleRate
        DispatchQueue.main.async { [weak self] in self?.onLevel?(level, duration, take) }
    }

    /// Encode Float32 samples as 16-bit PCM WAV
    static func wav(_ pcm: ArraySlice<Float>) -> Data {
        let rate = UInt32(sampleRate)
        let dataSize = UInt32(pcm.count * 2)
        var d = Data(capacity: 44 + Int(dataSize))
        func u32(_ v: UInt32) { withUnsafeBytes(of: v.littleEndian) { d.append(contentsOf: $0) } }
        func u16(_ v: UInt16) { withUnsafeBytes(of: v.littleEndian) { d.append(contentsOf: $0) } }
        d.append(contentsOf: Array("RIFF".utf8)); u32(36 + dataSize)
        d.append(contentsOf: Array("WAVE".utf8))
        d.append(contentsOf: Array("fmt ".utf8)); u32(16); u16(1); u16(1); u32(rate); u32(rate * 2); u16(2); u16(16)
        d.append(contentsOf: Array("data".utf8)); u32(dataSize)
        var ints = [Int16](repeating: 0, count: pcm.count)
        for (i, v) in pcm.enumerated() { ints[i] = Int16(max(-1, min(1, v)) * Float(Int16.max)).littleEndian }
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
