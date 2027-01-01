// Makes skies on one background thread. The newest request wins, a quick version comes first, and the fine
// version follows once nobody has changed anything for a moment.
using System;
using System.Threading;
using Godot;
using VortexArena.Common.Atmosphere;

namespace VortexArena.Game.Atmosphere;

/// <summary>A finished sky that still has to go to the graphics card.</summary>
internal sealed record SkyPicture(AtmoValues Values, SkyCube.Load Scene, SkyCube.Load? Clouds, SkyLight Light, bool Final)
{
    /// <summary>Call once per frame. True when all of it has arrived.</summary>
    public bool Step() => Scene.Step() is not null && (Clouds is null || Clouds.Step() is not null);

    public void Drop()
    {
        Scene.Drop();
        Clouds?.Drop();
    }
}

internal sealed class SkyWorker : IDisposable
{
    private const int SettleMs = 700, IdleMs = 20000;

    private sealed record Request(AtmoValues Values, SkyBakeSize Size, bool Settle)
    {
        public readonly long Started = System.Environment.TickCount64; // capture-audit: background sky-bake worker debounce timer only
        public volatile string? Stage = "Loading sky";
        public string? Warning;

        public void Fail(string message)
        {
            Stage = null;
            Interlocked.Exchange(ref Warning, message);
        }

        public SkyBake Bake(SkyBaker baker, CancellationToken cancel, bool preview)
        {
            string prefix = preview && Size != SkyBakeSize.Low ? "Preview · " : "";
            void Report(string pass, int done, int total)
            {
                string name = pass switch
                {
                    "HEIGHT" => "Shaping terrain",
                    "OCCLUDE" => "Shading terrain",
                    "FOREST" => "Growing forest",
                    "SCENE" => "Rendering landscape",
                    "CLOUD" => "Rendering clouds",
                    _ => "Calculating light"
                };
                Stage = prefix + (total == 0 ? "Preparing shaders" : total > 1 ? $"{name}  {100 * done / total}%" : name);
            }
            baker.Progress = Report;
            try { return baker.Bake(Values, preview ? SkyBakeSize.Low : Size, cancel); }
            finally { baker.Progress = null; }
        }
    }

    public void Uploaded()
    {
        if (_current is { } job && job.Stage == "Uploading sky")
            job.Stage = null;
    }

    private Request? _current;
    public string? TakeWarning() => _current is { } job ? Interlocked.Exchange(ref job.Warning, null) : null;
    public (string? Stage, long Started) Progress => (_current?.Stage, _current?.Started ?? 0);

    public void Clear()
    {
        lock (_gate)
        {
            _cancel.Cancel();
            _next = _current = null;
            _done?.Drop();
            _done = null;
        }
    }

    private readonly object _gate = new();
    private readonly Func<string, byte[]?> _read;
    private readonly AutoResetEvent _wake = new(false);
    private Thread? _thread;
    private Request? _next;
    private SkyPicture? _done;
    private CancellationTokenSource _cancel = new();
    private bool _stop;

    /// <param name="read">Reads a game file. Called on the background thread.</param>
    public SkyWorker(Func<string, byte[]?> read) => _read = read;

    /// <param name="settle">Wait for the values to stop changing before the slow version (while editing).</param>
    public void Ask(AtmoValues values, SkyBakeSize size, bool settle)
    {
        lock (_gate)
        {
            _cancel.Cancel();
            _cancel = new CancellationTokenSource();
            _next = _current = new Request(values.Clone(), size, settle);
            _done?.Drop();
            _done = null;
            if (_thread is null && !VortexArena.Common.HostThreads.Single)
            {
                _thread = new Thread(Work) { IsBackground = true, Name = "sky", Priority = ThreadPriority.BelowNormal };
                _thread.Start();
            }
        }
        if (VortexArena.Common.HostThreads.Single) Work();
        else _wake.Set();
    }

    /// <summary>The newest finished picture, once.</summary>
    public SkyPicture? Take()
    {
        if (Volatile.Read(ref _done) is null)
            return null;
        lock (_gate)
        {
            SkyPicture? done = _done;
            _done = null;
            return done;
        }
    }

    public void Dispose()
    {
        Thread? thread;
        lock (_gate)
        {
            _stop = true;
            _cancel.Cancel();
            thread = _thread;
        }
        _wake.Set();
        // Tile work is cancellable, driver compilation isn't. The device must be gone before the engine closes.
        thread?.Join();
        _wake.Dispose();
        _cancel.Dispose();
        _done?.Drop();
        _done = null;
    }

    private void Work()
    {
        SkyBaker? baker = null;
        bool refused = false;
        try
        {
            while (true)
            {
                Request? job;
                CancellationToken cancel;
                lock (_gate)
                {
                    if (_stop)
                        return;
                    job = _next;
                    _next = null;
                    cancel = _cancel.Token;
                }
                if (job is null)
                {
                    if (VortexArena.Common.HostThreads.Single) return;
                    if (!_wake.WaitOne(baker is null ? Timeout.Infinite : IdleMs) && baker is not null)
                    {
                        baker.Dispose();   // give the memory back while nobody edits a sky
                        baker = null;
                    }
                    continue;
                }
                try
                {
                    if (SkyStore.Cached(job.Values, job.Size, cancel) is { } kept)
                    {
                        Publish(job, kept, cancel);
                        continue;
                    }
                    if (SkyStore.Shipped(job.Values, _read) is { } shipped)
                    {
                        // The low setting takes the shipped picture as it is, so a weak computer does no work at all for a preset.
                        bool enough = job.Size == SkyBakeSize.Low || shipped.Scene[0].GetWidth() >= job.Size.Face;
                        Publish(job, shipped, cancel, enough);
                        if (enough)
                            continue;
                    }
                    else
                    {
                        job.Stage = "Preparing preview";
                        if (refused || (baker ??= SkyBaker.TryCreate()) is null)
                        {
                            job.Fail("Sky generation is unavailable on this renderer.");
                            continue;
                        }
                        Publish(job, job.Bake(baker!, cancel, preview: true), cancel, job.Size == SkyBakeSize.Low);
                        if (job.Size == SkyBakeSize.Low)
                            continue;
                    }
                    job.Stage = "Preparing detailed sky";
                    if (!VortexArena.Common.HostThreads.Single && job.Settle && cancel.WaitHandle.WaitOne(SettleMs))
                        continue;
                    if (refused || (baker ??= SkyBaker.TryCreate()) is null)
                    {
                        job.Fail("Showing the sky preview. Full detail is unavailable on this renderer.");
                        refused = true;
                        continue;
                    }
                    SkyBake fine = job.Bake(baker!, cancel, preview: false);
                    if (!job.Settle)
                        baker!.ReleaseScope(); // free 150-272 MB terrain intermediates immediately after one-shot bake
                    Publish(job, fine, cancel);
                    if (!VortexArena.Common.HostThreads.Single && (!job.Settle || !cancel.WaitHandle.WaitOne(SettleMs * 4)))
                        SkyStore.Keep(job.Values, job.Size, fine, cancel);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception e)
                {
                    job.Fail("Sky generation failed. See the console for details.");
                    GD.PushWarning($"[Sky] Could not make the sky: {e.Message}");
                    baker?.Dispose();
                    baker = null;
                    refused = true;
                }
            }
        }
        finally
        {
            baker?.Dispose();
        }
    }

    private void Publish(Request job, SkyBake bake, CancellationToken cancel, bool final = true)
    {
        job.Stage = final ? "Uploading sky" : "Uploading preview";
        // The slow part of the hand-over happens here rather than on the main thread.
        var scene = new SkyCube.Load(bake.Scene, cancel);
        SkyCube.Load? clouds = null;
        try
        {
            clouds = bake.Clouds is null ? null : new SkyCube.Load(bake.Clouds, cancel);
        }
        catch
        {
            scene.Drop();
            throw;
        }
        var picture = new SkyPicture(job.Values, scene, clouds, bake.Light, final);
        lock (_gate)
            if (!cancel.IsCancellationRequested)
            {
                _done?.Drop();
                _done = picture;
                return;
            }
        picture.Drop();
    }
}
