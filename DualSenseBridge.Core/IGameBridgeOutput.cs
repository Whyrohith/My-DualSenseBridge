namespace DualSenseBridge.Core;

/// <summary>
/// Boundary for optional future virtual-controller drivers that allow PC games to send
/// native DualSense USB telemetry over Bluetooth (e.g., virtual HID bridge).
/// Not yet backed by a kernel driver in this standalone build.
/// </summary>
public interface IGameBridgeOutput
{
    string Name { get; }
    bool IsAvailable { get; }
    string StatusMessage { get; }
}
