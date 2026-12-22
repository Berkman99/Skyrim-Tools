using System.Windows.Threading;
using Microsoft.Diagnostics.Runtime;
using NpcAppearanceManager.Core.Logging;

namespace NpcAppearanceManager.App;

/// <summary>
/// NAM stuck, in NAM.log: when its window stops responding for 10 seconds, or NAM doesn't finish closing within 10 seconds
/// of you closing it, NAM.log gets where every part of NAM was at that moment (each thread's calls, innermost first).
/// Read from NAM itself, so it covers any step, now or added later, without lines of its own.
/// </summary>
internal static class HangWatch
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static int _uiThread;
    private static long _answered = Environment.TickCount64;
    private static long _closingSince;

    public static void Start(Dispatcher ui)
    {
        _uiThread = ui.Thread.ManagedThreadId;
        var watcher = new Thread(() => Watch(ui)) { IsBackground = true, Name = "NAM stuck watcher" };
        watcher.Start();
    }

    /// <summary>You closed NAM: from now on it has 10 seconds to be gone.</summary>
    public static void Closing() => Interlocked.CompareExchange(ref _closingSince, Environment.TickCount64, 0);

    private static void Watch(Dispatcher ui)
    {
        var reported = false;
        var closeReported = false;
        while (true)
        {
            // The window answers when it handles this; a window that doesn't for 10 seconds is stuck.
            try { ui.BeginInvoke(DispatcherPriority.Send, () => Interlocked.Exchange(ref _answered, Environment.TickCount64)); }
            catch (Exception failure) { NamLog.Failed(failure); }
            Thread.Sleep(1000);
            var now = Environment.TickCount64;
            var silent = TimeSpan.FromMilliseconds(now - Interlocked.Read(ref _answered));
            var closing = Interlocked.Read(ref _closingSince);
            if (closing != 0 && !closeReported && TimeSpan.FromMilliseconds(now - closing) > Limit)
            {
                closeReported = true;
                Report($"NAM is stuck closing: still running {TimeSpan.FromMilliseconds(now - closing).TotalSeconds:0} s after you closed it" +
                       (ui.HasShutdownFinished ? " (its window is gone; what's still running keeps it open)" : ""));
            }
            else if (closing == 0 && silent > Limit && !reported)
            {
                reported = true;
                Report($"NAM stopped responding: its window hasn't answered for {silent.TotalSeconds:0} s");
            }
            else if (silent < Limit && reported)
            {
                reported = false;
                NamLog.Write("NAM responds again.");
            }
        }
    }

    /// <summary>Where every part of NAM is now, in NAM.log.</summary>
    public static void Report(string why)
    {
        NamLog.Write(why + ". Where each part of NAM is:");
        foreach (var line in Threads()) NamLog.Write(line);
    }

    /// <summary>
    /// Each thread with its calls (NAM's, the mugshot maker's and the ones around them), innermost first. Threads only
    /// waiting for work are counted, not written.
    /// </summary>
    internal static List<string> Threads()
    {
        var lines = new List<string>();
        try
        {
            using var target = DataTarget.CreateSnapshotAndAttach(Environment.ProcessId);
            // The runtime's own reader, next to it (never downloaded).
            var dac = Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "mscordaccore.dll");
            using var runtime = target.ClrVersions[0].CreateRuntime(dac);
            var idle = 0;
            foreach (var thread in runtime.Threads.Where(t => t.IsAlive))
            {
                var calls = thread.EnumerateStackTrace().Select(f => f.Method?.Signature ?? f.ToString() ?? "").Where(c => c.Length > 0 && !c.StartsWith('[')).Take(40).ToList();
                if (calls.Any(c => c.Contains("HangWatch.Threads"))) continue; // this report itself
                var ours = calls.Any(c => c.Contains("NpcAppearanceManager") || c.Contains("CharacterViewer"));
                var isUi = thread.ManagedThreadId == _uiThread;
                if (!ours && !isUi) { idle++; continue; }
                var kind = isUi ? "window thread" : thread.IsFinalizer ? "finalizer" : "thread";
                var keeps = thread.State.HasFlag(ClrThreadState.TS_Background) ? "" : ", keeps NAM open";
                lines.Add($"  {kind} {thread.ManagedThreadId} (Windows id {thread.OSThreadId}{keeps}):");
                lines.AddRange(calls.Select(c => "    " + c));
            }
            lines.Add($"  ...and {idle} threads waiting for work.");
        }
        catch (Exception failure)
        {
            NamLog.Failed(failure, "reading where each part of NAM is");
        }
        return lines;
    }
}
