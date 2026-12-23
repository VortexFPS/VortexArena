// Makes skies on one background thread. The newest request wins, a quick version comes first, and the fine
// version follows once nobody has changed anything for a moment.
using System;
using System.Threading;
using Godot;
using VortexArena.Common.Atmosphere;

namespace VortexArena.Game.Atmosphere;

/// <summary>A finished sky that still has to go to the graphics card.</summary>
internal sealed record SkyPicture(AtmoValues Values, SkyCube.Load Scene, SkyCube.Load? Clouds, SkyLight Light)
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

    private sealed record Request(AtmoValues Values, SkyBakeSize Size, bool Settle);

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
            _next = new Request(values.Clone(), size, settle);
            _done?.Drop();
            _done = null;
            if (_thread is null)
            {
                _thread = new Thread(Work) { IsBackground = true, Name = "sky", Priority = ThreadPriority.BelowNormal };
                _thread.Start();
            }
        }
        _wake.Set();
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
        // A tile takes a few milliseconds, so this returns quickly. The device must be gone before the engine closes.
        thread?.Join(3000);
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
                    if (!_wake.WaitOne(baker is null ? Timeout.Infinite : IdleMs) && baker is not null)
                    {
                        baker.Dispose();   // give the memory back while nobody edits a sky
                        baker = null;
                    }
                    continue;
                }
                try
                {
                    if (SkyStore.Cached(job.Values, job.Size) is { } kept)
                    {
                        Publish(job, kept, cancel);
                        continue;
                    }
                    if (SkyStore.Shipped(job.Values, _read) is { } shipped)
                    {
                        // The low setting takes the shipped picture as it is, so a weak computer does no work at all for a preset.
                        bool enough = job.Size == SkyBakeSize.Low || shipped.Scene[0].GetWidth() >= job.Size.Face;
                        Publish(job, shipped, cancel);
                        if (enough)
                            continue;
                    }
                    else if (!refused && (baker ??= SkyBaker.TryCreate()) is not null)
                        Publish(job, baker!.Bake(job.Values, SkyBakeSize.Low, cancel), cancel);
                    if (refused || job.Size == SkyBakeSize.Low)
                        continue;
                    if (job.Settle && cancel.WaitHandle.WaitOne(SettleMs))
                        continue;
                    if ((baker ??= SkyBaker.TryCreate()) is null)
                    {
                        refused = true;
                        continue;
                    }
                    SkyBake fine = baker!.Bake(job.Values, job.Size, cancel);
                    Publish(job, fine, cancel);
                    if (!job.Settle || !cancel.WaitHandle.WaitOne(SettleMs * 4))
                        SkyStore.Keep(job.Values, job.Size, fine);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception e)
                {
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

    private void Publish(Request job, SkyBake bake, CancellationToken cancel)
    {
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
        var picture = new SkyPicture(job.Values, scene, clouds, bake.Light);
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
