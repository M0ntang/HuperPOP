using System.Diagnostics;

namespace HuperPOP.Win32.Compatibility;

public sealed record ConflictingWmInfo(string ProcessName, int Pid);

/// <summary>
/// Detects other running tiling window managers (GlazeWM, Komorebi, Whim, FancyWM)
/// so the user can pause them from the Dock with one click instead of fighting Alt hotkeys.
/// </summary>
public static class ConflictingWmDetector
{
    private static readonly string[] KnownWmProcesses = ["glazewm", "komorebi", "whim", "fancywm"];

    public static ConflictingWmInfo? DetectRunningConflict()
    {
        foreach (string name in KnownWmProcesses)
        {
            var procs = Process.GetProcessesByName(name);
            if (procs.Length > 0)
            {
                int pid = procs[0].Id;
                foreach (var p in procs)
                {
                    p.Dispose();
                }
                return new ConflictingWmInfo(name, pid);
            }
        }
        return null;
    }

    public static async Task<bool> TryPauseGlazeWmAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            // First try native CLI pause command so the user's GlazeWM session stays intact.
            var psi = new ProcessStartInfo("glazewm", "command wm-toggle-pause")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var proc = Process.Start(psi);
            if (proc is not null)
            {
                await proc.WaitForExitAsync(cancellationToken);
                if (proc.ExitCode == 0)
                {
                    return true;
                }
            }
        }
        catch
        {
            // Fall through to graceful process stop only when user explicitly clicks the button.
        }

        try
        {
            foreach (string procName in new[] { "glazewm-watcher", "glazewm" })
            {
                foreach (var p in Process.GetProcessesByName(procName))
                {
                    using (p)
                    {
                        p.Kill(entireProcessTree: true);
                    }
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }
}
