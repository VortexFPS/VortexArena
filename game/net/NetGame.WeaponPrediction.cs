using System;
using System.Collections.Generic;
using System.Linq;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Prediction;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Game.Client;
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
    private PredictedHits? _weaponsHits;
    private ProjectileStepper? _weaponsStepper;
    private PredictedProjectileView? _weaponsProjectiles;
    private bool _predictWeaponsCv = true;
    private bool _predictHitsCv = true;
    private bool _predictProjectileHitsCv;
    private bool _predictKillsCv;
    private int _predictProjectilesCv = 1;
    private float _projectileBlendMs = PredictedProjectiles.DefaultBlendMs;
    private bool _predictPushCv = true;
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
        CvarService server = source.CvarsImpl;
        weapons.Enabled = (client.SharesServerSettings || client.HasWeaponBalance)
            && PredictedWeaponSettings.Allows(server.GetFloat("sv_predict_weapons"), _predictWeaponsCv);
        PredictedHits hits = _weaponsHits!;
        float hitRule = server.GetFloat("sv_predict_hits");
        hits.Enabled = PredictedWeaponSettings.Allows(hitRule, _predictHitsCv);
        hits.ProjectileHits = PredictedWeaponSettings.Allows(hitRule, _predictProjectileHitsCv);
        hits.PushSelf = _predictPushCv;
        hits.Kills = hits.Enabled && PredictedWeaponSettings.Allows(server.GetFloat("sv_predict_kills"), _predictKillsCv);
        weapons.Context.GunAlign = (int)CvOr("cl_gunalign", 3f);
        weapons.Context.Warpzones = _movementStep?.MapWarpzones; // adopted some time after the map is loaded
        PredictedProjectiles projectiles = weapons.Projectiles!;
        projectiles.Mode = _predictProjectilesCv;
        projectiles.BlendMs = _projectileBlendMs;
        projectiles.TickLength = client.ServerTickRate > 0f ? 1f / client.ServerTickRate : SimulationLoop.TicRate;
        _weaponsStepper!.Warpzones = weapons.Context.Warpzones;
        _weaponsStepper.Gravity = server.Has("sv_gravity") ? server.GetFloat("sv_gravity") : 800f;
        if (_weaponTraceCv)
            TraceWeapons(client, weapons);
    }

    /// <summary>What the server says about one of the player's <c>cl_predict_*</c> settings, for the menus.</summary>
    public int PredictionRule(string playerSetting)
    {
        EngineServices? source = _serverWorld?.Services ?? _world as EngineServices;
        return source is null || _client is not { } client || !(client.SharesServerSettings || client.HasWeaponBalance)
            ? 1 : PredictedWeaponSettings.RuleFor(playerSetting, source.CvarsImpl.GetFloat);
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
            + $"shown={shots.ShownCount} covered={shots.CoveredCount} arrived={shots.ArrivedCount} corrections={weapons.Corrections} "
            + $"hits={weapons.Hits.PredictedCount} confirmed={weapons.Hits.ConfirmedCount} takenback={weapons.Hits.TakenBackCount} "
            + $"pushes={weapons.Pushes.PredictedCount}/{weapons.Pushes.ConfirmedCount}/{weapons.Pushes.TakenBackCount} "
            + ProjectileTrace(weapons.Projectiles!));
    }

    private static string ProjectileTrace(PredictedProjectiles projectiles)
    {
        int flying = 0;
        double lead = 0;
        foreach (PredictedProjectiles.Flight flight in projectiles.Flights)
            if (!flight.IsGone)
            {
                flying++;
                lead = Math.Max(lead, flight.Lead);
            }
        PredictedFlightLedger events = projectiles.Events;
        return $"projectiles={projectiles.FiredCount} flying={flying} lead={lead * 1000:0}ms corrected={projectiles.CorrectedCount} behind={projectiles.BehindCount} "
            + $"refused={projectiles.RefusedCount} wrongend={projectiles.WrongEndCount} "
            + $"events={events.ShownCount}/{events.CoveredCount}/{events.ArrivedCount}";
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
        _weaponsStepper = new ProjectileStepper(world, services);
        _weapons = new WeaponPredictor(context, services, _weaponsStepper);
        PredictedProjectiles projectiles = _weapons.Projectiles!;
        _weaponsOutput = new PredictedShotOutput(_weapons.Shots, _weapons.Player, projectiles.Events);
        context.Effects = _weaponsOutput;
        services.SoundOutput = _weaponsOutput;
        _weaponsMap = source.CollisionWorld;
        _weaponsBrushes = new RemoteBrushCollision(world.Entities,
            submodels.ToDictionary(m => m.Name, m => (m.Mins, m.Maxs)));
        client.BrushesChanged += _weaponsBrushes.Sync;
        _weaponsBrushes.Sync(client.BrushModels);
        _weaponsOthers = new RemotePlayerStandIns(world.Entities)
        {
            SpeciesOf = _assets is { } assets ? (model, skin) => assets.LoadModelInfo(model, skin)?.Species : null,
        };
        _weaponsOutput.Others = _weaponsOthers;
        _weaponsHits = new PredictedHits(_weaponsOthers, _weapons.Player, _weapons.Hits)
        {
            Killed = OnKillPredicted,
            Pushes = _weapons.Pushes,
        };
        context.Damage = _weaponsHits;
        projectiles.Hits = _weaponsHits;
        projectiles.Others = _weaponsOthers;
        client.Predictor = _weapons;
    }

    /// <summary>
    /// Put the other players into the prediction's world where this frame draws them. Called right before the
    /// frame's commands are issued.
    /// </summary>
    private void PlaceOthersForWeapons()
    {
        if (_weapons is not { Running: true } weapons || _weaponsOthers is not { } others || _client is not { } client)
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
        _weaponsProjectiles?.Clear();
        _weapons = null;
        _weaponsStepper = null;
        _weaponsOutput = null;
        _weaponsMap = null;
        _weaponsBrushes = null;
        _weaponsOthers = null;
        _weaponsHits = null;
    }

    /// <summary>
    /// Draw and play what the shots of this frame's commands produced. Called right after the commands were
    /// issued, so a shot shows in the same frame as the click.
    /// </summary>
    private void ShowPredictedShots()
    {
        if (_weapons is not { } weapons || _client is not { } client)
            return;
        using var _ = VortexArena.Common.Diagnostics.Prof.Sample("ng.shots");
        if (_render?.Projectiles is { } renderer)
            (_weaponsProjectiles ??= new PredictedProjectileView(renderer)).Update(weapons.Projectiles!);
        if (weapons.Hits.Numbers.Count > 0)
            ShowPredictedNumbers(weapons.Hits.Numbers);
        if (_weaponsOutput is not { IsEmpty: false } output)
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
            string name = effect.Effect?.Name ?? effect.EffectName;
            if (!string.IsNullOrEmpty(name))
                ShowEffect(new ClientNet.EffectEvent(effect.Effect, effect.EffectName, effect.Origin, effect.Velocity,
                    effect.Count, effect.ColorMin, effect.ColorMax, firstPersonCasing: casing, arcPath: effect.ArcPath),
                    name, MuzzleAnchors.Own);
        }
        foreach (PredictedShotOutput.Sound sound in output.Sounds)
            _render?.OnSound(sound.Sample, sound.Origin, sound.Volume, sound.Attenuation, (int)sound.Channel,
                sound.FromPlayer ? client.LocalNetId : 0, sound.Pitch);
        foreach (AttachedDamageWire mark in output.Marks)
            _render?.OnAttachedDamage(mark);
        output.Clear();
        UpdatePredictedHitFeedback(HoldsArc()); // the sound of a hit belongs to the frame of the shot
    }

    /// <summary>
    /// The hit sound and the crosshair's flash, from the server's word and the predicted hits together. Returns
    /// false when there is no weapon prediction for the shown player, so the server's word alone has to do.
    /// </summary>
    private bool UpdatePredictedHitFeedback(bool haveArc)
    {
        if (_weapons is not { Hits.Seeded: true } weapons || _client is not { LocalState: not null, SpectatingNetId: 0 })
            return false;
        PredictedHitLedger hits = weapons.Hits;
        if (_hitSound is not null && _fullHud is not null
            && _hitSound.Update(haveArc, 0, hits.HitTime, hits.DamageTotal, hits.TypeHitTime, hits.KillTime,
                prompt: _weaponsHits is { Enabled: true }))
            _fullHud.Crosshair.HitFlash = 1f;
        return true;
    }

    private void ShowPredictedNumbers(List<PredictedHitLedger.Number> numbers)
    {
        if (_damageText is { } layer)
            foreach (PredictedHitLedger.Number number in numbers)
            {
                if (number.Change == PredictedHitLedger.NumberChange.TakeBack)
                {
                    layer.TakeBack(number.Id);
                    continue;
                }
                Godot.Vector3 place = DamageNumberPlace(number.Target, number.Position, out bool parity);
                layer.Predict(number, place, parity, canUse2d: true);
            }
        numbers.Clear();
    }

    private void OnDamageNumberReceived(DamageNumberWire number, int predicted)
    {
        if (_damageText is not { } layer)
            return;
        Godot.Vector3 place = DamageNumberPlace(number.Target, number.Position, out bool parity);
        layer.Add(number, predicted, place, parity, canUse2d: _client is { IsObserving: false });
    }

    /// <summary>Where the target of a hit is drawn, or where the message says it was when it is not in view.</summary>
    private Godot.Vector3 DamageNumberPlace(int target, System.Numerics.Vector3 reported, out bool spawnParity)
    {
        spawnParity = false;
        if (_client is { } client && client.TryGetRemoteState(target, out NetEntityState state))
        {
            spawnParity = (state.Flags & NetEntityFlags.SpawnParity) != 0;
            if (client.SampleRemote(target, client.PlayerRenderTime, out var origin, out _))
                reported = origin;
        }
        return Coords.ToGodot(reported);
    }

    private void OnKillPredicted(int victim, bool typing)
    {
        string name = ResolveScoreboardName(victim);
        if (name.Length > 0)
            _notifications?.PredictKill(name, typing, Godot.Time.GetTicksMsec() * 0.001);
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
        _viewModel.Fire(flash.Effect, flash.Model, fire2: mode == FireMode.Secondary);
        if (OutsideShooterId() == 0 && _entityView is { ShowLocalBody: true } bodies && _client is { } client)
            bodies.Flash(new MuzzleFlashSource(client.LocalNetId, weapon.RegistryId, mode));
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
