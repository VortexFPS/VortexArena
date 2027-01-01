// One thread for the sample decodes that drive the engine's Vorbis decoder outside its audio server.
using System;
using System.Collections.Generic;
using System.Threading;

namespace VortexArena.Engine.Audio;

/// <summary>
/// Runs jobs one at a time on a single thread of its own, urgent jobs before background ones. A job that
/// is already running finishes first: an urgent job waits for at most one background job.
///
/// Decoding a compressed sample goes through engine objects (a Vorbis stream, a playback of it, the
/// playback's resampler) that were not written to be driven from several threads at once. Decodes running
/// side by side on pool threads are the likely cause of two native crashes on 2026-10-31: an access violation
/// inside a decode, and one in mesh code on the main thread, the way corrupted native memory surfaces
/// wherever it is next touched. Every such decode goes through one queue, so at most one runs at any moment.
/// </summary>
public sealed class SerialDecodeQueue
{
    private readonly object _gate = new();
    private readonly Queue<Action> _urgent = new();
    private readonly Queue<Action> _background = new();
    private readonly string _name;
    private readonly Action<Exception>? _failed;
    private Thread? _worker;
    private bool _stopping;

    /// <param name="name">The thread's name.</param>
    /// <param name="failed">Told of an exception a job threw; the thread carries on with the next job.</param>
    public SerialDecodeQueue(string name, Action<Exception>? failed = null)
    {
        _name = name;
        _failed = failed;
    }

    /// <summary>
    /// Queue <paramref name="job"/>. <paramref name="urgent"/>: something is waiting to hear it (a channel
    /// that is to play the sample now); it runs at normal priority, ahead of every background job queued.
    /// Otherwise it runs below normal priority when nothing urgent is waiting.
    /// </summary>
    /// <returns>False if application shutdown has closed the queue.</returns>
    public bool Post(Action job, bool urgent)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (VortexArena.Common.HostThreads.Single)
        {
            if (_stopping) return false;
            try { job(); }
            catch (Exception ex) { _failed?.Invoke(ex); }
            return true;
        }
        lock (_gate)
        {
            if (_stopping) return false;
            if (_worker is null)
            {
                _worker = new Thread(Run) { IsBackground = true, Name = _name, Priority = ThreadPriority.BelowNormal };
                _worker.Start();
            }
            (urgent ? _urgent : _background).Enqueue(job);
            Monitor.Pulse(_gate);
            return true;
        }
    }

    /// <summary>
    /// Called by the application root before Godot tears down its audio objects. Discard queued
    /// samples and wait for the current decode to finish. Returns whether a worker was started.
    /// </summary>
    public bool StopAndJoin()
    {
        Thread? worker;
        lock (_gate)
        {
            worker = _worker;
            if (worker == Thread.CurrentThread)
                throw new InvalidOperationException("The decode worker cannot join itself.");
            _stopping = true;
            _urgent.Clear();
            _background.Clear();
            Monitor.Pulse(_gate);
        }
        worker?.Join();
        return worker is not null;
    }

    private void Run()
    {
        Thread self = Thread.CurrentThread;
        while (true)
        {
            Action job;
            bool urgent;
            lock (_gate)
            {
                while (!_stopping && _urgent.Count == 0 && _background.Count == 0)
                    Monitor.Wait(_gate);
                if (_stopping) return;
                urgent = _urgent.Count != 0;
                job = (urgent ? _urgent : _background).Dequeue();
            }
            ThreadPriority priority = urgent ? ThreadPriority.Normal : ThreadPriority.BelowNormal;
            if (self.Priority != priority) self.Priority = priority;
            try { job(); }
            catch (Exception e) when (e is not OutOfMemoryException) { _failed?.Invoke(e); }
        }
    }
}
