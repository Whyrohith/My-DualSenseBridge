using System.Text.Json;

namespace DualSenseBridge.Core;

public static class ProfileStore
{
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DualSenseBridge",
        "profiles.json");

    public static List<GameProfile> LoadOrCreateDefaults(string? path = null)
    {
        var target = path ?? DefaultPath;
        try
        {
            if (File.Exists(target))
            {
                var json = File.ReadAllText(target);
                var loaded = JsonSerializer.Deserialize<List<GameProfile>>(json);
                if (loaded is { Count: > 0 })
                {
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall through to clean defaults if profiles file is unreadable or corrupt.
        }

        var defaults = CreateDefaultProfiles();
        Save(defaults, target);
        return defaults;
    }

    public static void Save(IReadOnlyList<GameProfile> profiles, string? path = null)
    {
        var target = path ?? DefaultPath;
        var dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(profiles, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(target, json);
    }

    public static List<GameProfile> CreateDefaultProfiles() =>
    [
        new GameProfile
        {
            Id = "global-default",
            Name = "Global Default",
            Description = "Balanced baseline triggers and haptics for any PC game over USB or Bluetooth.",
            ProcessNames = [],
            LightbarHex = "#3B82F6",
            PlayerLedsMask = 0x04,
            SpeakerVolumePercent = 70,
            RumbleGainLowPercent = 100,
            RumbleGainHighPercent = 100,
            DefaultLeftTrigger = new TriggerConfig(TriggerEffectMode.Off, 0, 0, 0, 0),
            DefaultRightTrigger = new TriggerConfig(TriggerEffectMode.Off, 0, 0, 0, 0),
            Actions =
            [
                new ActionRule
                {
                    Name = "Light Trigger Click",
                    Input = ControllerInputTrigger.R2Press,
                    AnalogThresholdPercent = 70,
                    RumbleLowPercent = 25,
                    RumbleHighPercent = 45,
                    RumbleDurationMs = 70,
                    SpeakerCue = SpeakerCueKind.ReloadClick
                }
            ]
        },
        new GameProfile
        {
            Id = "tlou-part1",
            Name = "The Last of Us Part I",
            Description = "Heavy firearm break on R2, tense bow/aim draw on L2, crisp reload click, and melee punch haptics.",
            ProcessNames = ["tlou-i", "tlou-i-l", "tlou-ii"],
            LightbarHex = "#F59E0B",
            PlayerLedsMask = 0x0A,
            SpeakerVolumePercent = 85,
            RumbleGainLowPercent = 115,
            RumbleGainHighPercent = 110,
            DefaultLeftTrigger = new TriggerConfig(TriggerEffectMode.ContinuousResistance, 36, 0, 145, 0),
            DefaultRightTrigger = new TriggerConfig(TriggerEffectMode.WeaponBreak, 45, 130, 235, 0),
            Actions =
            [
                new ActionRule
                {
                    Name = "Weapon Fire",
                    Input = ControllerInputTrigger.R2Press,
                    AnalogThresholdPercent = 72,
                    RumbleLowPercent = 85,
                    RumbleHighPercent = 100,
                    RumbleDurationMs = 150,
                    SpeakerCue = SpeakerCueKind.Gunshot,
                    FlashLightbar = true,
                    LightbarFlashHex = "#FF6B35"
                },
                new ActionRule
                {
                    Name = "Aim / Bow Tension",
                    Input = ControllerInputTrigger.L2Hold,
                    AnalogThresholdPercent = 30,
                    OverrideRightTrigger = true,
                    RightTrigger = new TriggerConfig(TriggerEffectMode.WeaponBreak, 30, 150, 255, 0),
                    RumbleLowPercent = 15,
                    RumbleHighPercent = 20,
                    RumbleDurationMs = 45,
                    SpeakerCue = SpeakerCueKind.BowSnap
                },
                new ActionRule
                {
                    Name = "Melee Strike",
                    Input = ControllerInputTrigger.SquarePress,
                    RumbleLowPercent = 75,
                    RumbleHighPercent = 55,
                    RumbleDurationMs = 120,
                    SpeakerCue = SpeakerCueKind.HeavyImpact
                },
                new ActionRule
                {
                    Name = "Reload / Swap",
                    Input = ControllerInputTrigger.R1Press,
                    RumbleLowPercent = 20,
                    RumbleHighPercent = 40,
                    RumbleDurationMs = 55,
                    SpeakerCue = SpeakerCueKind.ReloadClick
                }
            ]
        },
        new GameProfile
        {
            Id = "god-of-war",
            Name = "God of War / Ragnarök",
            Description = "Leviathan Axe throw resistance, sharp shield parry clang, and heavy cleave rumble.",
            ProcessNames = ["GoW", "GoWR"],
            LightbarHex = "#38BDF8",
            PlayerLedsMask = 0x15,
            SpeakerVolumePercent = 85,
            RumbleGainLowPercent = 120,
            RumbleGainHighPercent = 115,
            DefaultLeftTrigger = new TriggerConfig(TriggerEffectMode.ContinuousResistance, 30, 0, 130, 0),
            DefaultRightTrigger = new TriggerConfig(TriggerEffectMode.WeaponBreak, 50, 135, 225, 0),
            Actions =
            [
                new ActionRule
                {
                    Name = "Shield Parry",
                    Input = ControllerInputTrigger.L1Press,
                    RumbleLowPercent = 65,
                    RumbleHighPercent = 100,
                    RumbleDurationMs = 115,
                    SpeakerCue = SpeakerCueKind.ParryClang,
                    FlashLightbar = true,
                    LightbarFlashHex = "#7DD3FC"
                },
                new ActionRule
                {
                    Name = "Heavy Attack / Axe Throw",
                    Input = ControllerInputTrigger.R2Press,
                    AnalogThresholdPercent = 65,
                    RumbleLowPercent = 95,
                    RumbleHighPercent = 80,
                    RumbleDurationMs = 190,
                    SpeakerCue = SpeakerCueKind.HeavyImpact,
                    FlashLightbar = true,
                    LightbarFlashHex = "#EF4444"
                },
                new ActionRule
                {
                    Name = "Light Slash",
                    Input = ControllerInputTrigger.R1Press,
                    RumbleLowPercent = 30,
                    RumbleHighPercent = 45,
                    RumbleDurationMs = 60,
                    SpeakerCue = SpeakerCueKind.ReloadClick
                },
                new ActionRule
                {
                    Name = "Axe Recall",
                    Input = ControllerInputTrigger.TrianglePress,
                    RumbleLowPercent = 50,
                    RumbleHighPercent = 70,
                    RumbleDurationMs = 130,
                    SpeakerCue = SpeakerCueKind.BowSnap,
                    FlashLightbar = true,
                    LightbarFlashHex = "#60A5FA"
                }
            ]
        },
        new GameProfile
        {
            Id = "spider-man",
            Name = "Marvel's Spider-Man",
            Description = "Web-swing progressive trigger pull on R2 with light crisp zip feedback.",
            ProcessNames = ["Spider-Man", "MilesMorales", "Spider-Man2"],
            LightbarHex = "#EF4444",
            PlayerLedsMask = 0x1F,
            SpeakerVolumePercent = 75,
            RumbleGainLowPercent = 95,
            RumbleGainHighPercent = 105,
            DefaultLeftTrigger = new TriggerConfig(TriggerEffectMode.ContinuousResistance, 40, 0, 95, 0),
            DefaultRightTrigger = new TriggerConfig(TriggerEffectMode.ContinuousResistance, 30, 0, 120, 0),
            Actions =
            [
                new ActionRule
                {
                    Name = "Web Swing",
                    Input = ControllerInputTrigger.R2Press,
                    AnalogThresholdPercent = 55,
                    RumbleLowPercent = 25,
                    RumbleHighPercent = 55,
                    RumbleDurationMs = 85,
                    SpeakerCue = SpeakerCueKind.BowSnap
                },
                new ActionRule
                {
                    Name = "Web Zip / Impact",
                    Input = ControllerInputTrigger.L2Hold,
                    AnalogThresholdPercent = 65,
                    RumbleLowPercent = 35,
                    RumbleHighPercent = 45,
                    RumbleDurationMs = 70,
                    SpeakerCue = SpeakerCueKind.ReloadClick
                }
            ]
        },
        new GameProfile
        {
            Id = "rapid-fire-fps",
            Name = "FPS Rapid Fire / Racing",
            Description = "Pulsing machine-gun R2 vibration and firm progressive brake pedal on L2.",
            ProcessNames = [],
            LightbarHex = "#22C55E",
            PlayerLedsMask = 0x0E,
            SpeakerVolumePercent = 80,
            RumbleGainLowPercent = 110,
            RumbleGainHighPercent = 120,
            DefaultLeftTrigger = new TriggerConfig(TriggerEffectMode.ContinuousResistance, 25, 0, 190, 0),
            DefaultRightTrigger = new TriggerConfig(TriggerEffectMode.PulseVibration, 35, 0, 210, 24),
            Actions =
            [
                new ActionRule
                {
                    Name = "Full-Auto Burst",
                    Input = ControllerInputTrigger.R2Press,
                    AnalogThresholdPercent = 55,
                    RumbleLowPercent = 70,
                    RumbleHighPercent = 90,
                    RumbleDurationMs = 110,
                    SpeakerCue = SpeakerCueKind.Gunshot
                }
            ]
        }
    ];
}
