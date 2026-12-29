using System;
using System.Collections.Generic;
using System.Diagnostics;
using Godot;

namespace VortexArena.Game.Client;

/// <summary>
/// Idle-time asset warm queue (planning/PERFORMANCE_REPORT.md §5 S3). After the loading screen drops, the eager precache
/// (A3) has warmed the combat essentials — weapons, weapon sounds, the local + default player models — but the
/// long tail (announcer lines, item-pickup cues, the other stock player models, gib variants) is still cold and
/// would hitch on first use. This drains a low-priority work queue on a small per-frame millisecond budget so
/// that within the first minute of play the entire asset set is hot, regardless of what the precache lists
/// covered — without ever spiking a frame (the Stopwatch caps each frame's warm work, and it self-disables once
/// the queue is empty).
/// </summary>
public partial class IdleWarmer : Node
{
    /// <summary>Per-frame warm budget in milliseconds. One item runs even if it overshoots (so a single slow
    /// asset can't deadlock the queue), but the loop stops once the budget is spent — keeping the warm work
    /// well under a frame so it's invisible.</summary>
    [Export] public double BudgetMs { get; set; } = 1.5;

    /// <summary>[T65] Items run per frame under a video capture, in place of <see cref="BudgetMs"/>.</summary>
    public const int CaptureItemsPerFrame = 4;

    private readonly Queue<Action> _work = new();

    // [T65] Items queued over every warmer in the process.
    private static int s_queued;

    /// <summary>[T65] True while any idle warmer still has work queued. A video capture waits for this before its
    /// seek, so nothing warms (and hitches, or lands an asset) in the middle of a clip.</summary>
    public static bool AnyPending => System.Threading.Volatile.Read(ref s_queued) > 0;

    /// <summary>Append a unit of warm work (typically a cached loader call). Cheap to over-queue: the loaders
    /// cache, so re-warming an already-hot asset is a no-op.</summary>
    public void Enqueue(Action work)
    {
        if (work is not null)
        {
            _work.Enqueue(work);
            System.Threading.Interlocked.Increment(ref s_queued);
        }
    }

    public int Pending => _work.Count;

    public override void _Notification(int what)
    {
        // [T65] A freed warmer's queue never runs; stop counting it (see AnyPending).
        if (what != NotificationPredelete)
            return;
        System.Threading.Interlocked.Add(ref s_queued, -_work.Count);
        _work.Clear();
    }

    public override void _Process(double delta)
    {
        if (_work.Count == 0)
        {
            SetProcess(false); // nothing left — go quiet (re-enabled by Enqueue via SetProcess below)
            return;
        }

        var sw = Stopwatch.StartNew(); // capture-audit: the live frame budget; under capture a fixed item count runs instead (CaptureItemsPerFrame)
        // [T65] Under a video capture the pace is a COUNT per frame, not a wall-clock budget: how many items a
        // millisecond budget fits depends on the machine, and an item enqueued during a clip (nothing stops that)
        // would land on a frame chosen by the CPU. A fixed count makes the frame each item runs on a function of the
        // frame it was queued on. (Not "everything at once": a long queue drained in one frame could outlast the
        // capture's stall watchdog.)
        bool deterministic = VortexArena.Common.Presentation.PresentationDeterminism.Active;
        int ran = 0;
        // Always run at least one item per frame so a tiny budget still drains; stop once the budget is spent.
        do
        {
            Action work = _work.Dequeue();
            System.Threading.Interlocked.Decrement(ref s_queued);
            ran++;
            try { work(); }
            catch (Exception ex) { GD.PrintErr($"[IdleWarmer] warm item failed: {ex.Message}"); }
        }
        while (_work.Count > 0 && (deterministic ? ran < CaptureItemsPerFrame : sw.Elapsed.TotalMilliseconds < BudgetMs));

        if (_work.Count == 0)
            GD.Print("[IdleWarmer] asset warm queue drained — full asset set is hot.");
    }
}
