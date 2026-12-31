using System.Diagnostics;

namespace DualSenseBridge.Core;

/// <summary>
/// Safely detects running PC games by process name only (no memory inspection or injection).
/// </summary>
public static class RunningGameDetector
{
    public static GameProfile? DetectMatchingProfile(IReadOnlyList<GameProfile> profiles, out string? matchedProcess)
    {
        matchedProcess = null;
        if (profiles.Count == 0)
        {
            return null;
        }

        HashSet<string> running;
        try
        {
            running = Process.GetProcesses()
                .Select(p =>
                {
                    try { return p.ProcessName; }
                    catch { return string.Empty; }
                    finally { p.Dispose(); }
                })
                .Where(n => n.Length > 0)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return null;
        }

        foreach (var profile in profiles)
        {
            foreach (var target in profile.ProcessNames)
            {
                var normalized = target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? target[..^4]
                    : target;
                if (normalized.Length > 0 && running.Contains(normalized))
                {
                    matchedProcess = normalized + ".exe";
                    return profile;
                }
            }
        }

        return null;
    }
}
