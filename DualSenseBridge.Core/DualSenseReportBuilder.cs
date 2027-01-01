namespace DualSenseBridge.Core;

public enum DualSenseSpeakerRoute : byte
{
    HeadphonesOnly = 0x00,
    SpeakerAndHeadphones = 0x20,
    InternalSpeaker = 0x30
}

/// <summary>
/// Builds the 47-byte DualSense output state payload accepted by SDL3's
/// <c>SDL_SendGamepadEffect</c> API for both USB and Bluetooth connections
/// (SDL handles the Bluetooth 0x31 header and CRC-32 footer internally).
/// </summary>
public static class DualSenseReportBuilder
{
    public const int OutputStateSize = 47;
    private const int HeadphoneVolumeOffset = 4;
    private const int SpeakerVolumeOffset = 5;
    private const int AudioControlOffset = 7;
    private const int RightTriggerOffset = 10;
    private const int LeftTriggerOffset = 21;
    private const int AudioControl2Offset = 37;
    private const int PlayerLedsOffset = 43;
    private const int LightbarRedOffset = 44;
    private const int LightbarGreenOffset = 45;
    private const int LightbarBlueOffset = 46;

    // valid_flag0 (ucEnableBits1) bits for DS5EffectsState_t / dualsense_output_report_common
    private const byte EnableRightTrigger = 0x04;
    private const byte EnableLeftTrigger = 0x08;
    private const byte EnableHeadphoneVolume = 0x10;
    private const byte EnableSpeakerVolume = 0x20;
    private const byte EnableAudioControl = 0x80;

    // valid_flag1 (ucEnableBits2) bits
    private const byte EnableLightbarColor = 0x04;
    private const byte EnablePlayerLeds = 0x10;
    private const byte EnableAudioControl2 = 0x80;

    /// <summary>
    /// Maps a 0–100% UI speaker volume slider onto the DualSense internal speaker
    /// hardware range (<c>0x00</c> = muted, <c>0x3D–0x64</c> = audible floor to max).
    /// </summary>
    public static byte PercentToSpeakerHardwareVolume(int volumePercent)
    {
        if (volumePercent <= 0)
        {
            return 0x00;
        }

        var clamped = Math.Clamp(volumePercent, 1, 100);
        return (byte)Math.Clamp((int)Math.Round(0x3D + (clamped / 100.0) * (0x64 - 0x3D)), 0x3D, 0x64);
    }

    public static byte[] BuildState(
        TriggerConfig? leftTrigger,
        TriggerConfig? rightTrigger,
        (byte R, byte G, byte B)? lightbarRgb = null,
        byte? playerLedsMask = null,
        byte? speakerVolume = null,
        DualSenseSpeakerRoute? speakerRoute = null,
        byte? headphoneVolume = null,
        byte? speakerPreamp = null)
    {
        var state = new byte[OutputStateSize];
        byte enable1 = 0;
        byte enable2 = 0;

        if (headphoneVolume.HasValue)
        {
            enable1 |= EnableHeadphoneVolume;
            state[HeadphoneVolumeOffset] = (byte)Math.Clamp((int)headphoneVolume.Value, 0, 0x7F);
        }

        if (speakerVolume.HasValue)
        {
            enable1 |= EnableSpeakerVolume;
            state[SpeakerVolumeOffset] = (byte)Math.Clamp((int)speakerVolume.Value, 0, 0x64);
        }

        if (speakerRoute.HasValue)
        {
            enable1 |= EnableAudioControl;
            state[AudioControlOffset] = (byte)speakerRoute.Value;
        }

        if (speakerPreamp.HasValue)
        {
            enable2 |= EnableAudioControl2;
            state[AudioControl2Offset] = (byte)Math.Clamp((int)speakerPreamp.Value, 0, 0x07);
        }

        if (rightTrigger is not null)
        {
            enable1 |= EnableRightTrigger;
            var block = EncodeTrigger(rightTrigger);
            Buffer.BlockCopy(block, 0, state, RightTriggerOffset, block.Length);
        }

        if (leftTrigger is not null)
        {
            enable1 |= EnableLeftTrigger;
            var block = EncodeTrigger(leftTrigger);
            Buffer.BlockCopy(block, 0, state, LeftTriggerOffset, block.Length);
        }

        if (playerLedsMask.HasValue)
        {
            enable2 |= EnablePlayerLeds;
            state[PlayerLedsOffset] = (byte)(playerLedsMask.Value & 0x1F);
        }

        if (lightbarRgb.HasValue)
        {
            enable2 |= EnableLightbarColor;
            state[LightbarRedOffset] = lightbarRgb.Value.R;
            state[LightbarGreenOffset] = lightbarRgb.Value.G;
            state[LightbarBlueOffset] = lightbarRgb.Value.B;
        }

        state[0] = enable1;
        state[1] = enable2;
        return state;
    }

    /// <summary>
    /// Builds an audio-only HID state report that routes USB audio to the DualSense's
    /// internal mono speaker (instead of the 3.5 mm headphone jack) and sets its volume.
    /// </summary>
    public static byte[] BuildSpeakerAudioState(
        int volumePercent,
        DualSenseSpeakerRoute route = DualSenseSpeakerRoute.InternalSpeaker,
        byte speakerPreamp = 0x02) =>
        BuildState(
            leftTrigger: null,
            rightTrigger: null,
            lightbarRgb: null,
            playerLedsMask: null,
            speakerVolume: PercentToSpeakerHardwareVolume(volumePercent),
            speakerRoute: route,
            speakerPreamp: speakerPreamp);

    public static byte[] EncodeTrigger(TriggerConfig config) => config.Mode switch
    {
        TriggerEffectMode.ContinuousResistance =>
            [0x01, config.StartPosition, config.Force, 0, 0, 0, 0, 0, 0, 0, 0],
        TriggerEffectMode.WeaponBreak =>
            [0x02, config.StartPosition, Math.Max(config.EndPosition, (byte)(config.StartPosition + 1)), config.Force, 0, 0, 0, 0, 0, 0, 0],
        TriggerEffectMode.PulseVibration =>
            [0x06, config.Frequency == 0 ? (byte)20 : config.Frequency, config.Force, config.StartPosition, 0, 0, 0, 0, 0, 0, 0],
        _ =>
            [0x05, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]
    };

    public static (byte R, byte G, byte B) ParseHexColor(string? hex, (byte R, byte G, byte B)? fallback = null)
    {
        var def = fallback ?? (47, 128, 237);
        if (string.IsNullOrWhiteSpace(hex))
        {
            return def;
        }

        var clean = hex.Trim().TrimStart('#');
        if (clean.Length != 6)
        {
            return def;
        }

        if (byte.TryParse(clean[..2], System.Globalization.NumberStyles.HexNumber, null, out var r)
            && byte.TryParse(clean[2..4], System.Globalization.NumberStyles.HexNumber, null, out var g)
            && byte.TryParse(clean[4..6], System.Globalization.NumberStyles.HexNumber, null, out var b))
        {
            return (r, g, b);
        }

        return def;
    }
}
