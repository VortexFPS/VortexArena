using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Simulation;
using VortexArena.Game.Client;
using VortexArena.Net;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Net;

/// <summary>
/// After another player kills you: the view turns to them and follows them, their outline is lit through walls
/// for a few seconds, and a banner names them. The turning and the fading are <see cref="KillerCamera"/>; this
/// part finds the killer, tests the sight line and hands the results to the camera, the world and the HUD.
/// </summary>
public sealed partial class NetGame
{
    private readonly KillerCamera _killerCam = new();
    private KilledBy? _killedBy;     // arrived, but the snapshot with our death has not
    private float _killedByAge;
    private int _killerWeapon = -1;
    private bool _killerNamed;

    private void OnKilledBy(KilledBy kill)
    {
        _killedBy = kill;
        _killedByAge = 0f;
    }

    private void EndKillerCam()
    {
        _killedBy = null;
        _killerCam.Reset();
        if (_render is not null && Godot.GodotObject.IsInstanceValid(_render))
            _render.SetKiller(0, 0f);
        if (_fullHud is not null && Godot.GodotObject.IsInstanceValid(_fullHud) && _fullHud.KilledBy is { } banner)
            banner.Shown = 0f;
    }

    private void UpdateKillerCam(float dt, bool dead, NVec3 body, float eyeHeight)
    {
        if (_client is null || !_killerCam.Active && _killedBy is null)
            return;
        using var scope = FrameProfiler.Scope("ng.killcam");

        if (!dead)
        {
            if (_killerCam.Active) EndKillerCam();
            // The message and the snapshot travel on different channels and may swap places, but not for long.
            else if ((_killedByAge += dt) > 1f) _killedBy = null;
            return;
        }

        if (_killedBy is { } kill)
        {
            _killedBy = null;
            if (CvarOr(ClientViewCvars, "cl_killcam", 1f) == 0f)
                return;
            _killerCam.HighlightSeconds = System.Math.Clamp(
                CvarOr(ClientViewCvars, "cl_killcam_highlight", KillerCamera.DefaultHighlightSeconds), 0f, 30f);
            _killerCam.Begin(kill.KillerNetId, _viewAngles);
            _killerWeapon = kill.WeaponId;
            _killerNamed = false;
        }
        if (!_killerCam.Active)
            return;

        NVec3? killer = null;
        bool inSight = false;
        // A killer who died too is not followed to wherever they come back.
        if (_client.TryGetRemoteState(_killerCam.KillerId, out NetEntityState state)
            && (state.Flags & NetEntityFlags.Dead) == 0)
        {
            if (!_client.SampleRemote(_killerCam.KillerId, _client.PlayerRenderTime, out NVec3 origin, out _))
                origin = state.Origin;
            killer = origin + new NVec3(0f, 0f, 16f);
            // Tracking still needs the same sight test when the outline is disabled or has expired.
            if (_camera is not null && Api.Services is not null)
            {
                NVec3 eye = Coords.ToQuake(_camera.GlobalPosition);
                inSight = Clear(eye, origin + new NVec3(0f, 0f, 32f)) || Clear(eye, origin);
            }
        }

        // The death camera backs away from a point above the body along the view line: turning about that same
        // point keeps the killer in the middle of the picture.
        NVec3 pivot = body + new NVec3(0f, 0f, _view.ChaseActive ? 20f : eyeHeight);
        _killerCam.Update(dt * ResolveTimeScale(), pivot, killer, inSight);

        _render?.SetKiller(_killerCam.Highlighting ? _killerCam.KillerId : 0, _killerCam.Highlight);
        if (_fullHud?.KilledBy is { } banner)
        {
            if (!_killerNamed) _killerNamed = NameKiller(banner);
            banner.Shown = _killerNamed ? _killerCam.Banner : 0f;
        }

        static bool Clear(NVec3 from, NVec3 to)
        {
            TraceResult hit = Api.Trace.Trace(from, NVec3.Zero, NVec3.Zero, to, MoveFilter.WorldOnly, null);
            return !hit.StartSolid && hit.Fraction >= 1f;
        }
    }

    private bool NameKiller(Hud.KilledByPanel banner)
    {
        if (_client?.LatestScoreboard is not { } board)
            return false;
        foreach (ScoreRowWire row in board.Rows)
        {
            if (row.NetId != _killerCam.KillerId) continue;
            Weapon? weapon = _killerWeapon >= 0 && _killerWeapon < Weapons.All.Count ? Weapons.All[_killerWeapon] : null;
            banner.SetKiller(row.Name, weapon, IsTeamplay ? row.Team : 0, row.Country);
            return true;
        }
        return false;
    }
}
