using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Presentation;

namespace VortexArena.Game.Client;

/// <summary>
/// Background asset streaming pipeline (planning/PERFORMANCE_REPORT.md §5 S1). Turns a synchronous cold asset load (a
/// 30–300 ms main-thread stall to read + parse + decode + GPU-upload) into a two-phase async job: the pure-C#
/// OFF-THREAD phase (VFS read + format parse + image decode — none of it touches Godot's RenderingServer) runs
/// on a small dedicated worker lane (see the lane note below), and the MAIN-THREAD phase (turning the parsed
/// data into a <c>Mesh</c>/<c>Material</c>/<c>Texture</c> + attaching the node) is drained from a priority queue
/// in <see cref="_Process"/> under a small millisecond budget — so even a burst of requests never spikes a frame.
///
/// <para>Requests carry a <see cref="Priority"/> (a viewmodel swap the player is waiting on = High, a distant
/// player's model = Low); the main-thread drain always builds the highest-priority ready job first. The off-
/// thread phase produces a value of type <c>T</c>; <c>onMain</c> consumes it on the main thread. A null
/// off-thread result (a missing or failed asset) is STILL DELIVERED — <c>onMain</c> fires exactly once per
/// request, so a caller chaining work through the callback cannot be stranded by a failure.</para>
///
/// <para>This is the general mechanism; the felt cold-load cases are already covered eagerly (A3 precaches all
/// weapons/combat-sounds/default models, S3 idle-warms the rest), so today it is wired for the idle player-model
/// warm — moving the IQM parse off the main thread. Live cold-load callers (a renderer swapping a placeholder
/// for the real model 1–3 frames later) can adopt it incrementally.</para>
/// </summary>
public partial class BackgroundAssetStreamer : Node
{
    public enum Priority { High = 0, Low = 1 }

    /// <summary>Main-thread build budget per frame (ms). One ready job always runs even if it overshoots, so a
    /// single heavy build can't deadlock the queue; the loop then stops until next frame — and the overshoot is
    /// then PAID BACK by sitting out the following frames (see <see cref="_debtMs"/>), so the budget bounds the
    /// AVERAGE cost per frame even though a single job is indivisible.</summary>
    [Export] public double BudgetMs { get; set; } = 2.0;

    /// <summary>
    /// Unpaid overshoot from previous frames, in ms. "Run at least one job per frame" is what keeps an
    /// indivisible build from deadlocking the queue, but on its own it also makes the budget a fiction: when
    /// every ready job costs far more than <see cref="BudgetMs"/>, the drain runs one anyway, EVERY frame, and
    /// a queue of heavy builds becomes a solid wall of long frames rather than a spread of short ones. (That is
    /// exactly how the menu asset warm froze the main menu at ~1 fps for its first seconds: a 2 ms budget
    /// against ~900 ms skeletal builds.) So an overshoot is now recorded here and worked off by skipping whole
    /// frames — the queue still drains, one job at a time, at an amortised cost of <see cref="BudgetMs"/> per
    /// frame. Capped at <see cref="MaxDebtFrames"/>×budget so one pathological job can't stall the queue for
    /// minutes.
    /// </summary>
    private double _debtMs;

    /// <summary>Ceiling on accumulated debt, expressed in whole skipped frames — an outlier build pays back for
    /// at most this many frames before the drain resumes. The cap is the latency side of the trade: pacing
    /// delays a queued asset by at most this many frames (a live High-priority player model included), which is
    /// the price of not spiking the frames in between. Deliberately modest for that reason.</summary>
    private const int MaxDebtFrames = 60;

    private readonly object _lock = new();
    private readonly List<(Priority Prio, long Seq, Action Build, string? Label)> _ready = new(); // off-thread done, awaiting main build
    private long _seq;
    private volatile bool _exited;

    // [T65] Requests not yet built, over every streamer in the process (the menu warm has its own instance), and
    // this streamer's share of them: a streamer leaving the tree takes its share back out, whichever phase its requests were in.
    private static int s_pending;
    private int _pending;

    /// <summary>[T65] True while any streamer in the process has a request whose main-thread build has not run yet.
    /// A video capture waits for this to clear before its seek (CaptureDrivePlan's assetsSettled): an asset that
    /// lands mid-clip lands on a frame that depends on the disk and the CPU.</summary>
    public static bool AnyPending => Volatile.Read(ref s_pending) > 0;

    /// <summary>
    /// Queue an asset for streaming: run <paramref name="offThread"/> on the worker lane, then hand its result to
    /// <paramref name="onMain"/> on the main thread within the per-frame budget. <paramref name="offThread"/> must
    /// be pure C# (no Godot RenderingServer/scene-tree calls); a null result is still delivered (see remarks).
    /// <paramref name="label"/> (optional) names the asset in the profiler's forensic event stream, so a hitch
    /// frame can be read as "this is the frame the model build landed on".
    /// </summary>
    /// <remarks>
    /// <paramref name="onMain"/> receives <c>T?</c> and is invoked once per request while the owner is live, including when
    /// the worker returned null or threw. It used to be skipped in those cases, which reads as a harmless
    /// drop and is not: MenuAssetWarmer chains its entire queue through these callbacks with one unit in
    /// flight, so one throwing worker stranded every remaining model, texture and sound — silently, with no
    /// completion log. The old contract was also already being fought rather than used: three separate
    /// wrapper types (SkeletalParseBox, ThumbBox, MaterialList) existed only to smuggle a null past it.
    /// </remarks>
    public void Request<T>(Func<T?> offThread, Action<T?> onMain, Priority priority = Priority.Low,
        string? label = null) where T : class
    {
        // [T65] Counted until its main-thread build runs. Not once this streamer has left the tree: nothing it is
        // asked for then is ever built, and its count was already taken back out (_ExitTree).
        bool counted;
        lock (_lock)
        {
            counted = !_exited;
            if (counted)
            {
                Interlocked.Increment(ref _pending);
                Interlocked.Increment(ref s_pending);
            }
        }
        long seq = Interlocked.Increment(ref _seq);
        Action<T?> main = onMain;
        onMain = r =>
        {
            if (counted && !_exited)
            {
                Interlocked.Decrement(ref _pending);
                Interlocked.Decrement(ref s_pending);
            }
            main(r);
        };
        // [T65] Under a video capture the off-thread phase runs HERE, on the caller's thread, so the build is ready
        // for this streamer's next _Process whatever the machine's speed: the frame an asset lands on is then a
        // function of the frame it was asked for. (Slower to render, which a capture does not mind.)
        Action<Action> post = PresentationDeterminism.Active
            ? static work => work()
            : work => PostWork(priority, seq, work);
        post(() =>
        {
            T? result = null;
            try { result = offThread(); }
            catch (Exception ex) { GD.PrintErr($"[Streamer] off-thread phase failed: {ex.Message}"); }

            // The main phase is enqueued EVEN WHEN the worker produced nothing, so `onMain` is invoked
            // exactly once per Request no matter what. It used to be skipped on a null result, which reads as
            // a harmless drop and is not: MenuAssetWarmer chains its whole queue through these callbacks with
            // one unit in flight, so a single throwing worker stranded every remaining model, texture and
            // sound with no completion log and no error naming the warm. A caller that cannot use a null
            // result should check for it; silently never calling back is not a contract anyone can build on.
            lock (_lock)
                if (!_exited && !IsShuttingDown)
                    _ready.Add((priority, seq, () => onMain(result), label));
        });
    }

    // This instance belongs to one menu or match. Other streamers can still use the lane.
    public override void _ExitTree()
    {
        // [T65] Its unbuilt requests never run now; stop counting them as pending (AnyPending would otherwise stay
        // true for the rest of the process). Counted per streamer, not from _ready: a request whose worker phase is
        // still queued on the shared lane is in neither list here, and would otherwise be counted forever (every
        // later capture would then wait out the whole asset allowance).
        lock (_lock)
        {
            _exited = true;
            Interlocked.Add(ref s_pending, -Interlocked.Exchange(ref _pending, 0));
            _ready.Clear();
        }
    }

    public override void _Process(double delta) => TickFrame(delta);

    /// <summary>One thread: the jobs the lane's workers would have taken run here, for a few milliseconds a frame.</summary>
    private static void RunQueuedWork()
    {
        long began = Stopwatch.GetTimestamp(); // capture-audit: one-thread pacing; a capture runs its jobs in Request
        do
        {
            Action work;
            lock (WorkGate)
            {
                if (WorkQueue.Count == 0) return;
                int best = 0;
                for (int i = 1; i < WorkQueue.Count; i++)
                    if (WorkQueue[i].Prio < WorkQueue[best].Prio
                        || (WorkQueue[i].Prio == WorkQueue[best].Prio && WorkQueue[i].Seq < WorkQueue[best].Seq))
                        best = i;
                work = WorkQueue[best].Work;
                if (WorkQueue[best].Prio == Priority.High) _highQueued--;
                WorkQueue.RemoveAt(best);
            }
            try { work(); }
            catch (Exception ex) { GD.PrintErr($"[Streamer] job failed: {ex.Message}"); }
        }
        while (Stopwatch.GetElapsedTime(began).TotalMilliseconds < 4.0); // capture-audit: one-thread pacing
    }

    public void TickFrame(double delta)
    {
        if (VortexArena.Common.HostThreads.Single) RunQueuedWork();
        // Fast path: nothing ready → idle.
        bool highWaiting;
        lock (_lock)
        {
            if (_ready.Count == 0)
                return;
            // Whether anything URGENT is waiting has to be known before the debt gate, not after.
            highWaiting = false;
            for (int i = 0; i < _ready.Count; i++)
                if (_ready[i].Prio == Priority.High) { highWaiting = true; break; }
        }

        // Work off any overshoot from earlier frames before building anything new, so a heavy job costs one
        // long frame and then a run of clean ones instead of a wall of long ones. Done before the drain so
        // idle frames repay the debt too — the overshoot is wall-clock time that has already elapsed.
        //
        // HIGH PRIORITY BYPASSES THE DEBT. This gate used to return before the queue was even inspected, so
        // it was priority-blind: a Low idle-warm or menu-warm build that overshot could bank up to
        // MaxDebtFrames×budget and then block a High job — a joining player's model — for up to 60
        // consecutive frames, on frames that were otherwise idle. The whole point of the priority field is
        // that a player waiting on a viewmodel outranks prefetch, and a pacing mechanism that inverts it
        // costs more than it saves. Debt is still owed and still repaid; a High job just does not wait for it.
        // [T65] A capture builds everything ready, every frame: a wall-clock budget would decide which frame each
        // asset lands on (PresentationDeterminism).
        bool deterministic = PresentationDeterminism.Active;
        if (_debtMs > 0.0 && !highWaiting && !deterministic)
        {
            _debtMs -= BudgetMs;
            return;
        }

        using var _scope = FrameProfiler.Scope("stream.build");   // attribute the drain instead of proc:other
        var sw = Stopwatch.StartNew(); // capture-audit: the live frame budget; ignored under capture (PresentationDeterminism)
        while (true)
        {
            Action? build = null;
            string? label = null;
            lock (_lock)
            {
                if (_ready.Count > 0)
                {
                    // Highest priority (lowest enum), then FIFO by sequence. The ready list is short, so a linear
                    // scan is cheaper than maintaining a heap.
                    int best = 0;
                    for (int i = 1; i < _ready.Count; i++)
                    {
                        var a = _ready[i];
                        var b = _ready[best];
                        if (a.Prio < b.Prio || (a.Prio == b.Prio && a.Seq < b.Seq))
                            best = i;
                    }
                    build = _ready[best].Build;
                    label = _ready[best].Label;
                    _ready.RemoveAt(best);
                }
            }
            if (build is null)
                break;
            double t0 = sw.Elapsed.TotalMilliseconds;
            try { build(); }
            catch (Exception ex) { GD.PrintErr($"[Streamer] main-thread build failed: {ex.Message}"); }
            if (Prof.Enabled)
                Prof.Event(FormattableString.Invariant($"stream: {label ?? "(unlabelled)"} built ({sw.Elapsed.TotalMilliseconds - t0:F3}ms)"));
            if (!deterministic && sw.Elapsed.TotalMilliseconds >= BudgetMs)
            {
                // Budget spent. Bank whatever we ran over by so the next frames sit it out; without this the
                // "always run one" rule silently converts the budget into "one heavy build EVERY frame".
                _debtMs = Math.Min(sw.Elapsed.TotalMilliseconds - BudgetMs, MaxDebtFrames * BudgetMs);
                break; // finish the rest next frame
            }
        }
    }

    // -------------------------------------------------------------------------------------------------
    //  Bounded off-thread worker lane (perf 2026-07-03). Request used to fan every job out via raw
    //  Task.Run, so a model/texture wave (one job per texture × a roster of models at load/bot-join)
    //  landed on a dozen+ DISTINCT thread-pool threads on a many-core box. Every [ThreadStatic] read/
    //  decode scratch (AssetSystem/AssetLoader file buffers, and RgbaDecodeBuffer before it went shared)
    //  grew one copy PER THREAD and never converged — the 100-230 MB single-frame alloc storms at
    //  load/join — and the herd competed with the main thread for cores. A small FIXED set of dedicated
    //  workers pins thread identity (per-thread scratch converges and stays warm), caps concurrent
    //  buffer demand, and honours Priority for the OFF-thread phase too (a live player-model job
    //  overtakes queued idle-warm work; Task.Run ran them all at once). The lane is process-wide and
    //  outlives the per-session streamer NODES — like the thread pool it replaces; idle workers park in
    //  Monitor.Wait until the application root stops the lane and joins all workers.
    // -------------------------------------------------------------------------------------------------

    /// <summary>Worker-lane width: enough for a load-time texture wave to overlap the main thread's build
    /// work without herding a many-core pool (see the lane note above). The default is deliberately narrow —
    /// see <see cref="SetWorkerCount"/> for what widening it actually costs.</summary>
    public static int WorkerCount { get; private set; } = DefaultWorkerCount;

    /// <summary>The auto width — a quarter of the machine, floored at 2 and capped at 4.</summary>
    public static int DefaultWorkerCount => Math.Clamp(System.Environment.ProcessorCount / 4, 2, 4);

    /// <summary>
    /// Set the lane width (<c>r_streamer_workers</c>; 0 or less restores <see cref="DefaultWorkerCount"/>).
    /// Grows immediately; shrinks by retiring workers as they go IDLE, so a lowered width never interrupts a
    /// job in flight and the lane can be narrow again after a load without a restart.
    ///
    /// <para><b>What widening costs</b>, since the narrow default is a measured choice and not timidity. Three
    /// things scale with the width, and only the first is obvious:</para>
    /// <list type="number">
    ///   <item><b>GC pauses scale with the number of ALLOCATING threads.</b> A collection suspends every one of
    ///   them, so N parallel decoders make an N-scaled stop-the-world — 17.4 ms for a gen0+gen1 with four
    ///   workers busy. That is the mechanism behind the menu warm's four-config capture (window 2 fanned out:
    ///   3 GC-PAUSE hitches, p95 8.6 ms, 63 MB/s allocated; window 1 chained: no hitches, p95 6.9 ms, 26 MB/s).</item>
    ///   <item><b>Per-thread scratch is per-thread.</b> The <c>[ThreadStatic]</c> file/decode buffers in
    ///   AssetSystem are grow-only and sized to the biggest texture a thread has seen (4-16 MB each), so the
    ///   lane's resident cost is roughly width x that. Sixteen workers is a couple of hundred MB of scratch
    ///   that never shrinks.</item>
    ///   <item><b>Cores taken from the frame thread.</b> Mitigated but not removed by the BelowNormal band:
    ///   the OS preempts workers first, which is the right answer while a frame is being drawn and irrelevant
    ///   under a loading screen, where the load IS the foreground work.</item>
    /// </list>
    /// <para>What it does NOT cost: extra concurrent GPU uploads. Those are serialised by AssetSystem's upload
    /// gate regardless of how many workers reach it, so the driver-ingest saturation that gate exists to
    /// prevent is not on the table here.</para>
    /// </summary>
    public static void SetWorkerCount(int count)
    {
        int want = count <= 0 ? DefaultWorkerCount : Math.Clamp(count, 1, 64);
        lock (WorkGate)
        {
            if (IsShuttingDown || want == WorkerCount)
                return;
            WorkerCount = want;
            if (Workers.Count == 0)
                return;                        // lane not started; PostWork will create it at the new width
            while (Workers.Count < want)
                StartWorker();
            // Shrinking retires workers as they go idle rather than interrupting them mid-job, so the pulse is
            // the whole mechanism: a parked worker wakes, sees the lane is over-wide, and leaves.
            if (Workers.Count > want)
                Monitor.PulseAll(WorkGate);
        }
    }

    /// <summary>Start one lane worker. Caller must hold <see cref="WorkGate"/>.</summary>
    private static void StartWorker()
    {
        var t = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = $"AssetStreamer-{_workerSeq++}",
            // BelowNormal: this lane is PREFETCH. Nothing on it is worth a frame — a late asset shows a
            // placeholder a moment longer, a late frame is a visible stutter. The client process runs
            // AboveNormal (sys_priority_boost), so leaving the workers at Normal put them two bands under the
            // game only by luck of the process boost; saying it explicitly means the OS preempts THEM rather
            // than the render loop whenever cores are contended. RetuneLanePriority may raise it from here.
            Priority = _lanePriority,
        };
        Workers.Add(t);
        t.Start();
    }

    private static readonly object WorkGate = new();
    private static readonly List<(Priority Prio, long Seq, Action Work)> WorkQueue = new();
    /// <summary>The live lane, guarded by <see cref="WorkGate"/>. A worker removes ITSELF from this list when
    /// it retires, so the list is the set of threads that exist rather than the width that was last asked for
    /// (those differ while a shrink drains).</summary>
    private static readonly List<Thread> Workers = new();
    private static int _workerSeq;   // names only — never reused as an identity

    /// <summary>
    /// Raise the shared lane to Normal for as long as any High-priority work is queued, and drop it back
    /// afterwards.
    ///
    /// <para>The lane is process-wide and created by whichever caller posts FIRST, so pinning it to
    /// BelowNormal once meant a plain menu boot (where MenuAssetWarmer posts first) permanently demoted the
    /// threads that later run NetGame's High-priority player-model parse and texture predecode. The
    /// BelowNormal rationale is right for prefetch and wrong for a player waiting on a model, and the class
    /// doc says outright that live cold-load callers share this lane — so the band follows the work rather
    /// than the accident of who started it.</para>
    /// </summary>
    private static void RetuneLanePriority()
    {
        ThreadPriority want = _highQueued > 0 ? ThreadPriority.Normal : ThreadPriority.BelowNormal;
        if (want == _lanePriority) return;
        _lanePriority = want;
        foreach (Thread t in Workers)
        {
            try { t.Priority = want; }
            catch (ThreadStateException) { /* thread has exited; it removes itself on the next drain */ }
        }
    }

    private static int _highQueued;
    private static ThreadPriority _lanePriority = ThreadPriority.BelowNormal;

    private static volatile bool _shuttingDown;
    internal static bool IsShuttingDown => _shuttingDown;
    private static int _activeJobs;

    // Used by the headless lifecycle probe to quit during real work instead of sleeping
    // for an assumed load time. Counts the shared lane, including menu preloading.
    public int ActiveJobCount() => Volatile.Read(ref _activeJobs);

    /// <summary>Only the application root stops the shared lane. Join outside WorkGate so a
    /// finishing job can release the gate and exit before Godot finalizes its resources.</summary>
    public static void BeginShutdown()
    {
        Thread[] workers;
        int active;
        lock (WorkGate)
        {
            _shuttingDown = true;
            WorkQueue.Clear();
            _highQueued = 0;
            active = _activeJobs;
            workers = Workers.ToArray();
            Monitor.PulseAll(WorkGate);
        }
        foreach (Thread worker in workers)
        {
            // With thread_model=1 (--render-thread safe, --no-render-thread) this thread is the one that runs
            // queued RenderingServer calls. A worker that needs an answer from one waits for us, so a plain
            // Join would hang the exit. Keep the queue moving while the job finishes.
            while (!worker.Join(1))
                RenderingServer.ForceSync();
        }
        if (workers.Length != 0)
            GD.Print($"[Streamer] joined {workers.Length} workers ({active} active at shutdown)");
    }

    private static void PostWork(Priority priority, long seq, Action work)
    {
        lock (WorkGate)
        {
            if (_shuttingDown)
                return;
            while (!VortexArena.Common.HostThreads.Single && Workers.Count < WorkerCount)
                StartWorker();
            WorkQueue.Add((priority, seq, work));
            if (priority == Priority.High) { _highQueued++; RetuneLanePriority(); }
            Monitor.Pulse(WorkGate);
        }
    }

    private static void WorkerLoop()
    {
        while (true)
        {
            Action work;
            lock (WorkGate)
            {
                while (WorkQueue.Count == 0)
                {
                    // Retire only while IDLE and only while over-wide: a shrink never interrupts a job, it just
                    // stops a parked worker from waiting again. Removing itself here is what keeps Workers the
                    // set of threads that EXIST rather than the width last requested.
                    if (_shuttingDown || Workers.Count > WorkerCount)
                    {
                        Workers.Remove(Thread.CurrentThread);
                        return;
                    }
                    Monitor.Wait(WorkGate);
                }
                // Highest priority (lowest enum), then FIFO by sequence — the same order as the main-thread
                // drain. The queue peaks at a few hundred texture jobs during a warm wave; linear scan.
                int best = 0;
                for (int i = 1; i < WorkQueue.Count; i++)
                {
                    var a = WorkQueue[i];
                    var b = WorkQueue[best];
                    if (a.Prio < b.Prio || (a.Prio == b.Prio && a.Seq < b.Seq))
                        best = i;
                }
                work = WorkQueue[best].Work;
                if (WorkQueue[best].Prio == Priority.High) { _highQueued--; RetuneLanePriority(); }
                WorkQueue.RemoveAt(best);
                Interlocked.Increment(ref _activeJobs);
            }
            // The posted body handles its own exceptions (Request wraps offThread); this guard only keeps a
            // worker alive if the bookkeeping itself ever throws.
            try { work(); }
            catch (Exception ex) { GD.PrintErr($"[Streamer] worker job failed: {ex.Message}"); }
            finally { Interlocked.Decrement(ref _activeJobs); }
        }
    }
}
