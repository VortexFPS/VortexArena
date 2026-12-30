using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Engine.Particles;
using VortexArena.Game.Client;
using VortexArena.Net;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Net;

/// <summary>Whose gun a weapon effect belongs to, and where that gun is drawn.</summary>
public partial class NetGame
{
    // A shot starts a hand's breadth ahead of the eye. Players stand further apart than the tolerance.
    private const float ShotAhead = 25f;
    private const float ShooterTolerance = 48f;
    private const int BodyGun = 1 << 20; // tells the player's gun on their body from the same one in their hands

    /// <summary>The player seen through their own eyes who is not this client's: the one it follows, or 0.</summary>
    private int WatchedFirstPerson
        => _client is { SpectatingNetId: var id and > 0 } && _viewModel is { Visible: true } ? id : 0;

    private bool TryGetMuzzlePose(int shooter, out MuzzlePose pose)
    {
        pose = default;
        if (_client is not { } client) return false;
        if (shooter != MuzzleAnchors.Own)
            return _entityView is { } others && others.TryGetMuzzlePose(shooter, out pose);
        if (_entityView is { ShowLocalBody: true } bodies)
        {
            bool drawn = bodies.TryGetMuzzlePose(client.LocalNetId, out pose);
            pose.Gun += BodyGun;
            return drawn;
        }
        if (_viewModel is null || !IsInstanceValid(_viewModel) || !_viewModel.TryGetMuzzlePose(out pose)) return false;
        if (WatchedFirstPerson is > 0 and var watched && client.TryGetRemoteState(watched, out NetEntityState state))
            pose.Velocity = state.Velocity;
        return true;
    }

    /// <summary>
    /// Whose gun made an effect the server sent. Flashes and Arc beams name their shooter. The rest are matched to
    /// the player whose shots start where the effect does.
    /// </summary>
    private int ShooterOf(in ClientNet.EffectEvent e, string name)
    {
        MuzzleEffectKind kind = MuzzleEffects.For(name).Kind;
        if (kind == MuzzleEffectKind.None || _client is not { } client || _render is not { Muzzles.Enabled: true })
            return MuzzleAnchors.Nobody;
        if (e.FirstPersonCasing) return MuzzleAnchors.Own;
        int id = e.Flash.ShooterId > 0 ? e.Flash.ShooterId : e.ArcPath?.Shooter ?? 0;
        if (id <= 0 && kind is MuzzleEffectKind.Tracer or MuzzleEffectKind.Casing)
            id = FindShooter(e.Origin, kind == MuzzleEffectKind.Tracer ? e.Velocity - e.Origin : default);
        return GunOf(id);
    }

    private int ShooterOfProjectile(int id)
        => _client is { } client && client.TryGetRemoteState(id, out NetEntityState state) ? GunOf(state.Owner)
            : MuzzleAnchors.Nobody;

    /// <summary>The number <see cref="MuzzleAnchors"/> has for a player's gun.</summary>
    private int GunOf(int player) => player <= 0 ? MuzzleAnchors.Nobody
        : player == _client?.LocalNetId || player == WatchedFirstPerson ? MuzzleAnchors.Own : player;

    /// <param name="line">Where the shot went from <paramref name="origin"/>, or zero when that is not known.</param>
    private int FindShooter(NVec3 origin, NVec3 line)
    {
        ClientNet client = _client!;
        NVec3 ahead = line.LengthSquared() > 1f ? NVec3.Normalize(line) * ShotAhead : default;
        // Without a direction the shot may have started anywhere around the eye.
        float reach = ShooterTolerance + (ahead == default ? ShotAhead : 0f);
        float best = reach * reach;
        int found = 0;
        if (client.LocalState is { } own) Consider(client.LocalNetId, own);
        foreach (int id in client.RemoteIdKeys)
            if (client.TryGetRemoteState(id, out NetEntityState state)) Consider(id, state);
        return found;

        void Consider(int id, in NetEntityState state)
        {
            if (state.Kind != NetEntityKind.Player || (state.Flags & NetEntityFlags.Dead) != 0) return;
            float eye = (state.Flags & NetEntityFlags.Crouched) != 0 ? 20f : EyeHeight;
            float distance = NVec3.DistanceSquared(origin, state.Origin + new NVec3(0f, 0f, eye) + ahead);
            if (distance >= best) return;
            best = distance;
            found = id;
        }
    }

    /// <summary>A shot by the player seen through their own eyes flashes on the gun before the camera.</summary>
    private bool ShowWatchedFlash(in MuzzleFlashSource source)
    {
        if (source.ShooterId != WatchedFirstPerson || (uint)source.WeaponId >= Weapons.Count) return false;
        _viewModel!.Fire("", WeaponFlash.For(Weapons.ById(source.WeaponId), source.Mode).Model);
        return true;
    }
}
