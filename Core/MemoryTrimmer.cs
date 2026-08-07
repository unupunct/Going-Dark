using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using GoingDark.Core.Diagnostics;

namespace GoingDark.Core;

/// <summary>
/// GOING DARK spends almost all of its life sitting in the tray doing nothing. Compacting the
/// heap and releasing the working set after each burst of work keeps that idle footprint small;
/// the pages come back on demand the next time the window is opened.
/// </summary>
public static class MemoryTrimmer
{
    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    private static DateTime _lastTrim = DateTime.MinValue;

    public static void Trim(string reason)
    {
        // Never let this turn into a busy loop of collections.
        if ((DateTime.UtcNow - _lastTrim).TotalSeconds < 5) return;
        _lastTrim = DateTime.UtcNow;

        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);

            using var self = Process.GetCurrentProcess();
            EmptyWorkingSet(self.Handle);

            self.Refresh();
            DiagLog.Debug("Memory", $"trimmed after {reason} - working set now " +
                                    $"{self.WorkingSet64 / (1024 * 1024)} MB");
        }
        catch (Exception ex)
        {
            DiagLog.Debug("Memory", $"trim failed ({ex.GetType().Name})");
        }
    }
}
