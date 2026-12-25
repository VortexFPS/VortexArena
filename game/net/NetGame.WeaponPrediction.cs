using System;
using System.Collections.Generic;
using System.Linq;
using VortexArena.Common.Gameplay;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Net;

namespace VortexArena.Game.Net;

/// <summary>
/// The world the local player's weapons run in ahead of the server (planning/specs/predicted-weapons.md, section 4.1).
///
/// It has the map's collision and the moving brushes the server reports, and nothing else of the match: not the
/// client's own entity table and, on a listen host, not the server's either. The weapon code can therefore do
/// whatever it does on the server without changing anything real, and without waiting for the server's thread.
/// </summary>
public sealed partial class NetGame
{
    private WeaponPredictor? _weapons;
    private CollisionWorld? _weaponsMap;
    private RemoteBrushCollision? _weaponsBrushes;
    private RemotePlayerStandIns? _weaponsOthers;
    private PredictedShotOutput? _weaponsOutput;
    private IReadOnlyList<BspCollisionBuilder.Submodel>? _clientSubmodels;
    private bool _predictWeaponsCv = true;
    private bool _weaponTraceCv; // net_weapon_trace
    private double _weaponTraceNext;
    private int _weaponTraceCorrections;

    /// <summary>
    /// Keep the weapon predictor in step with the loaded map and the settings. Called every frame before input is
    /// sampled; it only does work when the map's collision was replaced.
    /// </summary>
    private void UpdateWeaponPrediction()
    {
        if (_client is not { } client)
            return;
        EngineServices? source = _serverWorld?.Services ?? _world as EngineServices;
        IReadOnlyList<BspCollisionBuilder.Submodel>? submodels = _serverWorld?.BrushModels ?? _clientSubmodels;
        if (source is null || submodels is null)
            return; // no map yet: the server's own shots are shown until there is one

        if (_weapons is null || !ReferenceEquals(_weaponsMap, source.CollisionWorld))
            BuildWeaponPrediction(client, source, submodels);

        WeaponPredictor weapons = _weapons!;
        int server = (int)source.CvarsImpl.GetFloat("sv_predict_weapons");
        weapons.Enabled = (client.SharesServerSettings || client.HasWeaponBalance)
            && (server >= 2 || (server == 1 && _predictWeaponsCv));
        weapons.Context.GunAlign = (int)CvOr("cl_gunalign", 3f);
        weapons.Context.Warpzones = _movementStep?.MapWarpzones; // adopted some time after the map is loaded
        if (_weaponTraceCv)
            TraceWeapons(client, weapons);
    }

    /// <summary><c>net_weapon_trace 1</c>: one line a second, and one for each correction (docs/NET-DEBUGGING.md).</summary>
    private void TraceWeapons(ClientNet client, WeaponPredictor weapons)
    {
        if (weapons.Corrections != _weaponTraceCorrections)
        {
            _weaponTraceCorrections = weapons.Corrections;
            Godot.GD.Print($"[weapontrace] correction {weapons.Corrections}: {weapons.LastDifference}");
        }
        double now = Godot.Time.GetTicksMsec() * 0.001;
        if (now < _weaponTraceNext)
            return;
        _weaponTraceNext = now + 1.0;
        PredictedShotLedger shots = weapons.Shots;
        Godot.GD.Print($"[weapontrace] running={weapons.Running} active={weapons.Active} weapon={client.ActiveWeaponId} "
            + $"shown={shots.ShownCount} covered={shots.CoveredCount} arrived={shots.ArrivedCount} corrections={weapons.Corrections}");
    }

    private void BuildWeaponPrediction(ClientNet client, EngineServices source,
        IReadOnlyList<BspCollisionBuilder.Submodel> submodels)
    {
        CloseWeaponPrediction();
        EngineServices world = EngineServices.ForPrediction(source, submodels, source.CvarsImpl);
        var services = new PredictionServices(world);
        CvarService own = _sharedCvars ?? source.CvarsImpl;
        var context = new PredictionContext(services)
        {
            PlayerCvars = own,
            DefaultWeaponPriority = own.GetDefault("cl_weaponpriority"),
        };
        _weapons = new WeaponPredictor(context, services);
        _weaponsOutput = new PredictedShotOutput(_weapons.Shots, _weapons.Player);
        context.Effects = _weaponsOutput;
        services.SoundOutput = _weaponsOutput;
        _weaponsMap = source.CollisionWorld;
        _weaponsBrushes = new RemoteBrushCollision(world.Entities,
            submodels.ToDictionary(m => m.Name, m => (m.Mins, m.Maxs)));
        client.BrushesChanged += _weaponsBrushes.Sync;
        _weaponsBrushes.Sync(client.BrushModels);
        _weaponsOthers = new RemotePlayerStandIns(world.Entities);
        client.Predictor = _weapons;
    }

    /// <summary>
    /// Put the other players into the prediction's world where this frame draws them. Called right before the
    /// frame's commands are issued.
    /// </summary>
    private void PlaceOthersForWeapons()
    {
        if (_weapons is not { Active: true } weapons || _weaponsOthers is not { } others || _client is not { } client)
            return;
        using var scope = VortexArena.Game.Client.FrameProfiler.Scope("ng.weapons.others");
        weapons.Player.Team = client.LocalState?.Colormap ?? 0;
        float now = client.PlayerRenderTime;
        others.Begin();
        foreach (int id in client.RemoteIdKeys)
        {
            if (!client.TryGetRemoteState(id, out NetEntityState state) || !RemotePlayerStandIns.Concerns(state.Kind))
                continue;
            if (!client.SampleRemote(id, now, out var origin, out _))
                origin = state.Origin;
            others.Place(id, state, origin);
        }
        others.End();
    }

    private void CloseWeaponPrediction()
    {
        if (_client is not null)
        {
            _client.Predictor = null;
            if (_weaponsBrushes is not null)
                _client.BrushesChanged -= _weaponsBrushes.Sync;
        }
        _weapons = null;
        _weaponsOutput = null;
        _weaponsMap = null;
        _weaponsBrushes = null;
        _weaponsOthers = null;
    }

    /// <summary>
    /// Draw and play what the shots of this frame's commands produced. Called right after the commands were
    /// issued, so a shot shows in the same frame as the click.
    /// </summary>
    private void ShowPredictedShots()
    {
        if (_weaponsOutput is not { IsEmpty: false } output || _client is not { } client)
            return;

        foreach (EffectRequest effect in output.Effects)
        {
            if (output.IsOwnFlash(effect))
            {
                ShowOwnFlash(effect.FlashWeapon, effect.FlashMode);
                continue;
            }
            // The rules the server applies to the casings it sends their shooter.
            bool casing = effect.CasingOwner is not null;
            if (casing && (CvOr("cl_casings", 1f) == 0f || (int)CvOr("r_drawviewmodel", 1f) == 0))
                continue;
            OnEffectReceived(new ClientNet.EffectEvent(effect.Effect, effect.EffectName, effect.Origin, effect.Velocity,
                effect.Count, effect.ColorMin, effect.ColorMax, firstPersonCasing: casing, arcPath: effect.ArcPath));
        }
        foreach (PredictedShotOutput.Sound sound in output.Sounds)
            _render?.OnSound(sound.Sample, sound.Origin, sound.Volume, sound.Attenuation, (int)sound.Channel,
                sound.FromPlayer ? client.LocalNetId : 0, sound.Pitch);
        output.Clear();
    }

    /// <summary>The player's own muzzle flash, on the gun in their hands.</summary>
    /// <param name="weapon">The weapon that fired, or null for the one in hand and its primary attack.</param>
    private void ShowOwnFlash(Weapon? weapon, FireMode mode)
    {
        _hud?.PulseFire();
        if (_viewModel is null)
            return;
        if (weapon is null)
        {
            _viewModel.Fire();
            return;
        }
        WeaponFlash flash = WeaponFlash.For(weapon, mode);
        _viewModel.Fire(flash.Effect, flash.Model);
    }

    /// <summary>
    /// The weapon in hand shows its own shots, predicted or as the server reports them, and the refire clock
    /// below (<see cref="UpdateLocalFireFeedback"/>) must not guess at them as well.
    /// </summary>
    private bool WeaponShowsItsOwnShots
        => _weapons is { ServerNamesShots: true } && _client is { } client && PredictsWeapon(client.ActiveWeaponId);

    /// <summary>
    /// The player whose weapon state the screen shows: the predicted one while it runs and the weapon in hand
    /// supports it, else the listen host's own player, else null.
    /// </summary>
    private Player? ShownWeaponPlayer
        => _weapons is { Active: true } weapons && _client?.PredictedWeapons is { } state
            && PredictsWeapon(state.HeldWeaponId) ? weapons.Player : LocalServerPlayer;

    private static bool PredictsWeapon(int id)
        => id >= 0 && id < Weapons.Count && Weapons.ById(id).SupportsPrediction;
}
