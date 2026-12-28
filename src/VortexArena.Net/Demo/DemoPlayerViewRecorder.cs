using System.Collections.Generic;

namespace VortexArena.Net.Demo;

/// <summary>
/// [T78 recorder gaps] The recorder side of <see cref="DemoStateChannel.PlayerView"/>: which players' HUDs go into the
/// sink this tick, and the tombstones for players who left. Godot-free so its rules are tested; ServerNet drives it from
/// the demo tap with one <see cref="Player"/> call per in-game player between <see cref="Begin"/> and <see cref="End"/>.
///
/// <para><b>Who left</b> is tracked across sinks. The tap's sink object changes whenever a recorder starts or stops
/// while the relay uplink is attached (<c>DemoSinkFanOut.Combine</c> builds a new fan-out), but the uplink inside it
/// carries on with the players it already wrote. Forgetting the known ids on a sink change would lose the tombstone of
/// a player who leaves on that tick, and the uplink would re-emit their frozen HUD at every keyframe for the rest of the
/// stream. A tombstone for a key a fresh recorder never wrote costs nothing: the encoder writes nothing for it.</para>
///
/// <para><b>Rate.</b> A held Vortex charge, Arc heat, jetpack fuel and pressed keys change on almost every tick, and a
/// block is about 90 bytes per player. A block whose only changes are in those fields is written at most every
/// <see cref="ContinuousInterval"/> seconds (the HUD draws a bar and a key cluster from them, and 20 Hz is smooth for
/// both); a change anywhere else (health, armor, weapon, ammo, weapons owned, respawn, clip, Hagar load, mines) is
/// written on the tick it happens. The last value always lands: once the interval has passed, any difference from
/// the block last written is written.</para>
/// </summary>
public sealed class DemoPlayerViewRecorder
{
    /// <summary>Minimum seconds between two blocks for one player that differ only in fast-changing fields.</summary>
    public const float ContinuousInterval = 0.05f;

    private readonly Dictionary<int, (DemoPlayerView View, float Time)> _written = new();
    private readonly HashSet<int> _known = new();
    private readonly HashSet<int> _seen = new();
    private readonly List<int> _gone = new();
    private readonly BitWriter _writer = new(DemoLiveState.PlayerViewBlockBytes);

    /// <summary>Start a tick. <paramref name="newSink"/>: the sink object changed, so the rate limit starts over (a
    /// recorder that just started must get every player's HUD at once); the known players are kept (see the type).</summary>
    public void Begin(bool newSink)
    {
        if (newSink)
            _written.Clear();
        _seen.Clear();
    }

    /// <summary>One in-game player's HUD this tick, written to <paramref name="sink"/> unless the rate limit holds it
    /// back. The sink still dedups unchanged blocks.</summary>
    public void Player(IDemoSink sink, int netId, in DemoPlayerView view, float now)
    {
        if (netId <= 0 || netId > ushort.MaxValue)
            return;
        _seen.Add(netId);
        _known.Add(netId);
        if (_written.TryGetValue(netId, out (DemoPlayerView View, float Time) last)
            && SameDiscrete(last.View, view) && now - last.Time < ContinuousInterval && now >= last.Time)
            return;
        _written[netId] = (view, now);
        _writer.Reset();
        view.Write(_writer, netId);
        sink.RecordState(DemoStateChannel.PlayerView, _writer.WrittenSpan);
    }

    /// <summary>End a tick: a tombstone for every player written before and not seen this tick.</summary>
    public void End(IDemoSink sink)
    {
        _gone.Clear();
        foreach (int id in _known)
            if (!_seen.Contains(id))
                _gone.Add(id);
        foreach (int id in _gone)
        {
            _known.Remove(id);
            _written.Remove(id);
            sink.RecordState(DemoStateChannel.PlayerView, DemoLiveState.Tombstone(id));
        }
    }

    /// <summary>Every field but the fast-changing ones (Vortex charge and pool, Arc heat, fuel, pressed keys) equal.</summary>
    public static bool SameDiscrete(in DemoPlayerView a, in DemoPlayerView b)
        => a.Health == b.Health && a.Armor == b.Armor && a.WeaponId == b.WeaponId
           && a.RespawnTime.Equals(b.RespawnTime)
           && a.Rings.ClipLoad.Equals(b.Rings.ClipLoad) && a.Rings.ClipSize.Equals(b.Rings.ClipSize)
           && a.Rings.HagarLoad.Equals(b.Rings.HagarLoad) && a.Rings.HagarLoadMax.Equals(b.Rings.HagarLoadMax)
           && a.Rings.MineCount.Equals(b.Rings.MineCount) && a.Rings.MineLimit.Equals(b.Rings.MineLimit)
           && a.Inventory.Shells.Equals(b.Inventory.Shells) && a.Inventory.Bullets.Equals(b.Inventory.Bullets)
           && a.Inventory.Rockets.Equals(b.Inventory.Rockets) && a.Inventory.Cells.Equals(b.Inventory.Cells)
           && a.Inventory.WeaponBits == b.Inventory.WeaponBits && a.Inventory.UnlimitedAmmo == b.Inventory.UnlimitedAmmo
           && a.Inventory.ItemFlags == b.Inventory.ItemFlags;
}
