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
    private IReadOnlyList<BspCollisionBuilder.Submodel>? _clientSubmodels;
    private bool _predictWeaponsCv = true;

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
        _weaponsMap = source.CollisionWorld;
        _weaponsBrushes = new RemoteBrushCollision(world.Entities,
            submodels.ToDictionary(m => m.Name, m => (m.Mins, m.Maxs)));
        client.BrushesChanged += _weaponsBrushes.Sync;
        _weaponsBrushes.Sync(client.BrushModels);
        client.Predictor = _weapons;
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
        _weaponsMap = null;
        _weaponsBrushes = null;
    }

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
