using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;

namespace VortexArena.Net;

/// <summary>Atomic map-portal replacement on the ordered reliable control channel.
/// Inline BSP model numbers are stable across peers. A zero destination unlinks one end.
/// Coordinates stay full precision so client and server agree even at the plane.</summary>
public static class WarpzoneStateWire
{
    public const int MaxZones = 256;
    private const int EntryBytes = 4 + 6 * 12;

    public readonly record struct Entry(int Model, int Destination, Vector3 Origin, Vector3 Angles,
        Vector3 Mins, Vector3 Maxs, Vector3 PlaneOrigin, Vector3 PlaneAngles);

    public static void Write(BitWriter writer, IReadOnlyList<Entry> entries)
    {
        if (entries.Count > MaxZones) throw new ArgumentOutOfRangeException(nameof(entries));
        writer.WriteUShort(entries.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            var z = entries[i];
            writer.WriteUShort(z.Model);
            writer.WriteUShort(z.Destination);
            writer.WriteVector(z.Origin, NetPrecision.Float);
            writer.WriteVector(z.Angles, NetPrecision.Float);
            writer.WriteVector(z.Mins, NetPrecision.Float);
            writer.WriteVector(z.Maxs, NetPrecision.Float);
            writer.WriteVector(z.PlaneOrigin, NetPrecision.Float);
            writer.WriteVector(z.PlaneAngles, NetPrecision.Float);
        }
    }

    /// <summary>One receiver per connection. Frames may arrive before the client mounts the map.
    /// Commit only after validating every destination. Keep the actual zone objects alive
    /// across moves and reconnects because the renderer holds references to them.</summary>
    public sealed class Receiver
    {
        private readonly Dictionary<int, Warpzone> _zones = new();
        private readonly Dictionary<int, Entry> _pending = new();
        public WarpzoneManager Manager { get; private set; } = new();
        public bool Received { get; private set; }
        public event Action? MembershipChanged;

        public bool Receive(ref BitReader reader)
        {
            int count = reader.ReadUShort();
            if (reader.BadRead || count > MaxZones || reader.Remaining != count * EntryBytes)
                return false;
            _pending.Clear();
            for (int i = 0; i < count; i++)
            {
                int id = reader.ReadUShort(), dest = reader.ReadUShort();
                var entry = new Entry(id, dest, reader.ReadVector(NetPrecision.Float), reader.ReadVector(NetPrecision.Float),
                    reader.ReadVector(NetPrecision.Float), reader.ReadVector(NetPrecision.Float),
                    reader.ReadVector(NetPrecision.Float), reader.ReadVector(NetPrecision.Float));
                if (id == 0 || !_pending.TryAdd(id, entry)
                    || !Valid(entry.Origin) || !Valid(entry.Angles) || !Valid(entry.PlaneOrigin)
                    || !Valid(entry.PlaneAngles) || !Valid(entry.Mins) || !Valid(entry.Maxs)
                    || Vector3.Min(entry.Mins, entry.Maxs) != entry.Mins)
                    return false;
            }
            foreach (var z in _pending.Values)
                if (z.Destination != 0 && !_pending.ContainsKey(z.Destination))
                    return false;

            bool changed = !Received || _zones.Count != count;
            foreach (var z in _pending.Values)
                if (!_zones.ContainsKey(z.Model)) changed = true;
            if (changed)
            {
                _zones.Clear();
                Manager = new WarpzoneManager();
                foreach (var id in _pending.Keys)
                    _zones.Add(id, Manager.Add(new Warpzone { Trigger = new Entity { Model = "*" + id, Solid = Solid.Trigger } }));
            }

            foreach (var z in _pending.Values)
            {
                var zone = _zones[z.Model];
                var brush = zone.Trigger!;
                (brush.Origin, brush.Angles, brush.Mins, brush.Maxs) = (z.Origin, z.Angles, z.Mins, z.Maxs);
                WarpzoneView.TriggerWorldBounds(brush, out var min, out var max);
                (brush.AbsMin, brush.AbsMax) = (min, max);
                (zone.InOrigin, zone.InAngles) = (z.PlaneOrigin, z.PlaneAngles);
                zone.Partner = _zones.GetValueOrDefault(z.Destination);
                if (zone.Partner is null)
                {
                    zone.Transform = default;
                    zone.OutOrigin = zone.OutAngles = default;
                    continue;
                }
                var exit = _pending[z.Destination];
                (zone.OutOrigin, zone.OutAngles) = (exit.PlaneOrigin, exit.PlaneAngles);
                zone.Transform = new(zone.InOrigin, zone.InAngles, zone.OutOrigin, zone.OutAngles);
            }
            Received = true;
            if (changed) MembershipChanged?.Invoke();
            return true;
        }

        private static bool Valid(Vector3 v) => v.LengthSquared() < 1e16f;
    }
}
