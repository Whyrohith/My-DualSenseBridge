using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Concentus;
using Concentus.Enums;
using DualSenseBridge.Core;
using SDL3;

namespace DualSenseBridge.App;

public sealed record BluetoothHidEndpoint(string Path, ushort ProductId, string? Serial);

/// <summary>
/// Streams DualSense built-in speaker audio directly over Bluetooth HID using report
/// <c>0x36</c> (398 bytes) with Concentus Opus CBR 160 kbps framing (200 bytes/frame),
/// 512→480 resampling paced at 512/48000 s (10.667 ms), config mask <c>0xFE</c> (keeps
/// mic duplex off so gamepad input stays clean), and CRC-32 seeded with <c>0xA2</c>.
/// </summary>
public static class DualSenseBluetoothAudio
{
    private const ushort SonyVendorId = 0x054C;
    private const ushort DualSenseProductId = 0x0CE6;
    private const ushort DualSenseEdgeProductId = 0x0DF2;
    private const string BluetoothServiceUuid = "00001124-0000-1000-8000-00805f9b34fb";

    private const int SampleRate = 48_000;
    private const int InputBlockFrames = 512;      // matches DualSense BT audio clock (10.667 ms)
    private const int OpusFrameSamples = 480;      // 10 ms frame @ 48 kHz after resampling
    private const int OpusBitrate = 160_000;       // hard CBR -> exactly 200 bytes/frame
    private const int SpeakerPayloadBytes = 200;
    private const int HapticsPayloadBytes = 64;
    private const int StateSnapshotSize = 63;
    private const int Report31Size = 78;
    private const int Report36Size = 398;

    private const byte AudioSectionMaskSpeakerOnly = 0xFE; // bit 0 cleared = no mic duplex / phantom input
    private const byte SubPacketSpeaker = 0x13;
    private const byte SubPacketHaptics = 0x12;
    private const byte SubPacketState = 0x10;
    private const byte SubPacketConfig = 0x11;
    private const byte AudioPathSpeaker = 0x30;
    private const byte SpeakerPreampGain = 0x02;

    private static readonly uint[] Crc32Table = BuildCrc32Table();
    private static readonly ConcurrentDictionary<string, DeviceStreamState> StreamStates = new(StringComparer.OrdinalIgnoreCase);

    private sealed class DeviceStreamState
    {
        public readonly object Gate = new();
        public int Seq;
        public byte Counter;
    }

    public static IReadOnlyList<BluetoothHidEndpoint> EnumerateBluetoothDualSensePaths()
    {
        var results = new List<BluetoothHidEndpoint>();
        var listPtr = SDL.HIDEnumerate(SonyVendorId, 0);
        if (listPtr == IntPtr.Zero)
        {
            return results;
        }

        try
        {
            var current = listPtr;
            while (current != IntPtr.Zero)
            {
                var info = Marshal.PtrToStructure<SDL.HIDDeviceInfo>(current);
                var isDualSense = info.ProductID is DualSenseProductId or DualSenseEdgeProductId;
                var path = info.Path ?? string.Empty;
                var isBluetooth = info.BusType == SDL.HIDBusType.Bluetooth
                    || path.Contains(BluetoothServiceUuid, StringComparison.OrdinalIgnoreCase)
                    || path.Contains("bthenum", StringComparison.OrdinalIgnoreCase);

                if (isDualSense && isBluetooth && !string.IsNullOrWhiteSpace(path))
                {
                    var serial = info.SerialNumber != IntPtr.Zero
                        ? Marshal.PtrToStringUni(info.SerialNumber)?.Trim()
                        : null;
                    results.Add(new BluetoothHidEndpoint(path, info.ProductID, serial));
                }

                current = info.Next;
            }
        }
        finally
        {
            SDL.HIDFreeEnumeration(listPtr);
        }

        return results;
    }

    public static BluetoothHidEndpoint? FindMatchingEndpoint(string? serial, IReadOnlySet<string> excludedPaths)
    {
        var endpoints = EnumerateBluetoothDualSensePaths();
        if (endpoints.Count == 0)
        {
            return null;
        }

        var available = endpoints.Where(e => !excludedPaths.Contains(e.Path)).ToList();
        if (available.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(serial))
        {
            var cleanSerial = NormalizeSerial(serial);
            var exact = available.FirstOrDefault(e =>
                !string.IsNullOrWhiteSpace(e.Serial)
                && string.Equals(NormalizeSerial(e.Serial), cleanSerial, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }
        }

        return available[0];
    }

    /// <summary>
    /// Sends the Bluetooth report <c>0x31</c> speaker-enable + preamp packet so the DualSense
    /// routes Opus speaker payloads to its built-in mono speaker.
    /// </summary>
    public static SpeakerPlaybackResult SendSpeakerEnableReport(string hidPath, int volumePercent)
    {
        var state = StreamStates.GetOrAdd(hidPath, _ => new DeviceStreamState());
        lock (state.Gate)
        {
            var dev = SDL.HIDOpenPath(hidPath);
            if (dev == IntPtr.Zero)
            {
                return new SpeakerPlaybackResult(false, $"BT HID open failed: {SDL.GetError()}");
            }

            try
            {
                var report = BuildSpeakerSetupReport(state.Seq, volumePercent);
                state.Seq = (state.Seq + 1) & 0x0F;
                var written = SDL.HIDWrite(dev, report, (nuint)report.Length);
                if (written < 0)
                {
                    return new SpeakerPlaybackResult(false, $"BT speaker-enable write failed: {SDL.GetError()}");
                }

                return new SpeakerPlaybackResult(true, $"BT speaker route enabled (0x31, preamp=2, vol=0x{DualSenseReportBuilder.PercentToSpeakerHardwareVolume(volumePercent):X2}).");
            }
            finally
            {
                SDL.HIDClose(dev);
            }
        }
    }

    /// <summary>
    /// Renders and streams a cue straight to the DualSense's built-in speaker over Bluetooth HID
    /// (<c>0x36</c> Opus CBR 160 kbps). Calls <paramref name="onResult"/> on completion/failure.
    /// </summary>
    public static void PlayCueOverBluetoothAsync(
        string hidPath,
        SpeakerCueKind cue,
        int volumePercent,
        string? customWavPath,
        Action<SpeakerPlaybackResult> onResult)
    {
        if (cue == SpeakerCueKind.None)
        {
            return;
        }

        if (volumePercent <= 0)
        {
            onResult(new SpeakerPlaybackResult(false, "Speaker volume is 0%."));
            return;
        }

        _ = Task.Run(() =>
        {
            if (!ControllerSpeakerEngine.TryRenderCueToFloat(cue, customWavPath, out var rawSamples, out var sourceRate, out var sourceChannels, out var err))
            {
                onResult(new SpeakerPlaybackResult(false, err ?? "Could not render audio cue."));
                return;
            }

            var result = StreamSamplesOverBluetooth(hidPath, rawSamples, sourceRate, sourceChannels, volumePercent);
            onResult(result);
        });
    }

    public static SpeakerPlaybackResult StreamSamplesOverBluetooth(
        string hidPath,
        float[] sourceSamples,
        int sourceRate,
        int sourceChannels,
        int volumePercent)
    {
        if (sourceSamples.Length == 0)
        {
            return new SpeakerPlaybackResult(false, "Audio buffer was empty.");
        }

        // Convert to mono @ 48 kHz (averaging stereo L+R so the single built-in speaker never drops a channel).
        var mono48k = ConvertToMono48k(sourceSamples, sourceRate, sourceChannels);
        var state = StreamStates.GetOrAdd(hidPath, _ => new DeviceStreamState());

        lock (state.Gate)
        {
            var dev = SDL.HIDOpenPath(hidPath);
            if (dev == IntPtr.Zero)
            {
                return new SpeakerPlaybackResult(false, $"Could not open DualSense Bluetooth HID: {SDL.GetError()}");
            }

            try
            {
                var hwVol = DualSenseReportBuilder.PercentToSpeakerHardwareVolume(volumePercent);
                var setupReport = BuildSpeakerSetupReport(state.Seq, volumePercent);
                state.Seq = (state.Seq + 1) & 0x0F;
                if (SDL.HIDWrite(dev, setupReport, (nuint)setupReport.Length) < 0)
                {
                    return new SpeakerPlaybackResult(false, $"BT speaker setup write failed: {SDL.GetError()}");
                }

                // Pure-C# Concentus Opus encoder matching DualSense BT expectations:
                // 48 kHz stereo, 480 samples (10 ms), hard CBR 160 kbps -> 200 bytes/frame.
                var encoder = OpusCodecFactory.CreateEncoder(SampleRate, 2, OpusApplication.OPUS_APPLICATION_AUDIO);
                encoder.Bitrate = OpusBitrate;
                encoder.UseVBR = false;
                encoder.Complexity = 0;

                var stereoPcm480 = new short[OpusFrameSamples * 2];
                var opusBuf = new byte[SpeakerPayloadBytes + 64];
                var block512 = new float[InputBlockFrames];

                // Pad 2 silent preroll frames + 3 tail drain frames so BT amp wakes cleanly and doesn't clip.
                const int prerollFrames = 2;
                const int tailFrames = 3;
                var totalBlocks = prerollFrames + (int)Math.Ceiling(mono48k.Length / (double)InputBlockFrames) + tailFrames;

                var frameIntervalTicks = (long)Math.Round(Stopwatch.Frequency * (InputBlockFrames / (double)SampleRate));
                var sw = Stopwatch.StartNew();
                var nextTick = sw.ElapsedTicks;
                var framesSent = 0;

                for (var b = 0; b < totalBlocks; b++)
                {
                    Array.Clear(block512);
                    var dataBlock = b - prerollFrames;
                    if (dataBlock >= 0)
                    {
                        var startSample = dataBlock * InputBlockFrames;
                        var remaining = mono48k.Length - startSample;
                        if (remaining > 0)
                        {
                            Array.Copy(mono48k, startSample, block512, 0, Math.Min(InputBlockFrames, remaining));
                        }
                    }

                    // Resample 512 -> 480 samples and duplicate mono into stereo L/R for Opus.
                    for (var i = 0; i < OpusFrameSamples; i++)
                    {
                        var pos = i * ((InputBlockFrames - 1) / (double)(OpusFrameSamples - 1));
                        var idx0 = (int)pos;
                        var idx1 = Math.Min(idx0 + 1, InputBlockFrames - 1);
                        var frac = (float)(pos - idx0);
                        var sampleF = block512[idx0] * (1f - frac) + block512[idx1] * frac;
                        var sample16 = (short)Math.Clamp(sampleF * 32000f, short.MinValue, short.MaxValue);
                        stereoPcm480[i * 2] = sample16;
                        stereoPcm480[i * 2 + 1] = sample16;
                    }

                    Array.Clear(opusBuf);
                    var encodedLen = encoder.Encode(stereoPcm480.AsSpan(), OpusFrameSamples, opusBuf.AsSpan(), SpeakerPayloadBytes);
                    if (encodedLen < 0)
                    {
                        return new SpeakerPlaybackResult(false, $"Opus encode failed ({encodedLen}).");
                    }

                    var pkt = BuildReport36(state.Seq, state.Counter, hwVol, opusBuf.AsSpan(0, Math.Min(encodedLen, SpeakerPayloadBytes)));
                    state.Seq = (state.Seq + 1) & 0x0F;
                    state.Counter = unchecked((byte)(state.Counter + 1));

                    var written = SDL.HIDWrite(dev, pkt, (nuint)pkt.Length);
                    if (written < 0)
                    {
                        return new SpeakerPlaybackResult(false, $"BT HID audio write failed at frame {b}: {SDL.GetError()}");
                    }

                    framesSent++;
                    nextTick += frameIntervalTicks;

                    // Precise 10.667 ms pacing (matches DualSense BT audio clock to prevent stutter).
                    var remainingTicks = nextTick - sw.ElapsedTicks;
                    if (remainingTicks > 0)
                    {
                        var remainingMs = remainingTicks * 1000.0 / Stopwatch.Frequency;
                        if (remainingMs > 2.0)
                        {
                            Thread.Sleep((int)(remainingMs - 1.5));
                        }

                        while (sw.ElapsedTicks < nextTick)
                        {
                            Thread.SpinWait(20);
                        }
                    }
                }

                return new SpeakerPlaybackResult(true, $"Played on DualSense speaker via Bluetooth HID (0x36 Opus, {framesSent} frames)");
            }
            catch (Exception ex)
            {
                return new SpeakerPlaybackResult(false, $"BT speaker error: {ex.Message}");
            }
            finally
            {
                SDL.HIDClose(dev);
            }
        }
    }

    private static byte[] BuildSpeakerSetupReport(int seq, int volumePercent)
    {
        var report = new byte[Report31Size];
        report[0] = 0x31;
        report[1] = (byte)((seq & 0x0F) << 4);
        report[2] = 0x10; // DS_OUTPUT_TAG
        report[3] = 0xA0; // valid_flag0: AUDIO_CONTROL_ENABLE | SPEAKER_VOLUME_ENABLE
        report[4] = 0x80; // valid_flag1: AUDIO_CONTROL2_ENABLE
        report[8] = DualSenseReportBuilder.PercentToSpeakerHardwareVolume(volumePercent);
        report[10] = AudioPathSpeaker;  // route audio to internal speaker
        report[40] = SpeakerPreampGain; // preamp gain = 2

        AppendBluetoothCrc32(report);
        return report;
    }

    private static byte[] BuildReport36(int seq, byte counter, byte hwSpeakerVol, ReadOnlySpan<byte> opusFrame)
    {
        var pkt = new byte[Report36Size];
        pkt[0] = 0x36;
        pkt[1] = (byte)((seq & 0x0F) << 4);

        // Sub-packet 0x11: audio configuration (mask 0xFE keeps mic duplex OFF -> clean gamepad input).
        pkt[2] = SubPacketConfig | 0x80;
        pkt[3] = 7;
        pkt[4] = AudioSectionMaskSpeakerOnly;
        pkt[5] = HapticsPayloadBytes;
        pkt[6] = HapticsPayloadBytes;
        pkt[7] = HapticsPayloadBytes;
        pkt[8] = HapticsPayloadBytes;
        pkt[9] = HapticsPayloadBytes;
        pkt[10] = counter;

        // Sub-packet 0x10: audio-only state snapshot (preserves user's active triggers & lightbar!).
        pkt[11] = SubPacketState | 0x80;
        pkt[12] = StateSnapshotSize;
        const int s = 13;
        pkt[s + 0] = 0xE0; // valid_flag0: AUDIO_CONTROL_ENABLE | MIC_VOLUME_ENABLE | SPEAKER_VOLUME_ENABLE
        pkt[s + 1] = 0x80; // valid_flag1: AUDIO_CONTROL2_ENABLE
        pkt[s + 4] = 0x7F; // headphone volume
        pkt[s + 5] = hwSpeakerVol;
        pkt[s + 6] = 0x00; // mic volume = 0 (muted)
        pkt[s + 7] = AudioPathSpeaker;
        pkt[s + 9] = 0x10; // power_save_control: mic mute bit
        pkt[s + 37] = SpeakerPreampGain;

        // Sub-packet 0x12: haptics (silent for pure cue playback so it doesn't interfere with rumble).
        pkt[76] = SubPacketHaptics | 0x80;
        pkt[77] = HapticsPayloadBytes;

        // Sub-packet 0x13: internal speaker Opus frame (200 bytes CBR).
        pkt[142] = SubPacketSpeaker | 0x80;
        pkt[143] = SpeakerPayloadBytes;
        opusFrame.CopyTo(pkt.AsSpan(144, SpeakerPayloadBytes));

        AppendBluetoothCrc32(pkt);
        return pkt;
    }

    private static void AppendBluetoothCrc32(byte[] report)
    {
        var crc = ComputeCrc32SeededA2(report.AsSpan(0, report.Length - 4));
        BinaryPrimitives.WriteUInt32LittleEndian(report.AsSpan(report.Length - 4, 4), crc);
    }

    private static uint ComputeCrc32SeededA2(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        crc = (crc >> 8) ^ Crc32Table[(crc ^ 0xA2) & 0xFF];
        foreach (var b in data)
        {
            crc = (crc >> 8) ^ Crc32Table[(crc ^ b) & 0xFF];
        }
        return ~crc;
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var bit = 0; bit < 8; bit++)
            {
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            }
            table[i] = c;
        }
        return table;
    }

    private static float[] ConvertToMono48k(float[] source, int sourceRate, int sourceChannels)
    {
        var ch = Math.Max(1, sourceChannels);
        var sourceFrames = source.Length / ch;
        if (sourceFrames == 0)
        {
            return [];
        }

        // First downmix to mono (0.5 * (L + R) for stereo so neither channel is dropped).
        var mono = new float[sourceFrames];
        if (ch == 1)
        {
            Array.Copy(source, mono, sourceFrames);
        }
        else
        {
            for (var i = 0; i < sourceFrames; i++)
            {
                var sum = 0f;
                var baseIdx = i * ch;
                for (var c = 0; c < Math.Min(2, ch); c++)
                {
                    sum += source[baseIdx + c];
                }
                mono[i] = sum / Math.Min(2, ch);
            }
        }

        if (sourceRate == SampleRate)
        {
            return mono;
        }

        var targetFrames = (int)Math.Ceiling(sourceFrames * (SampleRate / (double)sourceRate));
        var resampled = new float[targetFrames];
        var ratio = sourceRate / (double)SampleRate;
        for (var i = 0; i < targetFrames; i++)
        {
            var pos = i * ratio;
            var idx0 = Math.Clamp((int)pos, 0, sourceFrames - 1);
            var idx1 = Math.Min(idx0 + 1, sourceFrames - 1);
            var frac = (float)(pos - idx0);
            resampled[i] = mono[idx0] * (1f - frac) + mono[idx1] * frac;
        }

        return resampled;
    }

    private static string NormalizeSerial(string raw) =>
        raw.Replace(":", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).Trim();
}
