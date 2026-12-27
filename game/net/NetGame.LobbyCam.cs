using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Framework;
using VortexArena.Common.MapCameras;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Console;
using VortexArena.Engine.MapCameras;
using VortexArena.Game.Client;
using VortexArena.Net;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Net;

/// <summary>
/// The scenic view of a player who has not joined, or has stopped watching somebody. <see cref="LobbyCameraDirector"/>
/// chooses and moves the camera; this part finds the map's cameras, tells it where the players are, puts the result on
/// screen and hands the view over when a movement key goes down. Also the console commands that save cameras.
/// </summary>
public sealed partial class NetGame
{
    private readonly LobbyCameraDirector _lobbyCam = new();
    private readonly List<LobbyActor> _lobbyActors = new();
    private MapCameraCatalog? _mapCameras;
    private string? _mapCamerasOf;
    private Task<MapCameraCatalog>? _mapCamerasTask;
    private CancellationTokenSource? _mapCamerasCancel;
    private ColorRect? _lobbyFade;
    private bool _viewSeen;   // the camera already showed something the lobby view can take over from
    private (NVec3 Eye, NVec3 Angles, ulong Until)? _flyFrom;   // waiting for the server to put us there

    /// <summary>Whether this client is somebody looking at the map: no body, nobody watched, and no other owner of the
    /// camera such as the editor, a replay or a benchmark.</summary>
    private bool WantsLobbyCam => _client is { Accepted: true, IsObserving: true, SpectatingNetId: 0, MatchIntermission: false }
        && !IsEditorGametype && !BenchSpectateActive && !ObserverCamera.Active && !_isHeadless && _spectatorCam is null
        // A host who is about to join would only see it flash by.
        && !(_isListenServer && !_hostJoinDone);

    /// <summary>Place the camera for this frame. False when the view is not the lobby's.</summary>
    private bool UpdateLobbyCam(float dt)
    {
        if (!WantsLobbyCam)
        {
            EndLobbyCam();
            return false;
        }
        using var scope = Prof.Sample("lobby.cam");
        FindMapCameras();
        if (_flyFrom is { } fly)
        {
            // The view stays where it was until the server has moved us there.
            if (Time.GetTicksMsec() < fly.Until && NVec3.Distance(_client!.PredictedOrigin, fly.Eye) > 400f)
            {
                PinView(fly.Eye, _viewAngles, null, dt);
                return true;
            }
            _flyFrom = null;
        }
        if (_lobbyCam.Released || _lobbyCam.Cameras.Count == 0)
            return false;

        _lobbyCam.Interval = CvarOr(ClientViewCvars, "cl_lobby_cam_interval", LobbyCameraDirector.DefaultInterval);
        Vector2 size = GetViewport().GetVisibleRect().Size;
        float aspect = size.Y > 0f ? size.X / size.Y : 16f / 9f;
        FindLobbyActors();
        if (!_lobbyCam.Active)
        {
            Transform3D view = _camera!.GlobalTransform;
            _lobbyCam.Enter(_viewSeen ? (Coords.ToQuake(view.Origin), MapSpace.AnglesTo(Coords.ToQuake(-view.Basis.Z))) : null,
                _lobbyActors, LobbySees, aspect);
        }
        else if (LoadingScreen is null)
            _lobbyCam.Update(dt, _lobbyActors, LobbySees, aspect);
        if (!_lobbyCam.Active)
            return false;

        if (GameplayInputActive && (BindTable.Forward != 0f || BindTable.Side != 0f))
        {
            ReleaseLobbyCam();
            return true;
        }
        PinView(_lobbyCam.Eye, _lobbyCam.Angles, _lobbyCam.Current, dt);
        ShowLobbyFade(_lobbyCam.Fade);
        return true;
    }

    private void EndLobbyCam()
    {
        _flyFrom = null;
        if (!_lobbyCam.Active && !_lobbyCam.Released) return;
        _lobbyCam.Leave();
        ShowLobbyFade(0f);
    }

    /// <summary>From here on the player flies, starting from what they see.</summary>
    private void ReleaseLobbyCam()
    {
        NVec3 eye = _lobbyCam.Eye, angles = _lobbyCam.Angles;
        _lobbyCam.Release();
        ShowLobbyFade(0f);
        _viewAngles = new NVec3(Mathf.Clamp(angles.X, _pitchMinCv, _pitchMaxCv), angles.Y, 0f);
        _flyFrom = (eye, _viewAngles, Time.GetTicksMsec() + 600);
        SendStringCommand(string.Create(CultureInfo.InvariantCulture, $"flyto {eye.X:F1} {eye.Y:F1} {eye.Z:F1}"));
        PinView(eye, _viewAngles, null, 0f);
    }

    private void PinView(NVec3 eye, NVec3 angles, MapCameraPoint? camera, float dt)
    {
        _render?.SetViewedFirstPerson(0);
        _view.Spectating = false;
        _view.CameraMode = FirstPersonView.ChaseMode.None;
        var state = new FirstPersonView.ViewState
        {
            OriginQuake = eye - new NVec3(0f, 0f, PinEyeOfs),
            VelocityQuake = NVec3.Zero,
            ViewAnglesQuake = angles,
            EyeHeightZ = PinEyeOfs,
        };
        _view.UpdateView(_camera!, state, dt);
        // The view was composed with the camera's own field of view, not the player's.
        if (camera is not null)
            _camera!.Fov = FirstPersonView.ComputeVerticalFov(camera.EffectiveFov, 1f);
    }

    private void FindLobbyActors()
    {
        _lobbyActors.Clear();
        foreach (int id in _client!.RemoteIdKeys)
        {
            if (!_client.TryGetRemoteState(id, out NetEntityState s) || s.Kind != NetEntityKind.Player
                || (s.Flags & NetEntityFlags.Dead) != 0 || s.Alpha != 0)   // a cloaked player is not pointed out
                continue;
            if (!_client.SampleRemote(id, _client.PlayerRenderTime, out NVec3 at, out _)) at = s.Origin;
            _lobbyActors.Add(new LobbyActor(at + new NVec3(0f, 0f, 16f), s.Velocity));
        }
    }

    private static bool LobbySees(NVec3 from, NVec3 to)
    {
        if (Api.Services is null) return true;
        TraceResult hit = Api.Trace.Trace(from, NVec3.Zero, NVec3.Zero, to, MoveFilter.WorldOnly, null);
        return !hit.StartSolid && hit.Fraction >= 1f;
    }

    private void ShowLobbyFade(float black)
    {
        if (_lobbyFade is null)
        {
            if (black <= 0f) return;
            // Under the HUD and its menus, which stay readable while the view changes.
            var layer = new CanvasLayer { Name = "LobbyFade", Layer = 1 };
            _lobbyFade = new ColorRect { Color = Colors.Black, MouseFilter = Control.MouseFilterEnum.Ignore };
            _lobbyFade.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            layer.AddChild(_lobbyFade);
            AddChild(layer);
        }
        _lobbyFade.Visible = black > 0f;
        if (black > 0f) _lobbyFade.Color = new Color(0f, 0f, 0f, Mathf.SmoothStep(0f, 1f, black));
    }

    // ---- the map's cameras ----

    /// <summary>Read the map's camera file. A map without one is solved on another thread, which takes a second or
    /// so; until then the observer sees what they always did.</summary>
    private void FindMapCameras()
    {
        if (_mapCamerasOf != _map)
        {
            _mapCamerasCancel?.Cancel();
            _mapCamerasTask = null;
            _mapCameras = null;
            _lobbyCam.SetCameras(Array.Empty<MapCameraPoint>());
            if (_bsp is null && _vmapDoc is null) return;   // the world is not loaded yet
            _mapCamerasOf = _map;
            if (MapCameraCatalog.Load(_map, UserPaths.BaseDir, ReadShippedCameras) is { } saved)
                UseMapCameras(saved);
            else
                SolveMapCameras();
        }
        if (_mapCamerasTask is not { IsCompleted: true } task) return;
        _mapCamerasTask = null;
        if (task.IsCompletedSuccessfully)
        {
            UseMapCameras(task.Result);
            GD.Print($"[NetGame] '{_map}' has no camera file: found {task.Result.Cameras.Count} cameras from its geometry.");
        }
        else if (task.Exception is { } e)
            GD.PushWarning($"[NetGame] could not find cameras for '{_map}': {e.InnerException?.Message}");
    }

    private void UseMapCameras(MapCameraCatalog catalog)
    {
        _mapCameras = catalog;
        _lobbyCam.SetCameras(catalog.Cameras.ToArray());
    }

    private string? ReadShippedCameras(string path) =>
        ReadAtmosphereFile(path) is { } bytes ? Encoding.UTF8.GetString(bytes) : null;

    private void SolveMapCameras()
    {
        _mapCamerasCancel = new CancellationTokenSource();
        CancellationToken cancel = _mapCamerasCancel.Token;
        string map = _map;
        if (_bsp is { } bsp)
            _mapCamerasTask = Task.Run(() => MapCameraGenerator.Generate(MapSpace.FromBsp(map, bsp), null, cancel), cancel);
        else if (_vmapDoc is { } doc)
            _mapCamerasTask = Task.Run(() =>
            {
                CollisionWorld world = VmapCollisionBuilder.BuildStaticWorld(doc);
                var entities = VortexArena.Server.EntityDict.FromVmapDocument(doc)
                    .Select(e => (IReadOnlyDictionary<string, string>)e.Fields).ToList();
                return MapCameraGenerator.Generate(new MapSpace(map, entities, world, null, world.WorldMins, world.WorldMaxs), null, cancel);
            }, cancel);
    }

    private void StopMapCameras()
    {
        _mapCamerasCancel?.Cancel();
        _mapCamerasCancel = null;
        _mapCamerasTask = null;
        _mapCamerasOf = null;
        _viewSeen = false;
        EndLobbyCam();
    }

    // ---- console commands ----

    /// <summary><c>map_camera_save [label] [hero]</c>: write the view on screen into the player's camera file.</summary>
    internal string SaveMapCamera(IReadOnlyList<string> args)
    {
        if (_camera is null || _client is null || !_cameraReady) return "no match is running";
        if (MapCameraCatalog.FileFor(_map) is null) return $"'{_map}' cannot be a file name";
        FindMapCameras();
        if (_mapCameras is null && _mapCamerasTask is { } solving)
        {
            // Its cameras belong in the file too, so an author starts from them instead of from nothing.
            try { solving.Wait(TimeSpan.FromSeconds(10)); } catch (AggregateException) { }
            FindMapCameras();
        }
        var words = args.Skip(1).ToList();
        bool hero = words.Count > 0 && words[^1].Equals("hero", StringComparison.OrdinalIgnoreCase);
        if (hero) words.RemoveAt(words.Count - 1);
        string label = string.Join(' ', words);

        NVec3 eye = Coords.ToQuake(_camera.GlobalPosition), angles = _viewAngles;
        float? fov = null;
        if (_lobbyCam is { Active: true, Current: { } current })
        {
            // Not the drifting view but the camera it belongs to; without a label, that camera itself.
            (eye, angles, fov) = (current.Origin, current.Angles, current.Fov);
            if (label.Length == 0) label = current.Label;
        }
        MapCameraCatalog catalog = _mapCameras ?? new MapCameraCatalog(_map);
        MapCameraPoint saved = catalog.Save(label, eye, angles, fov, hero);
        string path;
        try { path = catalog.WriteTo(UserPaths.BaseDir); }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException) { return $"could not write the file: {e.Message}"; }
        UseMapCameras(catalog);
        return $"saved '{saved.Id}' at {Text(saved.Origin)} looking {Text(saved.Angles)}{(saved.IsHeroPreview ? ", the preview shot" : "")}: {path}";
    }

    /// <summary><c>map_camera_next [id]</c>: go to the next camera, or a named one.</summary>
    internal string NextMapCamera(IReadOnlyList<string> args)
    {
        if (!WantsLobbyCam) return "only while spectating nobody: use 'spectate' first";
        FindMapCameras();
        string wanted = MapCameraCatalog.Slug(string.Join(' ', args.Skip(1)));
        MapCameraPoint? camera = wanted.Length == 0 ? _lobbyCam.Following() : _lobbyCam.Cameras.FirstOrDefault(c => c.Id == wanted);
        if (camera is null)
            return _lobbyCam.Cameras.Count == 0 ? "this map has no cameras yet" : $"no camera '{wanted}': see map_camera_list";
        _flyFrom = null;
        _lobbyCam.Cut(camera, LobbySees);
        ShowLobbyFade(0f);
        return Describe(camera);
    }

    /// <summary><c>map_camera_list</c>.</summary>
    internal string ListMapCameras()
    {
        FindMapCameras();
        if (_mapCameras is not { } catalog)
            return _mapCamerasTask is null ? "this map has no cameras" : "still looking for good places, try again in a moment";
        var text = new StringBuilder($"{catalog.Cameras.Count} cameras on {catalog.Map}{(catalog.Generated ? " (generated)" : "")}:");
        foreach (MapCameraPoint c in catalog.Cameras) text.Append('\n').Append(Describe(c));
        return text.ToString();
    }

    private string Describe(MapCameraPoint c) =>
        $"{(c.Id == _lobbyCam.Current?.Id ? '>' : ' ')} {c.Id}  \"{c.Label}\"  at {Text(c.Origin)}  looking {Text(c.Angles)}  weight "
        + c.ActionWeight.ToString("0.##", CultureInfo.InvariantCulture)
        + (c.IsHeroPreview ? "  preview shot" : "") + (c.Tags.Count > 0 ? $"  [{string.Join(", ", c.Tags)}]" : "");

    private static string Text(NVec3 v) => string.Create(CultureInfo.InvariantCulture, $"{v.X:0.#} {v.Y:0.#} {v.Z:0.#}");
}
