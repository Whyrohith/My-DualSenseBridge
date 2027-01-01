using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace DualSenseBridge.Core;

public sealed record AudioOutputDeviceInfo(
    int DeviceId,
    string Name,
    bool IsDualSenseSpeaker,
    string? EndpointId = null,
    int Channels = 0,
    int SampleRate = 0);

public sealed record SpeakerPlaybackResult(bool Succeeded, string Message);

/// <summary>
/// Zero-dependency Windows audio output engine that targets the DualSense's 4-channel
/// USB speaker endpoint directly via WASAPI shared mode (mapping cue audio to both FL/FR
/// and keeping RL/RR haptics silent), with automatic stereo WinMM <c>waveOut</c> fallback.
/// </summary>
public static class ControllerSpeakerEngine
{
    private const int DefaultSampleRate = 48_000;
    private const ushort WaveFormatPcm = 1;
    private const ushort WaveFormatIeeeFloat = 3;
    private const ushort WaveFormatExtensible = 0xFFFE;
    private const uint CallbackNull = 0;

    private const int ERender = 0;
    private const int DeviceStateActive = 1;
    private const int AudClntShareModeShared = 0;
    private const int ClsCtxAll = 23;

    private static readonly Guid IidAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private static readonly Guid IidAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    private static readonly Guid IidAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private static readonly Guid SubtypeIeeeFloat = new("00000003-0000-0010-8000-00AA00389B71");
    private static readonly Guid SubtypePcm = new("00000001-0000-0010-8000-00AA00389B71");
    private static readonly PropertyKey PkeyDeviceFriendlyName = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WaveOutCapsW
    {
        public ushort Mid;
        public ushort Pid;
        public uint DriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string ProductName;
        public uint Formats;
        public ushort Channels;
        public ushort Reserved1;
        public uint Support;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatEx
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSec;
        public uint AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort CbSize;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatExtensibleStruct
    {
        public WaveFormatEx Format;
        public ushort ValidBitsPerSample;
        public uint ChannelMask;
        public Guid SubFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public IntPtr Data;
        public uint BufferLength;
        public uint BytesRecorded;
        public IntPtr User;
        public uint Flags;
        public uint Loops;
        public IntPtr Next;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct PropertyKey(Guid fmtid, uint pid)
    {
        public readonly Guid FmtId = fmtid;
        public readonly uint Pid = pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Vt;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public IntPtr PointerValue;
        public IntPtr Extra;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection? devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice? device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int Item(int index, out IMMDevice? device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate([MarshalAs(UnmanagedType.LPStruct)] Guid iid, int dwClsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? instance);
        [PreserveSig] int OpenPropertyStore(int stgmAccess, out IPropertyStore? properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string? id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr format, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint numBufferFrames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint numPaddingFrames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr deviceFormat);
        [PreserveSig] int GetDevicePeriod(out long defaultDevicePeriod, out long minimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService([MarshalAs(UnmanagedType.LPStruct)] Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? service);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint numFramesRequested, out IntPtr data);
        [PreserveSig] int ReleaseBuffer(uint numFramesWritten, uint flags);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out int channelCount);
        [PreserveSig] int SetMasterVolumeLevel(float levelDb, ref Guid eventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid eventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float levelDb, ref Guid eventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid eventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float levelDb);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute(int mute, ref Guid eventContext);
        [PreserveSig] int GetMute(out int mute);
    }

    [DllImport("winmm.dll")]
    private static extern int waveOutGetNumDevs();

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern int waveOutGetDevCapsW(int uDeviceID, out WaveOutCapsW pwoc, int cbwoc);

    [DllImport("winmm.dll")]
    private static extern int waveOutOpen(out IntPtr phwo, int uDeviceID, ref WaveFormatEx pwfx, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern int waveOutPrepareHeader(IntPtr hwo, ref WaveHdr pwh, int cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveOutWrite(IntPtr hwo, ref WaveHdr pwh, int cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveOutUnprepareHeader(IntPtr hwo, ref WaveHdr pwh, int cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveOutClose(IntPtr hwo);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

    private static void SafeRelease(object? comObject)
    {
        if (comObject is not null && OperatingSystem.IsWindows())
        {
            Marshal.ReleaseComObject(comObject);
        }
    }

    public static IReadOnlyList<AudioOutputDeviceInfo> GetOutputDevices()
    {
        if (OperatingSystem.IsWindows())
        {
            var wasapiDevices = TryGetWasapiDevices();
            if (wasapiDevices.Count > 0)
            {
                return wasapiDevices;
            }
        }

        return GetWinMmDevices();
    }

    public static AudioOutputDeviceInfo? FindDualSenseSpeakerDevice() =>
        GetOutputDevices().FirstOrDefault(d => d.IsDualSenseSpeaker);

    public static bool TryRenderCueToFloat(
        SpeakerCueKind cue,
        string? customWavPath,
        out float[] samples,
        out int sampleRate,
        out int channels,
        out string? error)
    {
        samples = [];
        sampleRate = DefaultSampleRate;
        channels = 1;
        error = null;

        if (cue == SpeakerCueKind.None)
        {
            error = "No cue selected.";
            return false;
        }

        if (cue == SpeakerCueKind.CustomWav)
        {
            if (string.IsNullOrWhiteSpace(customWavPath) || !File.Exists(customWavPath))
            {
                error = "Custom .wav file not found.";
                return false;
            }

            var raw = File.ReadAllBytes(customWavPath);
            var decoded = TryDecodeWavToFloat(raw, out sampleRate, out channels, out error);
            if (decoded is null)
            {
                error ??= "Unsupported .wav format.";
                return false;
            }

            samples = decoded;
            return true;
        }

        samples = SynthesizeFloatMono(cue);
        return true;
    }

    public static void PlayCueAsync(
        SpeakerCueKind cue,
        int volumePercent,
        AudioOutputDeviceInfo? preferredDevice = null,
        bool allowPcFallback = true,
        string? customWavPath = null,
        Action<SpeakerPlaybackResult>? onResult = null)
    {
        if (cue == SpeakerCueKind.None)
        {
            return;
        }

        if (volumePercent <= 0)
        {
            onResult?.Invoke(new SpeakerPlaybackResult(false, "Speaker volume is 0%."));
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                if (!TryRenderCueToFloat(cue, customWavPath, out var samples, out var sourceRate, out var sourceChannels, out var renderError))
                {
                    onResult?.Invoke(new SpeakerPlaybackResult(false, renderError ?? "Could not synthesize cue."));
                    return;
                }

                var result = PlaySamples(samples, sourceRate, sourceChannels, volumePercent, preferredDevice, allowPcFallback);
                onResult?.Invoke(result);
            }
            catch (Exception ex)
            {
                onResult?.Invoke(new SpeakerPlaybackResult(false, $"Audio error: {ex.Message}"));
            }
        });
    }

    /// <summary>
    /// Verifies that WASAPI shared mode can open and query the given endpoint without emitting sound.
    /// </summary>
    public static SpeakerPlaybackResult ProbeEndpoint(AudioOutputDeviceInfo device)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new SpeakerPlaybackResult(false, "WASAPI probing is only supported on Windows.");
        }

        var hrInit = CoInitializeEx(IntPtr.Zero, 0); // COINIT_MULTITHREADED
        var uninit = hrInit is 0 or 1;
        try
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            IMMDevice? endpoint = null;
            var hr = !string.IsNullOrWhiteSpace(device.EndpointId)
                ? enumerator.GetDevice(device.EndpointId, out endpoint)
                : enumerator.GetDefaultAudioEndpoint(ERender, 1, out endpoint);

            if (hr != 0 || endpoint is null)
            {
                return new SpeakerPlaybackResult(false, $"GetDevice failed (HRESULT 0x{hr:X8}).");
            }

            hr = endpoint.Activate(IidAudioClient, ClsCtxAll, IntPtr.Zero, out var acObj);
            if (hr != 0 || acObj is not IAudioClient audioClient)
            {
                return new SpeakerPlaybackResult(false, $"IAudioClient activate failed (HRESULT 0x{hr:X8}).");
            }

            hr = audioClient.GetMixFormat(out var mixPtr);
            if (hr != 0 || mixPtr == IntPtr.Zero)
            {
                return new SpeakerPlaybackResult(false, $"GetMixFormat failed (HRESULT 0x{hr:X8}).");
            }

            try
            {
                var fmt = Marshal.PtrToStructure<WaveFormatEx>(mixPtr);
                hr = audioClient.Initialize(
                    AudClntShareModeShared,
                    0,
                    1_000_000, // 100 ms buffer
                    0,
                    mixPtr,
                    IntPtr.Zero);

                if (hr != 0)
                {
                    return new SpeakerPlaybackResult(false, $"IAudioClient.Initialize failed (HRESULT 0x{hr:X8}).");
                }

                var muteNote = "";
                if (endpoint.Activate(IidAudioEndpointVolume, ClsCtxAll, IntPtr.Zero, out var volObj) == 0
                    && volObj is IAudioEndpointVolume epVol)
                {
                    if (epVol.GetMute(out var isMuted) == 0 && isMuted != 0)
                    {
                        muteNote = " [MUTED in Windows!]";
                    }
                    else if (epVol.GetMasterVolumeLevelScalar(out var scalar) == 0)
                    {
                        muteNote = $" [Windows vol: {scalar * 100:0}%]";
                    }
                }

                return new SpeakerPlaybackResult(
                    true,
                    $"WASAPI OK: {device.Name} ({fmt.Channels}ch, {fmt.SamplesPerSec} Hz, {fmt.BitsPerSample}-bit){muteNote}");
            }
            finally
            {
                Marshal.FreeCoTaskMem(mixPtr);
                SafeRelease(audioClient);
                SafeRelease(endpoint);
                SafeRelease(enumerator);
            }
        }
        catch (Exception ex)
        {
            return new SpeakerPlaybackResult(false, $"Probe error: {ex.Message}");
        }
        finally
        {
            if (uninit)
            {
                CoUninitialize();
            }
        }
    }

    private static SpeakerPlaybackResult PlaySamples(
        float[] samples,
        int sourceRate,
        int sourceChannels,
        int volumePercent,
        AudioOutputDeviceInfo? preferredDevice,
        bool allowPcFallback)
    {
        if (samples.Length == 0)
        {
            return new SpeakerPlaybackResult(false, "Audio buffer was empty.");
        }

        var devices = GetOutputDevices();
        var target = preferredDevice
            ?? devices.FirstOrDefault(d => d.IsDualSenseSpeaker);

        var useDefaultPc = false;
        if (target is null)
        {
            if (!allowPcFallback)
            {
                return new SpeakerPlaybackResult(false, "No DualSense USB speaker found and PC fallback is disabled.");
            }

            useDefaultPc = true;
            target = new AudioOutputDeviceInfo(-1, "Default PC Audio", false);
        }

        var gain = Math.Clamp(volumePercent / 100.0f, 0f, 1f);
        var wasapiResult = TryPlayViaWasapi(samples, sourceRate, sourceChannels, gain, useDefaultPc ? null : target.EndpointId, target.Name);
        if (wasapiResult.Succeeded)
        {
            return wasapiResult;
        }

        // Fall back to stereo WinMM waveOut (never 1ch mono, so both L and R receive signal).
        var winMmId = useDefaultPc ? -1 : FindMatchingWinMmDeviceId(target.Name, target.DeviceId);
        var winMmResult = TryPlayViaWinMmStereo(samples, sourceRate, sourceChannels, gain, winMmId, target.Name);
        if (winMmResult.Succeeded)
        {
            return winMmResult;
        }

        return new SpeakerPlaybackResult(false, $"{wasapiResult.Message} | Fallback failed: {winMmResult.Message}");
    }

    private static SpeakerPlaybackResult TryPlayViaWasapi(
        float[] sourceSamples,
        int sourceRate,
        int sourceChannels,
        float gain,
        string? endpointId,
        string displayName)
    {
        var hrInit = CoInitializeEx(IntPtr.Zero, 0);
        var uninit = hrInit is 0 or 1;
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? endpoint = null;
        IAudioClient? audioClient = null;
        IAudioRenderClient? renderClient = null;
        IntPtr mixPtr = IntPtr.Zero;

        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            var hr = !string.IsNullOrWhiteSpace(endpointId)
                ? enumerator.GetDevice(endpointId, out endpoint)
                : enumerator.GetDefaultAudioEndpoint(ERender, 1, out endpoint);

            if (hr != 0 || endpoint is null)
            {
                return new SpeakerPlaybackResult(false, $"WASAPI GetDevice failed (0x{hr:X8}).");
            }

            // Ensure endpoint is unmuted when Windows reports it explicitly muted? No, just warn clearly.
            var warning = "";
            if (endpoint.Activate(IidAudioEndpointVolume, ClsCtxAll, IntPtr.Zero, out var volObj) == 0
                && volObj is IAudioEndpointVolume epVol)
            {
                if (epVol.GetMute(out var muted) == 0 && muted != 0)
                {
                    warning = " (WARNING: device is muted in Windows Sound settings)";
                }
                else if (epVol.GetMasterVolumeLevelScalar(out var scalar) == 0 && scalar < 0.05f)
                {
                    warning = $" (WARNING: Windows volume is only {scalar * 100:0}%)";
                }
                SafeRelease(epVol);
            }

            hr = endpoint.Activate(IidAudioClient, ClsCtxAll, IntPtr.Zero, out var acObj);
            if (hr != 0 || acObj is not IAudioClient ac)
            {
                return new SpeakerPlaybackResult(false, $"WASAPI Activate failed (0x{hr:X8}).");
            }

            audioClient = ac;
            hr = audioClient.GetMixFormat(out mixPtr);
            if (hr != 0 || mixPtr == IntPtr.Zero)
            {
                return new SpeakerPlaybackResult(false, $"WASAPI GetMixFormat failed (0x{hr:X8}).");
            }

            var mixFmt = Marshal.PtrToStructure<WaveFormatEx>(mixPtr);
            var isFloat = IsFloatFormat(mixPtr, mixFmt);
            var mixChannels = (int)mixFmt.Channels;
            var mixRate = (int)mixFmt.SamplesPerSec;
            var mixBits = (int)mixFmt.BitsPerSample;

            if (!isFloat && mixBits != 16)
            {
                return new SpeakerPlaybackResult(false, $"Unsupported WASAPI mix format ({mixBits}-bit, float={isFloat}).");
            }

            hr = audioClient.Initialize(
                AudClntShareModeShared,
                0,
                1_500_000, // 150 ms shared-mode ring buffer
                0,
                mixPtr,
                IntPtr.Zero);

            if (hr != 0)
            {
                return new SpeakerPlaybackResult(false, $"WASAPI Initialize failed (0x{hr:X8}).");
            }

            hr = audioClient.GetBufferSize(out var bufferFrames);
            if (hr != 0 || bufferFrames == 0)
            {
                return new SpeakerPlaybackResult(false, $"WASAPI GetBufferSize failed (0x{hr:X8}).");
            }

            hr = audioClient.GetService(IidAudioRenderClient, out var rcObj);
            if (hr != 0 || rcObj is not IAudioRenderClient rc)
            {
                return new SpeakerPlaybackResult(false, $"WASAPI GetService failed (0x{hr:X8}).");
            }

            renderClient = rc;

            var sourceFrames = sourceSamples.Length / Math.Max(1, sourceChannels);
            var targetFrames = (int)Math.Ceiling(sourceFrames * (mixRate / (double)sourceRate));
            var frameBytes = mixFmt.BlockAlign;

            var firstChunk = (uint)Math.Min(targetFrames, (int)bufferFrames);
            hr = renderClient.GetBuffer(firstChunk, out var dataPtr);
            if (hr != 0 || dataPtr == IntPtr.Zero)
            {
                return new SpeakerPlaybackResult(false, $"WASAPI initial GetBuffer failed (0x{hr:X8}).");
            }

            WriteMixedFrames(dataPtr, 0, (int)firstChunk, frameBytes, isFloat, mixChannels, sourceSamples, sourceRate, sourceChannels, mixRate, gain);
            renderClient.ReleaseBuffer(firstChunk, 0);

            hr = audioClient.Start();
            if (hr != 0)
            {
                return new SpeakerPlaybackResult(false, $"WASAPI Start failed (0x{hr:X8}).");
            }

            var writtenFrames = (int)firstChunk;
            while (writtenFrames < targetFrames)
            {
                Thread.Sleep(10);
                if (audioClient.GetCurrentPadding(out var padding) != 0)
                {
                    break;
                }

                var available = (int)bufferFrames - (int)padding;
                if (available <= 0)
                {
                    continue;
                }

                var chunk = Math.Min(available, targetFrames - writtenFrames);
                hr = renderClient.GetBuffer((uint)chunk, out dataPtr);
                if (hr != 0 || dataPtr == IntPtr.Zero)
                {
                    break;
                }

                WriteMixedFrames(dataPtr, writtenFrames, chunk, frameBytes, isFloat, mixChannels, sourceSamples, sourceRate, sourceChannels, mixRate, gain);
                renderClient.ReleaseBuffer((uint)chunk, 0);
                writtenFrames += chunk;
            }

            // Wait for remaining queued audio to drain out to the controller speaker.
            var safetyTicks = 0;
            while (safetyTicks++ < 250)
            {
                if (audioClient.GetCurrentPadding(out var remaining) != 0 || remaining == 0)
                {
                    break;
                }

                Thread.Sleep(10);
            }

            Thread.Sleep(25);
            audioClient.Stop();

            return new SpeakerPlaybackResult(
                true,
                $"Played on {displayName} via WASAPI ({mixChannels}ch {mixRate / 1000.0:0.#} kHz){warning}");
        }
        catch (Exception ex)
        {
            return new SpeakerPlaybackResult(false, $"WASAPI error: {ex.Message}");
        }
        finally
        {
            if (mixPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mixPtr);
            SafeRelease(renderClient);
            SafeRelease(audioClient);
            SafeRelease(endpoint);
            SafeRelease(enumerator);
            if (uninit) CoUninitialize();
        }
    }

    private static void WriteMixedFrames(
        IntPtr destPtr,
        int startTargetFrame,
        int frameCount,
        int frameBytes,
        bool isFloat,
        int mixChannels,
        float[] sourceSamples,
        int sourceRate,
        int sourceChannels,
        int mixRate,
        float gain)
    {
        var totalBytes = frameCount * frameBytes;
        var buffer = new byte[totalBytes];
        var sourceFrames = sourceSamples.Length / Math.Max(1, sourceChannels);
        var ratio = sourceRate / (double)mixRate;

        for (var i = 0; i < frameCount; i++)
        {
            var srcPos = (startTargetFrame + i) * ratio;
            var idx0 = Math.Clamp((int)srcPos, 0, sourceFrames - 1);
            var idx1 = Math.Min(idx0 + 1, sourceFrames - 1);
            var frac = (float)(srcPos - idx0);

            float left;
            float right;
            if (sourceChannels >= 2)
            {
                left = (sourceSamples[idx0 * sourceChannels] * (1f - frac) + sourceSamples[idx1 * sourceChannels] * frac) * gain;
                right = (sourceSamples[idx0 * sourceChannels + 1] * (1f - frac) + sourceSamples[idx1 * sourceChannels + 1] * frac) * gain;
            }
            else
            {
                var mono = (sourceSamples[idx0] * (1f - frac) + sourceSamples[idx1] * frac) * gain;
                left = mono;
                right = mono;
            }

            // Route cue audio to BOTH FL (ch 0) and FR (ch 1).
            // For DualSense 4-channel USB endpoints, ch 2/3 (RL/RR haptic voice coils) stay silent.
            var frameOffset = i * frameBytes;
            if (isFloat)
            {
                var l = Math.Clamp(left, -1f, 1f);
                var r = Math.Clamp(right, -1f, 1f);
                if (mixChannels == 1)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(frameOffset, 4), (l + r) * 0.5f);
                }
                else
                {
                    BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(frameOffset, 4), l);
                    BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(frameOffset + 4, 4), r);
                }
            }
            else
            {
                var l = (short)Math.Clamp(left * short.MaxValue, short.MinValue, short.MaxValue);
                var r = (short)Math.Clamp(right * short.MaxValue, short.MinValue, short.MaxValue);
                if (mixChannels == 1)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(frameOffset, 2), (short)((l + r) / 2));
                }
                else
                {
                    BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(frameOffset, 2), l);
                    BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(frameOffset + 2, 2), r);
                }
            }
        }

        Marshal.Copy(buffer, 0, destPtr, totalBytes);
    }

    private static SpeakerPlaybackResult TryPlayViaWinMmStereo(
        float[] sourceSamples,
        int sourceRate,
        int sourceChannels,
        float gain,
        int deviceId,
        string displayName)
    {
        const int outChannels = 2;
        var sourceFrames = sourceSamples.Length / Math.Max(1, sourceChannels);
        var pcm = new byte[sourceFrames * outChannels * 2];

        for (var i = 0; i < sourceFrames; i++)
        {
            float left;
            float right;
            if (sourceChannels >= 2)
            {
                left = sourceSamples[i * sourceChannels] * gain;
                right = sourceSamples[i * sourceChannels + 1] * gain;
            }
            else
            {
                var mono = sourceSamples[i] * gain;
                left = mono;
                right = mono;
            }

            var off = i * 4;
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(off, 2), (short)Math.Clamp(left * short.MaxValue, short.MinValue, short.MaxValue));
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(off + 2, 2), (short)Math.Clamp(right * short.MaxValue, short.MinValue, short.MaxValue));
        }

        var fmt = new WaveFormatEx
        {
            FormatTag = WaveFormatPcm,
            Channels = outChannels,
            SamplesPerSec = (uint)sourceRate,
            BitsPerSample = 16,
            BlockAlign = outChannels * 2,
            AvgBytesPerSec = (uint)(sourceRate * outChannels * 2),
            CbSize = 0
        };

        var rc = waveOutOpen(out var handle, deviceId, ref fmt, IntPtr.Zero, IntPtr.Zero, CallbackNull);
        if (rc != 0)
        {
            return new SpeakerPlaybackResult(false, $"waveOutOpen failed (MMRESULT {rc}) on {displayName}.");
        }

        var bufferPtr = Marshal.AllocHGlobal(pcm.Length);
        try
        {
            Marshal.Copy(pcm, 0, bufferPtr, pcm.Length);
            var header = new WaveHdr
            {
                Data = bufferPtr,
                BufferLength = (uint)pcm.Length
            };

            rc = waveOutPrepareHeader(handle, ref header, Marshal.SizeOf<WaveHdr>());
            if (rc != 0)
            {
                return new SpeakerPlaybackResult(false, $"waveOutPrepareHeader failed (MMRESULT {rc}).");
            }

            rc = waveOutWrite(handle, ref header, Marshal.SizeOf<WaveHdr>());
            if (rc != 0)
            {
                waveOutUnprepareHeader(handle, ref header, Marshal.SizeOf<WaveHdr>());
                return new SpeakerPlaybackResult(false, $"waveOutWrite failed (MMRESULT {rc}).");
            }

            var durationMs = (int)Math.Ceiling(pcm.Length / (double)fmt.AvgBytesPerSec * 1000.0) + 60;
            Thread.Sleep(Math.Clamp(durationMs, 40, 3000));
            waveOutUnprepareHeader(handle, ref header, Marshal.SizeOf<WaveHdr>());
            return new SpeakerPlaybackResult(true, $"Played on {displayName} via WinMM stereo ({sourceRate / 1000.0:0.#} kHz)");
        }
        finally
        {
            Marshal.FreeHGlobal(bufferPtr);
            waveOutClose(handle);
        }
    }

    private static List<AudioOutputDeviceInfo> TryGetWasapiDevices()
    {
        var devices = new List<AudioOutputDeviceInfo>();
        var hrInit = CoInitializeEx(IntPtr.Zero, 0);
        var uninit = hrInit is 0 or 1;
        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? collection = null;

        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            if (enumerator.EnumAudioEndpoints(ERender, DeviceStateActive, out collection) != 0 || collection is null)
            {
                return devices;
            }

            if (collection.GetCount(out var count) != 0)
            {
                return devices;
            }

            for (var i = 0; i < count; i++)
            {
                if (collection.Item(i, out var dev) != 0 || dev is null)
                {
                    continue;
                }

                try
                {
                    dev.GetId(out var id);
                    var name = ReadFriendlyName(dev) ?? $"Output #{i}";
                    int channels = 0;
                    int sampleRate = 0;
                    if (dev.Activate(IidAudioClient, ClsCtxAll, IntPtr.Zero, out var acObj) == 0 && acObj is IAudioClient ac)
                    {
                        if (ac.GetMixFormat(out var mixPtr) == 0 && mixPtr != IntPtr.Zero)
                        {
                            var fmt = Marshal.PtrToStructure<WaveFormatEx>(mixPtr);
                            channels = fmt.Channels;
                            sampleRate = (int)fmt.SamplesPerSec;
                            Marshal.FreeCoTaskMem(mixPtr);
                        }
                        SafeRelease(ac);
                    }

                    devices.Add(new AudioOutputDeviceInfo(i, name, IsDualSenseName(name), id, channels, sampleRate));
                }
                finally
                {
                    SafeRelease(dev);
                }
            }
        }
        catch
        {
            // Fall back to WinMM enumeration.
        }
        finally
        {
            SafeRelease(collection);
            SafeRelease(enumerator);
            if (uninit) CoUninitialize();
        }

        return devices;
    }

    private static List<AudioOutputDeviceInfo> GetWinMmDevices()
    {
        var devices = new List<AudioOutputDeviceInfo>();
        try
        {
            var count = waveOutGetNumDevs();
            for (var i = 0; i < count; i++)
            {
                if (waveOutGetDevCapsW(i, out var caps, Marshal.SizeOf<WaveOutCapsW>()) == 0)
                {
                    var name = caps.ProductName?.Trim() ?? $"Output #{i}";
                    devices.Add(new AudioOutputDeviceInfo(i, name, IsDualSenseName(name), null, caps.Channels, DefaultSampleRate));
                }
            }
        }
        catch
        {
            // Non-Windows or audio service unavailable.
        }

        return devices;
    }

    private static int FindMatchingWinMmDeviceId(string targetName, int fallbackId)
    {
        var winMm = GetWinMmDevices();
        var match = winMm.FirstOrDefault(d =>
            targetName.StartsWith(d.Name, StringComparison.OrdinalIgnoreCase)
            || d.Name.StartsWith(targetName, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            return match.DeviceId;
        }

        var ds = winMm.FirstOrDefault(d => d.IsDualSenseSpeaker);
        if (ds is not null && IsDualSenseName(targetName))
        {
            return ds.DeviceId;
        }

        return fallbackId >= 0 ? fallbackId : -1;
    }

    private static string? ReadFriendlyName(IMMDevice device)
    {
        if (device.OpenPropertyStore(0, out var props) != 0 || props is null)
        {
            return null;
        }

        try
        {
            var key = PkeyDeviceFriendlyName;
            if (props.GetValue(ref key, out var pv) != 0)
            {
                return null;
            }

            try
            {
                return pv.Vt == 31 /* VT_LPWSTR */ ? Marshal.PtrToStringUni(pv.PointerValue)?.Trim() : null;
            }
            finally
            {
                PropVariantClear(ref pv);
            }
        }
        finally
        {
            SafeRelease(props);
        }
    }

    private static bool IsDualSenseName(string name) =>
        name.Contains("DualSense", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Wireless Controller", StringComparison.OrdinalIgnoreCase);

    private static bool IsFloatFormat(IntPtr mixPtr, WaveFormatEx fmt)
    {
        if (fmt.FormatTag == WaveFormatIeeeFloat && fmt.BitsPerSample == 32)
        {
            return true;
        }

        if (fmt.FormatTag == WaveFormatExtensible && fmt.CbSize >= 22 && fmt.BitsPerSample == 32)
        {
            var ext = Marshal.PtrToStructure<WaveFormatExtensibleStruct>(mixPtr);
            if (ext.SubFormat == SubtypeIeeeFloat)
            {
                return true;
            }

            if (ext.SubFormat == SubtypePcm)
            {
                return false;
            }
        }

        return false;
    }

    private static float[] SynthesizeFloatMono(SpeakerCueKind cue)
    {
        var durationSec = cue switch
        {
            SpeakerCueKind.Gunshot => 0.16,
            SpeakerCueKind.BowSnap => 0.14,
            SpeakerCueKind.ParryClang => 0.24,
            SpeakerCueKind.HeavyImpact => 0.28,
            SpeakerCueKind.ReloadClick => 0.09,
            _ => 0.10
        };

        var samples = (int)(DefaultSampleRate * durationSec);
        var output = new float[samples];
        var rng = new Random(1337);

        for (var i = 0; i < samples; i++)
        {
            var t = i / (double)DefaultSampleRate;
            var u = i / (double)samples;
            double value = cue switch
            {
                SpeakerCueKind.Gunshot =>
                    ((rng.NextDouble() * 2.0 - 1.0) * Math.Exp(-t * 28.0) * 0.85)
                    + (Math.Sin(2 * Math.PI * (180 - 110 * u) * t) * Math.Exp(-t * 22.0) * 0.7),
                SpeakerCueKind.BowSnap =>
                    Math.Sin(2 * Math.PI * (620 - 390 * u) * t) * Math.Exp(-t * 26.0) * 0.85
                    + ((rng.NextDouble() * 2.0 - 1.0) * Math.Exp(-t * 80.0) * 0.35),
                SpeakerCueKind.ParryClang =>
                    (Math.Sin(2 * Math.PI * 1480 * t) * 0.55 + Math.Sin(2 * Math.PI * 2210 * t) * 0.35 + Math.Sin(2 * Math.PI * 3340 * t) * 0.2)
                    * Math.Exp(-t * 14.0),
                SpeakerCueKind.HeavyImpact =>
                    Math.Sin(2 * Math.PI * (110 - 65 * u) * t) * Math.Exp(-t * 9.0) * 0.9
                    + ((rng.NextDouble() * 2.0 - 1.0) * Math.Exp(-t * 14.0) * 0.5),
                SpeakerCueKind.ReloadClick =>
                    ((t < 0.015 || (t is > 0.045 and < 0.065)) ? 1.0 : 0.0)
                    * (Math.Sin(2 * Math.PI * 1900 * t) * 0.5 + (rng.NextDouble() * 2.0 - 1.0) * 0.45),
                _ => 0.0
            };

            output[i] = (float)Math.Clamp(value * 0.85, -1.0, 1.0);
        }

        return output;
    }

    private static float[]? TryDecodeWavToFloat(byte[] wav, out int sampleRate, out int channels, out string? error)
    {
        sampleRate = DefaultSampleRate;
        channels = 1;
        error = null;

        if (wav.Length < 44)
        {
            error = "WAV file is too short.";
            return null;
        }

        var span = wav.AsSpan();
        if (!span[..4].SequenceEqual("RIFF"u8) || !span.Slice(8, 4).SequenceEqual("WAVE"u8))
        {
            error = "Invalid WAV header (expected RIFF/WAVE).";
            return null;
        }

        var offset = 12;
        ushort formatTag = 0;
        ushort bitsPerSample = 0;
        ReadOnlySpan<byte> dataSpan = default;
        var hasData = false;

        while (offset + 8 <= span.Length)
        {
            var chunkId = span.Slice(offset, 4);
            var chunkSize = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset + 4, 4));
            offset += 8;
            if (chunkSize < 0 || offset + chunkSize > span.Length)
            {
                break;
            }

            if (chunkId.SequenceEqual("fmt "u8) && chunkSize >= 16)
            {
                formatTag = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(offset, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(offset + 2, 2));
                sampleRate = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset + 4, 4));
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(offset + 14, 2));
            }
            else if (chunkId.SequenceEqual("data"u8))
            {
                dataSpan = span.Slice(offset, chunkSize);
                hasData = true;
                break;
            }

            offset += chunkSize + (chunkSize & 1);
        }

        if (!hasData || channels <= 0 || sampleRate <= 0)
        {
            error = "WAV file is missing valid fmt/data chunks.";
            return null;
        }

        if (formatTag == WaveFormatPcm && bitsPerSample == 16)
        {
            var count = dataSpan.Length / 2;
            var output = new float[count];
            for (var i = 0; i < count; i++)
            {
                output[i] = BinaryPrimitives.ReadInt16LittleEndian(dataSpan.Slice(i * 2, 2)) / 32768f;
            }
            return output;
        }

        if (formatTag == WaveFormatPcm && bitsPerSample == 24)
        {
            var count = dataSpan.Length / 3;
            var output = new float[count];
            for (var i = 0; i < count; i++)
            {
                var off = i * 3;
                var val = dataSpan[off] | (dataSpan[off + 1] << 8) | ((sbyte)dataSpan[off + 2] << 16);
                output[i] = val / 8_388_608f;
            }
            return output;
        }

        if (formatTag == WaveFormatIeeeFloat && bitsPerSample == 32)
        {
            var count = dataSpan.Length / 4;
            var output = new float[count];
            for (var i = 0; i < count; i++)
            {
                output[i] = Math.Clamp(BinaryPrimitives.ReadSingleLittleEndian(dataSpan.Slice(i * 4, 4)), -1f, 1f);
            }
            return output;
        }

        error = $"Unsupported WAV format (tag={formatTag}, {bitsPerSample}-bit). Use 16/24-bit PCM or 32-bit float WAV.";
        return null;
    }
}
