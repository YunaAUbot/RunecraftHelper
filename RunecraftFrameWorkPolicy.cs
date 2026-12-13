namespace RunecraftHelper;

using System;
using System.Collections.Generic;
using System.Diagnostics;

internal static class RunecraftFrameWorkPolicy
{
    // Building the localized BaseItemTypes map is an expensive remote-memory scan.
    // It is only needed by windows that actually render localized catalog rewards;
    // the panel overlay and locked-row highlight read their identity from live rows.
    public static bool NeedsLocalizedRewardMap(bool showMonolithRewards, bool showDebugWindow) =>
        showMonolithRewards || showDebugWindow;

    // A work item is one remote table node or row. Keep both the time and
    // item budgets so even a fast slice cannot enqueue an entire scan in one frame.
    internal static bool AdvanceScan(IEnumerator<ValueTuple> scan)
    {
        long start = Stopwatch.GetTimestamp();
        for (int count = 0; count < 128; count++)
        {
            if (!scan.MoveNext()) return false;
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 2) break;
        }
        return true;
    }
}
