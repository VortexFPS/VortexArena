using System;
using System.Threading;

namespace VortexArena.Engine.Particles;

/// <summary>
/// Thread-safe generation/cancellation gate for async SDF builds.
/// Synchronizes cancellation and disposal of the active <see cref="CancellationTokenSource"/> so a
/// completed worker can never leave a disposed CTS behind for <see cref="CancelAll"/> and concurrent
/// cancellation/completion can never race into <see cref="ObjectDisposedException"/>.
/// </summary>
public sealed class SdfGenerationGate
{
    public sealed class GenerationHandle : IDisposable
    {
        private readonly SdfGenerationGate _gate;
        internal readonly CancellationTokenSource Cts;
        internal bool Disposed;

        internal GenerationHandle(SdfGenerationGate gate, long generation, CancellationTokenSource cts)
        {
            _gate = gate;
            Generation = generation;
            Cts = cts;
        }

        public long Generation { get; }
        public CancellationToken Token => Cts.Token;

        public void Dispose() => _gate.Complete(this);
    }

    private readonly object _lock = new();
    private long _generation;
    private GenerationHandle? _active;

    /// <summary>Current generation ID (monotonic; incremented by <see cref="Begin"/> and <see cref="CancelAll"/>).</summary>
    public long CurrentGeneration
    {
        get { lock (_lock) return _generation; }
    }

    /// <summary>True when <paramref name="generation"/> is still the active/un-cleared generation.</summary>
    public bool IsCurrent(long generation)
    {
        lock (_lock) return _generation == generation;
    }

    /// <summary>Cancel any active generation and start a new one.</summary>
    public GenerationHandle Begin()
    {
        lock (_lock)
        {
            CancelActiveLocked();
            _generation++;
            var handle = new GenerationHandle(this, _generation, new CancellationTokenSource());
            _active = handle;
            return handle;
        }
    }

    /// <summary>Invalidate the current generation and cancel any still-running worker.</summary>
    public void CancelAll()
    {
        lock (_lock)
        {
            _generation++;
            CancelActiveLocked();
        }
    }

    private void CancelActiveLocked()
    {
        GenerationHandle? prev = _active;
        _active = null;
        if (prev is not null && !prev.Disposed)
            prev.Cts.Cancel();
    }

    private void Complete(GenerationHandle handle)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_active, handle))
                _active = null;
            if (!handle.Disposed)
            {
                handle.Disposed = true;
                handle.Cts.Dispose();
            }
        }
    }
}
