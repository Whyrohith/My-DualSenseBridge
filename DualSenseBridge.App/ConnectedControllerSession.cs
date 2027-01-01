using System.Windows;
using DualSenseBridge.Core;
using SDL3;

namespace DualSenseBridge.App;

/// <summary>
/// Tracks live input, sensors, lighting, audio endpoint, and active game profile for
/// one physically connected DualSense controller so multiple controllers run independently.
/// </summary>
internal sealed class ConnectedControllerSession
{
    public uint InstanceId { get; init; }
    public IntPtr Handle { get; init; }
    public int SlotNumber { get; set; }
    public string Name { get; set; } = "DualSense Wireless Controller";
    public string? Serial { get; set; }
    public bool IsUsbConnected { get; set; }
    public string TransportLabel { get; set; } = "Bluetooth";
    public AudioOutputDeviceInfo? SpeakerDevice { get; set; }
    public string? BluetoothHidPath { get; set; }
    public GameProfile ActiveProfile { get; set; } = new();

    // Per-controller action & trigger state
    public HashSet<ControllerInputTrigger> PreviousActiveInputs { get; } = [];
    public bool L2OverrideActive { get; set; }
    public int LastSpeakerRouteVolume { get; set; } = -1;

    // Continuous vibration test state
    public bool RumbleActive { get; set; }
    public DateTime NextRumbleRefresh { get; set; } = DateTime.MinValue;

    // Gyroscope & accelerometer state
    public bool GyroEnabled { get; set; }
    public bool AccelerometerEnabled { get; set; }
    public float[] GyroData { get; } = new float[3];
    public float[] AccelerationData { get; } = new float[3];
    public float[] FilteredAcceleration { get; } = new float[3];
    public bool AccelerationFilterInitialized { get; set; }
    public bool GravityReferenceSet { get; set; }
    public double GravityReferencePitch { get; set; }
    public double GravityReferenceRoll { get; set; }
    public double PitchAngle { get; set; }
    public double YawAngle { get; set; }
    public double RollAngle { get; set; }
    public DateTime LastMotionSample { get; set; } = DateTime.MinValue;

    // Touchpad trail state
    public bool TouchpadWasDown { get; set; }
    public double TouchStartX { get; set; }
    public double TouchStartY { get; set; }
    public double LastTouchX { get; set; }
    public double LastTouchY { get; set; }
    public DateTime TouchEndedAt { get; set; } = DateTime.MinValue;
    public Queue<Point> TouchTrail { get; } = new();

    // Dynamic lighting, flash & rainbow wave state
    public string? ActiveDynamicLightHex { get; set; }
    public bool FlashActive { get; set; }
    public DateTime FlashExpiresAt { get; set; } = DateTime.MinValue;
    public double RainbowHue { get; set; }
    public DateTime LastRainbowTick { get; set; } = DateTime.UtcNow;
    public DateTime LastLiveLightSent { get; set; } = DateTime.MinValue;

    // Battery state
    public bool LowBatteryWarned { get; set; }
    public SDL.PowerState PowerState { get; set; } = SDL.PowerState.Unknown;
    public int BatteryPercent { get; set; } = -1;

    public string DisplayName => $"P{SlotNumber} · {ShortName} ({TransportLabel})";

    public string ShortName =>
        Name.Contains("DualSense Edge", StringComparison.OrdinalIgnoreCase)
            ? "DualSense Edge"
            : Name.Contains("DualSense", StringComparison.OrdinalIgnoreCase)
                ? "DualSense"
                : Name;

    public override string ToString() => DisplayName;
}
