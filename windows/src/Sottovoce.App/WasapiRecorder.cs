using System.Runtime.InteropServices;
using Sottovoce.Core;

namespace Sottovoce.App;

internal sealed record AudioInputDevice(string Id, string Name);

/// <summary>
/// Direct Windows WASAPI microphone recorder with zero third-party audio dependencies.
///
/// Owns all COM interfaces (`IMMDeviceEnumerator`, `IAudioClient`, `IAudioCaptureClient`) strictly on a
/// single dedicated MTA capture thread, keeping `GetBuffer`/`ReleaseBuffer` paired on that thread.
/// Uses shared-mode `AUTOCONVERTPCM` for direct 16 kHz mono 16-bit PCM capture, with clean fallback to
/// the endpoint mix format + `WavEncoder.ResampleToMono16k` if a driver rejects autoconvert.
/// </summary>
internal sealed class WasapiRecorder : IDisposable
{
    private const uint COINIT_MULTITHREADED = 0x0;
    private const int AUDCLNT_SHAREMODE_SHARED = 0;
    private const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
    private const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
    private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
    private const int AUDCLNT_S_BUFFER_EMPTY = 0x08890001;
    private const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);
    private const int E_ACCESSDENIED = unchecked((int)0x80070005);
    private const int DEVICE_STATE_ACTIVE = 0x00000001;
    private const int eCapture = 1;
    private const int eConsole = 0;
    private const int STGM_READ = 0;
    private const ushort WAVE_FORMAT_PCM = 1;
    private const ushort WAVE_FORMAT_IEEE_FLOAT = 3;
    private const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;

    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
    private static readonly Guid KSDATAFORMAT_SUBTYPE_PCM = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid PKEY_Device_FriendlyName_FmtId = new("A45C254E-DF1C-4EFD-8020-67D146A850E0");
    private const uint PKEY_Device_FriendlyName_Pid = 14;

    private readonly object _lock = new();
    private readonly VadChunker _chunker = new();
    private Thread? _captureThread;
    private CancellationTokenSource? _cts;
    private int _activeTake;
    private bool _enableVad;
    private bool _recording;

    public event Action<double, double, int>? AudioLevel;
    public event Action<byte[], int>? SpeechSegment;
    public event Action<string, int>? CaptureError;

    public static List<AudioInputDevice> ListInputDevices()
    {
        List<AudioInputDevice>? completed = null;
        bool finished = RunOnMta(() =>
        {
            var local = new List<AudioInputDevice>();
            IMMDeviceEnumerator? enumerator = null;
            IMMDeviceCollection? collection = null;
            try
            {
                enumerator = CreateEnumerator();
                if (enumerator.EnumAudioEndpoints(eCapture, DEVICE_STATE_ACTIVE, out collection) != 0 || collection == null)
                {
                    return;
                }
                collection.GetCount(out uint count);
                for (uint i = 0; i < count; i++)
                {
                    if (collection.Item(i, out IMMDevice? dev) != 0 || dev == null) continue;
                    try
                    {
                        dev.GetId(out string id);
                        string name = ReadFriendlyName(dev) ?? id;
                        local.Add(new AudioInputDevice(id, name));
                    }
                    finally { Marshal.ReleaseComObject(dev); }
                }
                // Publish completed snapshot atomically only after enumeration finishes.
                Volatile.Write(ref completed, local);
            }
            catch { }
            finally
            {
                if (collection != null) Marshal.ReleaseComObject(collection);
                if (enumerator != null) Marshal.ReleaseComObject(enumerator);
            }
        });
        return finished ? (Volatile.Read(ref completed) ?? []) : [];
    }

    public void Start(string deviceId, int take, bool enableVad)
    {
        if (!StopInternal())
        {
            EmitError(Strings.T("Previous microphone session is still closing", "上一次麦克风会话尚未关闭"), take);
            return;
        }
        lock (_lock)
        {
            _chunker.Reset();
            _activeTake = take;
            _enableVad = enableVad;
            _recording = true;
        }
        var cts = new CancellationTokenSource();
        CancellationToken token = cts.Token;
        _cts = cts;
        var thread = new Thread(() => CaptureLoop(deviceId, take, cts, token))
        {
            IsBackground = true,
            Name = "Sottovoce.WasapiCapture",
        };
        _captureThread = thread;
        thread.Start();
    }

    public (byte[] Wav, double TotalSeconds)? Snapshot(double maxSeconds)
    {
        lock (_lock)
        {
            return _chunker.Snapshot(maxSeconds);
        }
    }

    public StopCaptureResult Stop()
    {
        StopInternal();
        lock (_lock)
        {
            _recording = false;
            return _chunker.Finish();
        }
    }

    public void Cancel()
    {
        StopInternal();
        lock (_lock)
        {
            _recording = false;
            _chunker.Reset();
        }
    }

    public void Dispose() => StopInternal();

    private bool StopInternal()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts != null)
        {
            // Worker thread owns disposing `cts` in its finally block to avoid ObjectDisposedException races.
            try { cts.Cancel(); } catch { }
        }
        var thread = Volatile.Read(ref _captureThread);
        if (thread != null && thread.IsAlive)
        {
            if (!thread.Join(1000))
            {
                // Keep thread ownership so a new capture session cannot overlap a wedged driver thread.
                return false;
            }
        }
        Interlocked.CompareExchange(ref _captureThread, null, thread);
        return true;
    }

    private void CaptureLoop(string deviceId, int take, CancellationTokenSource ownedCts, CancellationToken ct)
    {
        int coInit = CoInitializeEx(IntPtr.Zero, COINIT_MULTITHREADED);
        bool shouldUninit = coInit is 0 or 1;
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        IntPtr mixFmtPtr = IntPtr.Zero;

        try
        {
            enumerator = CreateEnumerator();
            int hr = string.IsNullOrWhiteSpace(deviceId)
                ? enumerator.GetDefaultAudioEndpoint(eCapture, eConsole, out device)
                : enumerator.GetDevice(deviceId, out device);
            if (hr != 0 || device == null)
            {
                // Selected device may have been unplugged; fall back to system default.
                hr = enumerator.GetDefaultAudioEndpoint(eCapture, eConsole, out device);
            }
            if (hr != 0 || device == null)
            {
                EmitError(Strings.T("No microphone available", "没有可用的麦克风"), take);
                return;
            }

            Guid iidClient = IID_IAudioClient;
            hr = device.Activate(ref iidClient, 23 /* CLSCTX_ALL */, IntPtr.Zero, out object clientObj);
            if (hr == E_ACCESSDENIED)
            {
                EmitError(Strings.T("Microphone access denied in Windows Privacy Settings", "Windows 隐私设置拒绝了麦克风权限"), take);
                return;
            }
            if (hr != 0)
            {
                EmitError(Strings.T("Microphone failed to start", "麦克风启动失败"), take);
                return;
            }
            client = (IAudioClient)clientObj;

            // Preferred path: let Windows audio engine convert directly to 16 kHz mono 16-bit PCM.
            System.Diagnostics.Debug.Assert(Marshal.SizeOf<WAVEFORMATEX>() == WaveFormatExSize);
            var targetFmt = CreatePcm16Mono16k();
            IntPtr targetPtr = Marshal.AllocCoTaskMem(WaveFormatExSize);
            bool directPcm16 = false;
            int mixRate = WavEncoder.SampleRate;
            int mixChannels = 1;
            int mixBits = 16;
            bool mixIsFloat = false;
            try
            {
                Marshal.StructureToPtr(targetFmt, targetPtr, false);
                hr = client.Initialize(
                    AUDCLNT_SHAREMODE_SHARED,
                    AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY,
                    2_000_000, // 200 ms buffer
                    0,
                    targetPtr,
                    IntPtr.Zero);
                if (hr == 0)
                {
                    directPcm16 = true;
                }
            }
            finally
            {
                Marshal.FreeCoTaskMem(targetPtr);
            }

            if (!directPcm16)
            {
                // Re-activate a clean IAudioClient in case the failed autoconvert Initialize left driver state dirty.
                Marshal.ReleaseComObject(client);
                client = null;
                hr = device.Activate(ref iidClient, 23 /* CLSCTX_ALL */, IntPtr.Zero, out object fallbackObj);
                if (hr != 0)
                {
                    EmitError(Strings.T("Microphone failed to start", "麦克风启动失败"), take);
                    return;
                }
                client = (IAudioClient)fallbackObj;

                // Fallback: open with native endpoint mix format and resample in C#.
                hr = client.GetMixFormat(out mixFmtPtr);
                if (hr != 0 || mixFmtPtr == IntPtr.Zero)
                {
                    EmitError(Strings.T("Microphone format unavailable", "无法读取麦克风格式"), take);
                    return;
                }
                var wf = Marshal.PtrToStructure<WAVEFORMATEX>(mixFmtPtr);
                mixRate = (int)wf.nSamplesPerSec;
                mixChannels = wf.nChannels;
                mixBits = wf.wBitsPerSample;
                mixIsFloat = IsIeeeFloat(mixFmtPtr, wf);
                bool mixIsPcm = !mixIsFloat && IsLinearPcm(mixFmtPtr, wf);
                bool supported = mixRate > 0
                    && mixChannels > 0
                    && wf.nBlockAlign == mixChannels * (mixBits / 8)
                    && ((mixIsFloat && mixBits == 32) || (mixIsPcm && mixBits is 16 or 24 or 32));
                if (!supported)
                {
                    EmitError(Strings.T("Unsupported microphone audio format", "不支持的麦克风音频格式"), take);
                    return;
                }
                hr = client.Initialize(AUDCLNT_SHAREMODE_SHARED, 0, 2_000_000, 0, mixFmtPtr, IntPtr.Zero);
                if (hr == E_ACCESSDENIED)
                {
                    EmitError(Strings.T("Microphone access denied in Windows Privacy Settings", "Windows 隐私设置拒绝了麦克风权限"), take);
                    return;
                }
                if (hr != 0)
                {
                    EmitError(Strings.T("Microphone failed to start", "麦克风启动失败"), take);
                    return;
                }
            }

            Guid iidCap = IID_IAudioCaptureClient;
            hr = client.GetService(ref iidCap, out object capObj);
            if (hr != 0)
            {
                EmitError(Strings.T("Microphone capture interface unavailable", "麦克风采集接口不可用"), take);
                return;
            }
            capture = (IAudioCaptureClient)capObj;

            hr = client.Start();
            if (hr != 0)
            {
                EmitError(Strings.T("Microphone failed to start", "麦克风启动失败"), take);
                return;
            }

            while (!ct.IsCancellationRequested)
            {
                hr = capture.GetNextPacketSize(out uint packetFrames);
                if (hr == AUDCLNT_E_DEVICE_INVALIDATED)
                {
                    EmitError(Strings.T("Microphone disconnected", "麦克风已断开连接"), take);
                    return;
                }
                if (hr < 0)
                {
                    EmitError(Strings.T($"Microphone capture error (0x{hr:X8})", $"麦克风采集出错 (0x{hr:X8})"), take);
                    return;
                }
                if (packetFrames == 0)
                {
                    Thread.Sleep(10);
                    continue;
                }

                while (packetFrames > 0 && !ct.IsCancellationRequested)
                {
                    hr = capture.GetBuffer(out IntPtr dataPtr, out uint framesRead, out uint flags, out _, out _);
                    if (hr == AUDCLNT_S_BUFFER_EMPTY)
                    {
                        break;
                    }
                    if (hr == AUDCLNT_E_DEVICE_INVALIDATED)
                    {
                        EmitError(Strings.T("Microphone disconnected", "麦克风已断开连接"), take);
                        return;
                    }
                    if (hr < 0)
                    {
                        EmitError(Strings.T($"Microphone capture error (0x{hr:X8})", $"麦克风采集出错 (0x{hr:X8})"), take);
                        return;
                    }

                    short[] samples;
                    int releaseHr;
                    try
                    {
                        if ((flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0 || dataPtr == IntPtr.Zero || framesRead == 0)
                        {
                            int outCount = directPcm16
                                ? (int)framesRead
                                : Math.Max(0, (int)Math.Round(framesRead * (double)WavEncoder.SampleRate / Math.Max(1, mixRate)));
                            samples = new short[outCount];
                        }
                        else if (directPcm16)
                        {
                            samples = new short[framesRead];
                            Marshal.Copy(dataPtr, samples, 0, (int)framesRead);
                        }
                        else if (mixIsFloat)
                        {
                            int count = (int)framesRead * mixChannels;
                            var floats = new float[count];
                            Marshal.Copy(dataPtr, floats, 0, count);
                            samples = WavEncoder.ResampleToMono16k(floats, mixRate, mixChannels);
                        }
                        else if (mixBits == 32)
                        {
                            int count = (int)framesRead * mixChannels;
                            var raw32 = new int[count];
                            Marshal.Copy(dataPtr, raw32, 0, count);
                            var floats = new float[count];
                            for (int i = 0; i < count; i++) floats[i] = raw32[i] / 2147483648f;
                            samples = WavEncoder.ResampleToMono16k(floats, mixRate, mixChannels);
                        }
                        else if (mixBits == 24)
                        {
                            int count = (int)framesRead * mixChannels;
                            var rawBytes = new byte[count * 3];
                            Marshal.Copy(dataPtr, rawBytes, 0, rawBytes.Length);
                            var floats = new float[count];
                            for (int i = 0; i < count; i++)
                            {
                                int s24 = (rawBytes[i * 3]) | (rawBytes[i * 3 + 1] << 8) | ((sbyte)rawBytes[i * 3 + 2] << 16);
                                floats[i] = s24 / 8388608f;
                            }
                            samples = WavEncoder.ResampleToMono16k(floats, mixRate, mixChannels);
                        }
                        else
                        {
                            int count = (int)framesRead * mixChannels;
                            var raw16 = new short[count];
                            Marshal.Copy(dataPtr, raw16, 0, count);
                            var floats = new float[count];
                            for (int i = 0; i < count; i++) floats[i] = raw16[i] / 32768f;
                            samples = WavEncoder.ResampleToMono16k(floats, mixRate, mixChannels);
                        }
                    }
                    finally
                    {
                        // Strict WASAPI contract: ReleaseBuffer on the same thread right after copying out.
                        releaseHr = capture.ReleaseBuffer(framesRead);
                    }
                    if (releaseHr < 0)
                    {
                        EmitError(Strings.T($"Microphone buffer error (0x{releaseHr:X8})", $"麦克风缓冲错误 (0x{releaseHr:X8})"), take);
                        return;
                    }

                    if (samples.Length > 0)
                    {
                        byte[]? seg = null;
                        double ms = 0;
                        double dur = 0;
                        bool deliver;
                        lock (_lock)
                        {
                            deliver = _recording && _activeTake == take;
                            if (deliver)
                            {
                                seg = _chunker.Append(samples, _enableVad, out ms, out dur);
                            }
                        }
                        if (deliver)
                        {
                            AudioLevel?.Invoke(ms, dur, take);
                            if (seg != null)
                            {
                                SpeechSegment?.Invoke(seg, take);
                            }
                        }
                    }

                    hr = capture.GetNextPacketSize(out packetFrames);
                    if (hr == AUDCLNT_E_DEVICE_INVALIDATED)
                    {
                        EmitError(Strings.T("Microphone disconnected", "麦克风已断开连接"), take);
                        return;
                    }
                    if (hr < 0)
                    {
                        EmitError(Strings.T($"Microphone capture error (0x{hr:X8})", $"麦克风采集出错 (0x{hr:X8})"), take);
                        return;
                    }
                }
            }

            client.Stop();
        }
        catch (Exception ex)
        {
            EmitError(ex.Message, take);
        }
        finally
        {
            if (mixFmtPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mixFmtPtr);
            if (capture != null) Marshal.ReleaseComObject(capture);
            if (client != null) Marshal.ReleaseComObject(client);
            if (device != null) Marshal.ReleaseComObject(device);
            if (enumerator != null) Marshal.ReleaseComObject(enumerator);
            if (shouldUninit) CoUninitialize();
            Interlocked.CompareExchange(ref _cts, null, ownedCts);
            ownedCts.Dispose();
            Interlocked.CompareExchange(ref _captureThread, null, Thread.CurrentThread);
        }
    }

    private void EmitError(string message, int take)
    {
        lock (_lock)
        {
            if (_activeTake == take) _recording = false;
        }
        CaptureError?.Invoke(message, take);
    }

    // WAVEFORMATEX is 1-byte packed (18 bytes); WAVEFORMATEXTENSIBLE puts SubFormat GUID at exact offset 24 (18 + 6).
    private const int WaveFormatExSize = 18;
    private const int WaveFormatExtensibleSubFormatOffset = 24;

    private static bool IsIeeeFloat(IntPtr ptr, WAVEFORMATEX wf)
    {
        if (wf.wFormatTag == WAVE_FORMAT_IEEE_FLOAT) return true;
        if (wf.wFormatTag == WAVE_FORMAT_EXTENSIBLE && wf.cbSize >= 22)
        {
            Guid sub = Marshal.PtrToStructure<Guid>(ptr + WaveFormatExtensibleSubFormatOffset);
            return sub == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
        }
        return false;
    }

    private static bool IsLinearPcm(IntPtr ptr, WAVEFORMATEX wf)
    {
        if (wf.wFormatTag == WAVE_FORMAT_PCM) return true;
        if (wf.wFormatTag == WAVE_FORMAT_EXTENSIBLE && wf.cbSize >= 22)
        {
            Guid sub = Marshal.PtrToStructure<Guid>(ptr + WaveFormatExtensibleSubFormatOffset);
            return sub == KSDATAFORMAT_SUBTYPE_PCM;
        }
        return false;
    }

    private static WAVEFORMATEX CreatePcm16Mono16k() => new()
    {
        wFormatTag = WAVE_FORMAT_PCM,
        nChannels = 1,
        nSamplesPerSec = WavEncoder.SampleRate,
        wBitsPerSample = 16,
        nBlockAlign = 2,
        nAvgBytesPerSec = WavEncoder.SampleRate * 2,
        cbSize = 0,
    };

    private static IMMDeviceEnumerator CreateEnumerator()
    {
        var type = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator)
            ?? throw new InvalidOperationException("MMDeviceEnumerator CLSID unavailable");
        return (IMMDeviceEnumerator)(Activator.CreateInstance(type)
            ?? throw new InvalidOperationException("Failed to instantiate MMDeviceEnumerator"));
    }

    private static string? ReadFriendlyName(IMMDevice dev)
    {
        if (dev.OpenPropertyStore(STGM_READ, out IPropertyStore? store) != 0 || store == null)
        {
            return null;
        }
        try
        {
            var key = new PROPERTYKEY { fmtid = PKEY_Device_FriendlyName_FmtId, pid = PKEY_Device_FriendlyName_Pid };
            if (store.GetValue(ref key, out PROPVARIANT pv) != 0) return null;
            try
            {
                return pv.vt == 31 /* VT_LPWSTR */ && pv.ptr != IntPtr.Zero
                    ? Marshal.PtrToStringUni(pv.ptr)
                    : null;
            }
            finally
            {
                PropVariantClear(ref pv);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(store);
        }
    }

    private static bool RunOnMta(Action work)
    {
        var t = new Thread(() =>
        {
            int hr = CoInitializeEx(IntPtr.Zero, COINIT_MULTITHREADED);
            bool uninit = hr is 0 or 1;
            try { work(); }
            finally { if (uninit) CoUninitialize(); }
        }) { IsBackground = true };
        t.Start();
        return t.Join(2000);
    }

    // Native Windows WAVEFORMATEX uses 1-byte packing (18 bytes total; omitting Pack = 1 pads it to 20 bytes).
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public ushort vt;
        public ushort r1, r2, r3;
        public IntPtr ptr;
        public IntPtr ptr2;
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection? devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice? device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice? device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore? properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint prop, out PROPERTYKEY key);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
        [PreserveSig] int GetBufferSize(out uint numBufferFrames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint numPaddingFrames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr deviceFormat);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint framesToRead, out uint flags, out ulong devicePos, out ulong qpcPos);
        [PreserveSig] int ReleaseBuffer(uint framesRead);
        [PreserveSig] int GetNextPacketSize(out uint numFramesInNextPacket);
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);
}
