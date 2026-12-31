namespace DualSenseBridge.Core;

public enum TriggerEffectMode
{
    Off = 0,
    ContinuousResistance = 1,
    WeaponBreak = 2,
    PulseVibration = 3
}

public enum ControllerInputTrigger
{
    None = 0,
    L2Hold = 1,
    R2Press = 2,
    L1Press = 3,
    R1Press = 4,
    CrossPress = 5,
    CirclePress = 6,
    SquarePress = 7,
    TrianglePress = 8,
    DpadUpPress = 9,
    DpadDownPress = 10,
    L3Press = 11,
    R3Press = 12,
    DpadLeftPress = 13,
    DpadRightPress = 14
}

public enum SpeakerCueKind
{
    None = 0,
    Gunshot = 1,
    BowSnap = 2,
    ParryClang = 3,
    HeavyImpact = 4,
    ReloadClick = 5,
    CustomWav = 6
}

public sealed record TriggerConfig(
    TriggerEffectMode Mode,
    byte StartPosition,
    byte EndPosition,
    byte Force,
    byte Frequency = 20)
{
    public static TriggerConfig Off => new(TriggerEffectMode.Off, 0, 0, 0, 0);
}

public sealed class ActionRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "New Action";
    public ControllerInputTrigger Input { get; set; } = ControllerInputTrigger.R2Press;
    public int AnalogThresholdPercent { get; set; } = 60;
    public bool Enabled { get; set; } = true;

    public bool OverrideLeftTrigger { get; set; }
    public TriggerConfig? LeftTrigger { get; set; }
    public bool OverrideRightTrigger { get; set; }
    public TriggerConfig? RightTrigger { get; set; }

    public int RumbleLowPercent { get; set; } = 40;
    public int RumbleHighPercent { get; set; } = 60;
    public int RumbleDurationMs { get; set; } = 120;

    public SpeakerCueKind SpeakerCue { get; set; } = SpeakerCueKind.None;
    public string? CustomWavPath { get; set; }

    public bool FlashLightbar { get; set; }
    public string LightbarFlashHex { get; set; } = "#FFFFFF";
}

public sealed class GameProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "Custom Profile";
    public string Description { get; set; } = string.Empty;
    public List<string> ProcessNames { get; set; } = [];
    public string LightbarHex { get; set; } = "#2F80ED";
    public bool EnableRainbowWave { get; set; }
    public int RainbowSpeed { get; set; } = 35;
    public bool EnableDynamicButtonLighting { get; set; }
    public Dictionary<ControllerInputTrigger, string> DynamicButtonLightColors { get; set; } = [];
    public byte PlayerLedsMask { get; set; } = 0x04;
    public int SpeakerVolumePercent { get; set; } = 75;
    public int RumbleGainLowPercent { get; set; } = 100;
    public int RumbleGainHighPercent { get; set; } = 100;
    public TriggerConfig DefaultLeftTrigger { get; set; } = TriggerConfig.Off;
    public TriggerConfig DefaultRightTrigger { get; set; } = TriggerConfig.Off;
    public List<ActionRule> Actions { get; set; } = [];
}
