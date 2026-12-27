// Connects the procedural sky and the weather to a match.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using VortexArena.Common.Atmosphere;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Game.Atmosphere;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Net;

public partial class NetGame
{
    private AtmosphereHost? _atmosphere;
    private CollisionWorld? _exposureOf;
    private WeatherOrder? _serverWeather;
    private Task<SkyExposure?>? _exposureTask;
    private CancellationTokenSource? _exposureCancel;

    private void AttachAtmosphere()
    {
        if (_worldEnv is null || _atmosphere is not null)
            return;
        _atmosphere = AtmosphereHost.Create(_worldEnv, ReadAtmosphereFile);
        _atmosphere.ServerTime = () => _renderClock;
        AddChild(_atmosphere);
        _atmosphere.Floor = FindFloor;
        if (_render is not null)
            _render.FootfallHook = OnFootfall;
        ReadMapAtmosphere();
    }

    // Puts a footprint on the map. Doors and lifts move away from under their prints, so they get none.
    private static bool FindFloor(NVec3 from, NVec3 to, out NVec3 point, out NVec3 normal)
    {
        point = to;
        normal = NVec3.UnitZ;
        if (Api.Services is null)
            return false;
        TraceResult hit = Api.Trace.Trace(from, NVec3.Zero, NVec3.Zero, to, MoveFilter.NoMonsters, null);
        point = hit.EndPos;
        normal = hit.PlaneNormal;
        return !hit.StartSolid && hit.Fraction < 1f && hit.Ent is not { Solid: Solid.Bsp };
    }

    private StrideTracker? _stride;

    private void OnFootfall(Entity player, Footfall step)
    {
        // Cloaked players would give themselves away.
        if (_atmosphere is not { WantsFootfalls: true } || player.Alpha is > 0f and < 0.5f)
            return;
        // In first person the stride below makes the local player's steps.
        if (player.Index == _client?.LocalNetId && _entityView is not { ShowLocalBody: true })
            return;
        _atmosphere.Step(player.Index, step);
    }

    // The local player has no animated legs in first person. Their steps follow from the distance they cover.
    private void TrackOwnSteps()
    {
        if (_atmosphere is not { WantsFootfalls: true } || _client is not { Health: > 0, SpectatingNetId: 0 } me || IsLocalObserving
            || _entityView is { ShowLocalBody: true } || _fullHud?.Vehicle?.InVehicle == true)
        {
            _stride?.Reset();
            return;
        }
        _stride ??= new StrideTracker(step => _atmosphere?.Step(_client?.LocalNetId ?? 0, step));
        _stride.Advance(me.PredictedOrigin, me.PredictedVelocity, _viewAngles.Y * (MathF.PI / 180f), me.PredictedOnGround,
            _carrier?.IsDucked ?? false, VortexArena.Game.Client.ClientRenderTime.ScaleDelta((float)GetProcessDeltaTime()));
    }

    private byte[]? ReadAtmosphereFile(string path)
    {
        try
        {
            return _assets?.Assets.Vfs is { } vfs && vfs.Exists(path) ? vfs.ReadBytes(path) : null;
        }
        catch (Exception e) when (e is IOException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>The map's own sky and weather keys.</summary>
    private void ReadMapAtmosphere()
    {
        if (_atmosphere is null)
            return;
        IReadOnlyDictionary<string, string>? world = _vmapDoc?.Worldspawn()?.Fields;
        if (world is null && LightingBsp is { Entities.Count: > 0 } bsp)
            world = bsp.Entities[0];
        _atmosphere.SetSky(world?.GetValueOrDefault(AtmoKeys.Sky));
        _atmosphere.SetWeather(world is null ? WeatherOrder.None : WeatherOrder.FromMap(world));
    }

    // Once per frame. The shelter map follows the collision world, which is replaced as a whole when it changes.
    private void UpdateAtmosphere()
    {
        if (_atmosphere is null)
            return;
        TrackOwnSteps();
        if (_exposureTask is { IsCompleted: true } done)
        {
            _exposureTask = null;
            if (done.IsCompletedSuccessfully)
            {
                _atmosphere.SetExposure(done.Result);
                if (done.Result is { } map)
                    VortexArena.Common.Diagnostics.Log.Info($"[weather] shelter map {map.Width}x{map.Height}, {map.Cell:0.#}u, open {map.OpenShare:P0}, floor {map.Floor:0}");
            }
            else if (done.IsFaulted)
                VortexArena.Common.Diagnostics.Log.Warn($"[weather] no shelter map: {done.Exception?.GetBaseException().Message}");
        }
        bool editing = FollowEditedMap();
        // Also when a playtest starts: the editor may have shown something the server never announced.
        WeatherOrder? order = _client?.Weather;
        if (!editing && (_editedShown || order is not null && !ReferenceEquals(order, _serverWeather)))
        {
            _serverWeather = order;
            _atmosphere.SetWeather(order ?? _editedWeather);
        }
        _editedShown = editing;
        _atmosphere.FogRequired = _client is { } c && (c.ServerFlags & Common.Gameplay.ServerFlags.RequireFog) != 0;
        bool wantExposure = _atmosphere.NeedsExposure
            || (_editorHudShell is { IsEditorSession: true, AtmospherePanel.Visible: true });
        if (!wantExposure)
            return;
        CollisionWorld? world = AtmosphereCollision();
        if (world is null || ReferenceEquals(world, _exposureOf))
            return;
        _exposureOf = world;
        _exposureCancel?.Cancel();
        _exposureCancel = new CancellationTokenSource();
        CancellationToken cancel = _exposureCancel.Token;
        List<Brush> brushes = world.Snapshot();
        _exposureTask = Task.Run(() => SkyExposure.Build(brushes, 2048, cancel), cancel);
    }

    private (string? Sky, string? Weather, string? Cycle) _editedKeys;
    private WeatherOrder _editedWeather = WeatherOrder.None;
    private bool _editedShown;
    private string? _previewWeather;
    private WeatherOrder _previewOrder = WeatherOrder.None;

    // In the map editor the open document is the source, so that every edit and every undo shows at once.
    // During a playtest the server's changes count again.
    private bool FollowEditedMap()
    {
        if (_editor is not { Active: true, Document: { } doc } || _editorHudShell is not { } shell || !IsEditorGametype)
            return false;
        IReadOnlyDictionary<string, string>? world = doc.Worldspawn()?.Fields;
        var keys = (world?.GetValueOrDefault(AtmoKeys.Sky), world?.GetValueOrDefault(AtmoKeys.Weather), world?.GetValueOrDefault(AtmoKeys.Cycle));
        if (keys != _editedKeys)
        {
            _editedKeys = keys;
            _editedWeather = world is null ? WeatherOrder.None : WeatherOrder.FromMap(world);
        }
        string? sky = shell.AtmospherePanel.PreviewSky, weather = shell.AtmospherePanel.PreviewWeather;
        _atmosphere!.SetSky(sky ?? keys.Item1, editing: sky is not null);
        if (!shell.IsEditing)
        {
            // A playtest reads the document when it starts. This keeps up with edits made from the console meanwhile,
            // so that a trigger which goes back to the map's own weather finds the present one.
            if (_serverWorld is not null && MapWeather.FromMap != _editedWeather)
                lock (_server?.SimGate ?? this)
                    MapWeather.Load(world);
            return false;
        }
        if (weather is not null && weather != _previewWeather)
        {
            _previewWeather = weather;
            _previewOrder = WeatherOrder.Fixed(weather);
        }
        _atmosphere.SetWeather(weather is null ? _editedWeather : _previewOrder);
        return true;
    }

    private CollisionWorld? AtmosphereCollision()
        => _serverWorld?.Services.CollisionWorld ?? _listenCollisionWorld
            ?? (Common.Services.Api.Services as EngineServices)?.CollisionWorld;

    private void DetachAtmosphere()
    {
        _exposureCancel?.Cancel();
        _exposureOf = null;
        _serverWeather = null;
        _exposureTask = null;
    }
}
