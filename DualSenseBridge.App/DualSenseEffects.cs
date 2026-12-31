using DualSenseBridge.Core;
using SDL3;

namespace DualSenseBridge.App;

public enum TriggerEffectPreset
{
    Off,
    SteadyResistance,
    WeaponStop
}

public static class DualSenseEffects
{
    public static bool ApplyTriggerPreset(IntPtr gamepad, TriggerEffectPreset preset)
    {
        var config = preset switch
        {
            TriggerEffectPreset.SteadyResistance => new TriggerConfig(TriggerEffectMode.ContinuousResistance, 0x00, 0x00, 0x64),
            TriggerEffectPreset.WeaponStop => new TriggerConfig(TriggerEffectMode.WeaponBreak, 0x20, 0x50, 0xFF),
            _ => TriggerConfig.Off
        };

        var outputState = DualSenseReportBuilder.BuildState(config, config);
        return SDL.SendGamepadEffect(gamepad, outputState, outputState.Length);
    }
}
