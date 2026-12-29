using System;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace VortexArena.Net.AntiCheat;

/// <summary>
/// Lock-free, zero-allocation server-side writer for <c>.vxac</c> / <c>.vxac.gz</c> anti-cheat telemetry
/// sidecars. The simulation thread pushes fixed-size records into a bounded single-producer ring buffer
/// without allocating or blocking; a background I/O worker compresses and flushes them to disk. If disk
/// stalls, excess records drop cleanly and increment <see cref="DroppedRecords"/> so the 64/72 Hz simulation
/// tick never hitches.
/// </summary>
public sealed class VxacTelemetryWriter : IDisposable
{
    [StructLayout(LayoutKind.Explicit)]
    private struct RingSlot
    {
        [FieldOffset(0)] public VxacRecordKind Kind;
        [FieldOffset(4)] public VxacInputSubstep Input;
        [FieldOffset(4)] public VxacShotEngagement Shot;
        [FieldOffset(4)] public VxacVisibilityPair Vis;
        [FieldOffset(4)] public VxacMatchEvent Event;
    }

    public const int DefaultRingCapacity = 16384; // power of two (~1.4 MiB preallocated once per match)

    private readonly RingSlot[] _ring;
    private readonly int _mask;
    private long _writePos;
    private long _readPos;
    private long _writtenRecords;
    private long _droppedRecords;

    private readonly Stream _rawStream;
    private readonly Stream _outputStream;
    private readonly bool _leaveOpen;
    private readonly ManualResetEventSlim _dataAvailable = new(false);
    private readonly Task _writerTask;
    private volatile bool _stopping;
    private volatile bool _disposed;
    private volatile Exception? _fault;

    public string Path { get; }
    public VxacHeader Header { get; }
    public bool Active => !_stopping && !_disposed && _fault is null;
    public long WrittenRecords => Volatile.Read(ref _writtenRecords);
    public long DroppedRecords => Volatile.Read(ref _droppedRecords);
    public Exception? Fault => _fault;
    public event Action<Exception>? Faulted;

    public static VxacTelemetryWriter CreateFile(string path, in VxacHeader header, bool compressGzip = true,
        int ringCapacity = DefaultRingCapacity)
    {
        string? dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, bufferSize: 65536);
        try
        {
            return new VxacTelemetryWriter(fs, path, in header, compressGzip, leaveOpen: false, ringCapacity);
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    public VxacTelemetryWriter(Stream stream, string path, in VxacHeader header, bool compressGzip = true,
        bool leaveOpen = false, int ringCapacity = DefaultRingCapacity)
    {
        if (ringCapacity < 64 || (ringCapacity & (ringCapacity - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(ringCapacity), "Ring capacity must be a power of two >= 64.");

        _rawStream = stream ?? throw new ArgumentNullException(nameof(stream));
        Path = path;
        Header = header;
        _leaveOpen = leaveOpen;
        _ring = new RingSlot[ringCapacity];
        _mask = ringCapacity - 1;

        _outputStream = compressGzip
            ? new GZipStream(_rawStream, CompressionLevel.Fastest, leaveOpen: true)
            : _rawStream;

        VxacFormat.WriteHeader(_outputStream, in header);
        _writerTask = Task.Factory.StartNew(DrainLoop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public bool TryRecordInputSubstep(in VxacInputSubstep record)
    {
        if (!Active) return false;
        long w = Volatile.Read(ref _writePos);
        long r = Volatile.Read(ref _readPos);
        if (w - r >= _ring.Length)
        {
            Interlocked.Increment(ref _droppedRecords);
            return false;
        }
        ref RingSlot slot = ref _ring[(int)(w & _mask)];
        slot.Kind = VxacRecordKind.InputSubstep;
        slot.Input = record;
        Volatile.Write(ref _writePos, w + 1);
        _dataAvailable.Set();
        return true;
    }

    public bool TryRecordShotEngagement(in VxacShotEngagement record)
    {
        if (!Active) return false;
        long w = Volatile.Read(ref _writePos);
        long r = Volatile.Read(ref _readPos);
        if (w - r >= _ring.Length)
        {
            Interlocked.Increment(ref _droppedRecords);
            return false;
        }
        ref RingSlot slot = ref _ring[(int)(w & _mask)];
        slot.Kind = VxacRecordKind.ShotEngagement;
        slot.Shot = record;
        Volatile.Write(ref _writePos, w + 1);
        _dataAvailable.Set();
        return true;
    }

    public bool TryRecordVisibilityPair(in VxacVisibilityPair record)
    {
        if (!Active) return false;
        long w = Volatile.Read(ref _writePos);
        long r = Volatile.Read(ref _readPos);
        if (w - r >= _ring.Length)
        {
            Interlocked.Increment(ref _droppedRecords);
            return false;
        }
        ref RingSlot slot = ref _ring[(int)(w & _mask)];
        slot.Kind = VxacRecordKind.VisibilityPair;
        slot.Vis = record;
        Volatile.Write(ref _writePos, w + 1);
        _dataAvailable.Set();
        return true;
    }

    public bool TryRecordMatchEvent(in VxacMatchEvent record)
    {
        if (!Active) return false;
        long w = Volatile.Read(ref _writePos);
        long r = Volatile.Read(ref _readPos);
        if (w - r >= _ring.Length)
        {
            Interlocked.Increment(ref _droppedRecords);
            return false;
        }
        ref RingSlot slot = ref _ring[(int)(w & _mask)];
        slot.Kind = VxacRecordKind.MatchEvent;
        slot.Event = record;
        Volatile.Write(ref _writePos, w + 1);
        _dataAvailable.Set();
        return true;
    }

    private void DrainLoop()
    {
        byte[] buf = new byte[1 + VxacFormat.MaxRecordPayloadBytes];
        try
        {
            while (true)
            {
                long r = Volatile.Read(ref _readPos);
                long w = Volatile.Read(ref _writePos);
                if (r < w)
                {
                    while (r < w)
                    {
                        ref RingSlot slot = ref _ring[(int)(r & _mask)];
                        buf[0] = (byte)slot.Kind;
                        int payloadLen = slot.Kind switch
                        {
                            VxacRecordKind.InputSubstep => Encode(in slot.Input, buf),
                            VxacRecordKind.ShotEngagement => Encode(in slot.Shot, buf),
                            VxacRecordKind.VisibilityPair => Encode(in slot.Vis, buf),
                            VxacRecordKind.MatchEvent => Encode(in slot.Event, buf),
                            _ => 0,
                        };
                        if (payloadLen > 0)
                        {
                            _outputStream.Write(buf, 0, 1 + payloadLen);
                            Interlocked.Increment(ref _writtenRecords);
                        }
                        r++;
                        Volatile.Write(ref _readPos, r);
                    }
                    continue;
                }

                if (_stopping)
                    break;

                _dataAvailable.Reset();
                // Re-check after Reset so a concurrent Set() cannot be missed.
                if (Volatile.Read(ref _readPos) < Volatile.Read(ref _writePos) || _stopping)
                    continue;
                _dataAvailable.Wait(50);
            }

            _outputStream.Flush();
            if (!ReferenceEquals(_outputStream, _rawStream))
                _outputStream.Dispose();
            if (!_leaveOpen)
                _rawStream.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            _fault = ex;
            try
            {
                if (!ReferenceEquals(_outputStream, _rawStream))
                    _outputStream.Dispose();
                if (!_leaveOpen)
                    _rawStream.Dispose();
            }
            catch { }
            Faulted?.Invoke(ex);
        }
    }

    private static int Encode(in VxacInputSubstep r, byte[] buf)
    {
        VxacFormat.EncodeInputSubstep(in r, buf.AsSpan(1, VxacFormat.InputSubstepBytes));
        return VxacFormat.InputSubstepBytes;
    }

    private static int Encode(in VxacShotEngagement r, byte[] buf)
    {
        VxacFormat.EncodeShotEngagement(in r, buf.AsSpan(1, VxacFormat.ShotEngagementBytes));
        return VxacFormat.ShotEngagementBytes;
    }

    private static int Encode(in VxacVisibilityPair r, byte[] buf)
    {
        VxacFormat.EncodeVisibilityPair(in r, buf.AsSpan(1, VxacFormat.VisibilityPairBytes));
        return VxacFormat.VisibilityPairBytes;
    }

    private static int Encode(in VxacMatchEvent r, byte[] buf)
    {
        VxacFormat.EncodeMatchEvent(in r, buf.AsSpan(1, VxacFormat.MatchEventBytes));
        return VxacFormat.MatchEventBytes;
    }

    public void Stop(uint finalTick = 0, float finalServerTime = 0f)
    {
        if (_stopping || _disposed)
            return;
        if (finalTick > 0 || finalServerTime > 0f)
        {
            TryRecordMatchEvent(new VxacMatchEvent
            {
                Tick = finalTick,
                ServerTime = finalServerTime,
                EventKind = VxacEventKind.MatchEnd,
            });
        }
        _stopping = true;
        _dataAvailable.Set();
        try { _writerTask.Wait(TimeSpan.FromSeconds(5)); }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        Stop();
        _disposed = true;
        _dataAvailable.Dispose();
    }
}
