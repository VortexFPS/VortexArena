using System;
using System.Collections.Generic;

namespace VortexArena.Net.Demo;

/// <summary>
/// [T80] One <see cref="IDemoSink"/> tap feeding several sinks: the match server's own recording (<c>sv_autodemo</c> /
/// <c>record</c>) and the relay uplink at once. <c>ServerNet</c> has a single <c>DemoSink</c> slot and pays one null
/// check per tap when nothing listens; this keeps that shape instead of turning every tap site into a loop.
///
/// <para>Per-child rules stay per child: chat goes through each child's own <see cref="IDemoSink.RecordChat"/> (a server
/// recording keeps team chat, the relay feed never does), and <see cref="AddMarker"/> returns the first child's marker
/// (the one the console reports) while every child records its own copy. <see cref="Kind"/> is the most private kind
/// present so a caller that still checks the policy itself errs towards recording less.</para>
///
/// <para>Thread-safety is the children's: the taps run on the sim thread (the worker when <c>sv_threaded</c>), and the
/// child list is immutable after construction.</para>
/// </summary>
public sealed class DemoSinkFanOut : IDemoSink
{
    private readonly IDemoSink[] _sinks;

    public DemoSinkFanOut(IEnumerable<IDemoSink> sinks)
    {
        ArgumentNullException.ThrowIfNull(sinks);
        var list = new List<IDemoSink>();
        foreach (IDemoSink s in sinks)
            if (s is not null)
                list.Add(s);
        _sinks = list.ToArray();
    }

    /// <summary>The sinks, in tap order.</summary>
    public IReadOnlyList<IDemoSink> Sinks => _sinks;

    /// <summary>The one sink to install for <paramref name="sinks"/>: null for none, the sink itself for one, a fan-out
    /// otherwise. Keeps the single-recorder path exactly as it was.</summary>
    public static IDemoSink? Combine(params IDemoSink?[] sinks)
    {
        IDemoSink? only = null;
        int count = 0;
        foreach (IDemoSink? s in sinks)
            if (s is not null)
            {
                only = s;
                count++;
            }
        return count switch
        {
            0 => null,
            1 => only,
            _ => new DemoSinkFanOut(Array.FindAll(sinks, s => s is not null)!),
        };
    }

    public DemoKind Kind
    {
        get
        {
            DemoKind kind = DemoKind.Server;
            foreach (IDemoSink s in _sinks)
                if (s.Kind != DemoKind.Server)
                    kind = s.Kind;
            return kind;
        }
    }

    public void RecordTick(float serverTime, IReadOnlyDictionary<int, NetEntityState> entities)
    {
        foreach (IDemoSink s in _sinks)
            s.RecordTick(serverTime, entities);
    }

    public void RecordEventPacket(ReadOnlySpan<byte> packet, bool reliable)
    {
        foreach (IDemoSink s in _sinks)
            s.RecordEventPacket(packet, reliable);
    }

    public void RecordViewAngles(IReadOnlyList<DemoViewAngle> angles)
    {
        foreach (IDemoSink s in _sinks)
            s.RecordViewAngles(angles);
    }

    public void RecordState(DemoStateChannel channel, ReadOnlySpan<byte> block)
    {
        foreach (IDemoSink s in _sinks)
            s.RecordState(channel, block);
    }

    public DemoMarker? AddMarker(DemoMarkerKind kind, string label, int authorNetId, double minIntervalSeconds = 0)
    {
        DemoMarker? first = null;
        foreach (IDemoSink s in _sinks)
        {
            DemoMarker? m = s.AddMarker(kind, label, authorNetId, minIntervalSeconds);
            first ??= m;
        }
        return first;
    }

    public void RecordChat(DemoChatScope scope, ReadOnlySpan<byte> packet)
    {
        foreach (IDemoSink s in _sinks)
            s.RecordChat(scope, packet);
    }

    public void RecordMatchEvent(in DemoMatchEvent e)
    {
        foreach (IDemoSink s in _sinks)
            s.RecordMatchEvent(e);
    }

    public void AddRosterEntry(DemoRosterEntry entry)
    {
        foreach (IDemoSink s in _sinks)
            s.AddRosterEntry(entry);
    }
}
