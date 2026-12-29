using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.MapCameras;
using VortexArena.Common.Math;

namespace VortexArena.Engine.MapCameras;

/// <summary>A living player as the lobby camera sees them.</summary>
public readonly record struct LobbyActor(Vector3 Position, Vector3 Velocity);

/// <summary>
/// The view behind the join menu and between spectated players: one of the map's cameras, drifting slowly, changed for
/// another every so often through a short dip to black. The next camera is the one that shows the most action. The
/// owner asks for the pose once a frame; nothing here knows the engine.
/// </summary>
public sealed class LobbyCameraDirector
{
    public const float DefaultInterval = 14f;

    /// <summary>A shorter interval than this would be all fading.</summary>
    public const float MinInterval = 3f;

    /// <summary>Seconds to go black, and again to come back.</summary>
    public const float FadeTime = 0.45f;

    /// <summary>Seconds of the flight from a player who was watched to a camera nearby.</summary>
    public const float GlideTime = 1.4f;

    /// <summary>Such a flight is no longer than this.</summary>
    public const float GlideDistance = 1200f;

    /// <summary>How far the drift goes to each side. The solver leaves <see cref="MapCameraGenerator.Clearance"/>.</summary>
    public const float DriftSide = 20f, DriftHeight = 7f;

    private const float DriftPeriod = 40f, DriftHeightPeriod = 27f, DriftTurn = 2f;

    /// <summary>Beyond this a player is a dot.</summary>
    private const float SightRange = 4000f;

    private readonly Dictionary<string, float> _shown = new();   // camera id -> when it was last on
    private IReadOnlyList<MapCameraPoint> _cameras = Array.Empty<MapCameraPoint>();
    private (Vector3 Eye, Vector3 Angles)? _from;   // the view that is being left
    private MapCameraPoint? _next;
    private float _clock, _age, _drift, _glide = 1f, _side;

    public IReadOnlyList<MapCameraPoint> Cameras => _cameras;

    /// <summary>Seconds between changes; 0 keeps the camera.</summary>
    public float Interval { get; set; } = DefaultInterval;

    /// <summary>Whether the view is this director's to place.</summary>
    public bool Active { get; private set; }

    /// <summary>The player took over and flies. Lasts until they join, or watch somebody, and come back.</summary>
    public bool Released { get; private set; }

    public MapCameraPoint? Current { get; private set; }

    /// <summary>How black the picture is, 0 to 1.</summary>
    public float Fade { get; private set; }

    public Vector3 Eye { get; private set; }
    public Vector3 Angles { get; private set; }

    /// <summary>Another map, or the same one with a camera moved. The view stays on the camera it is on.</summary>
    public void SetCameras(IReadOnlyList<MapCameraPoint> cameras)
    {
        _cameras = cameras;
        _next = null;
        if (cameras.Count == 0) { Leave(); return; }
        string? id = Current?.Id;
        Current = null;
        foreach (MapCameraPoint camera in cameras)
            if (camera.Id == id) Current = camera;
        if (Active && Current is null) Show(cameras[0]);
    }

    /// <summary>
    /// Take the view. From <paramref name="from"/>, the view until now, the camera flies over when it is near and in
    /// sight, and otherwise goes there through black. Without one the picture comes up from black.
    /// </summary>
    public void Enter((Vector3 Eye, Vector3 Angles)? from, IReadOnlyList<LobbyActor> actors,
        Func<Vector3, Vector3, bool> sees, float aspect)
    {
        if (Active || Released || Pick(actors, sees, aspect) is not { } first) return;
        Active = true;
        if (from is { } view)
        {
            _from = view;
            Fade = 0f;
            if (Vector3.Distance(view.Eye, first.Origin) < GlideDistance && sees(view.Eye, first.Origin))
            {
                Show(first, sees);
                _glide = 0f;
            }
            else _next = first;
        }
        else
        {
            Show(first, sees);
            Fade = 1f;
        }
        Place();
    }

    /// <summary>The player joined, or watches somebody. The next <see cref="Enter"/> works again.</summary>
    public void Leave()
    {
        Active = Released = false;
        Current = _next = null;
        _from = null;
        Fade = 0f;
        _glide = 1f;
    }

    /// <summary>The player pressed a movement key: the view is theirs from here on.</summary>
    public void Release()
    {
        if (!Active) return;
        Leave();
        Released = true;
    }

    /// <summary>Cut to a camera at once, for an author going through them. Also takes a flying player back.</summary>
    public void Cut(MapCameraPoint camera, Func<Vector3, Vector3, bool>? sees = null)
    {
        Released = false;
        Active = true;
        _from = null;
        _glide = 1f;
        Fade = 0f;
        Show(camera, sees);
        Place();
    }

    /// <summary>The camera after the current one in the list's own order.</summary>
    public MapCameraPoint? Following()
    {
        if (_cameras.Count == 0) return null;
        int at = -1;
        for (int i = 0; i < _cameras.Count; i++)
            if (_cameras[i].Id == Current?.Id) at = i;
        return _cameras[(at + 1) % _cameras.Count];
    }

    public void Update(float dt, IReadOnlyList<LobbyActor> actors, Func<Vector3, Vector3, bool> sees, float aspect)
    {
        if (!Active || !(dt > 0f)) return;
        _clock += dt;
        _drift += dt;
        if (_next is { } next)
        {
            Fade += dt / FadeTime;
            if (Fade >= 1f)
            {
                Fade = 1f;
                _from = null;
                Show(next, sees);
            }
        }
        else
        {
            Fade = MathF.Max(0f, Fade - dt / FadeTime);
            _age += dt;
            if (_glide < 1f)
            {
                _glide = MathF.Min(1f, _glide + dt / GlideTime);
                if (_glide >= 1f) _from = null;
            }
            if (Interval > 0f && _cameras.Count > 1 && _age >= MathF.Max(Interval, MinInterval) - FadeTime)
            {
                _next = Pick(actors, sees, aspect);
                _age = 0f;
            }
        }
        if (Current is { } c) _shown[c.Id] = _clock;
        Place();
    }

    /// <summary>
    /// How good a view is right now. Every living player who can be seen in it counts, more so near the middle, not
    /// far off, on the move, and close to another one, which is what a fight looks like. The camera's own weight only
    /// decides when there is nobody.
    /// </summary>
    public static float ScoreViewpoint(MapCameraPoint camera, IReadOnlyList<LobbyActor> actors,
        Func<Vector3, Vector3, bool> sees, float aspect)
    {
        float score = 0.2f * MathF.Min(camera.ActionWeight, 3f);
        if (actors.Count == 0) return score;
        QMath.AngleVectors(camera.Angles, out Vector3 forward, out Vector3 right, out Vector3 up);
        Vector2 half = camera.HalfExtents(aspect);
        foreach (LobbyActor actor in actors)
        {
            Vector3 to = actor.Position - camera.Origin;
            float depth = Vector3.Dot(to, forward);
            if (depth < 32f || depth > SightRange) continue;
            float x = MathF.Abs(Vector3.Dot(to, right)) / (depth * half.X), y = MathF.Abs(Vector3.Dot(to, up)) / (depth * half.Y);
            if (x > 1f || y > 1f || !sees(camera.Origin, actor.Position)) continue;

            float heat = 1f + 0.5f * MathF.Min(1f, actor.Velocity.Length() / 400f);
            foreach (LobbyActor other in actors)
                if (other != actor && Vector3.DistanceSquared(other.Position, actor.Position) < 700f * 700f)
                {
                    heat += 0.75f;
                    break;
                }
            float near = 1f - 0.7f * MathF.Max(0f, (depth - 900f) / (SightRange - 900f));
            score += heat * near * (1f - 0.4f * MathF.Max(x, y));
        }
        return score;
    }

    /// <summary>The best camera other than the current one. One not shown for a while gets a bonus, so that an empty
    /// map is shown from all sides in turn, and the first one of all is by preference that of the loading picture.</summary>
    private MapCameraPoint? Pick(IReadOnlyList<LobbyActor> actors, Func<Vector3, Vector3, bool> sees, float aspect)
    {
        MapCameraPoint? best = null;
        float top = float.NegativeInfinity;
        float round = MathF.Max(Interval, MinInterval) * MathF.Max(1, _cameras.Count - 1);
        foreach (MapCameraPoint camera in _cameras)
        {
            if (_cameras.Count > 1 && camera.Id == Current?.Id) continue;
            float score = ScoreViewpoint(camera, actors, sees, aspect);
            score += _shown.TryGetValue(camera.Id, out float last) ? 0.8f * MathF.Min(1f, (_clock - last) / round) : 0.8f;
            if (_shown.Count == 0 && camera.IsHeroPreview) score += 0.5f;
            if (score <= top) continue;
            top = score;
            best = camera;
        }
        return best;
    }

    private void Show(MapCameraPoint camera, Func<Vector3, Vector3, bool>? sees = null)
    {
        Current = camera;
        _next = null;
        _age = _drift = 0f;
        _shown[camera.Id] = _clock;
        // A camera saved by hand may stand against a wall: that one only turns.
        QMath.AngleVectors(camera.Angles, out _, out Vector3 right, out Vector3 up);
        Vector3 side = right * (DriftSide + 8f), rise = up * (DriftHeight + 8f);
        _side = sees is null || sees(camera.Origin, camera.Origin + side + rise) && sees(camera.Origin, camera.Origin - side + rise)
            && sees(camera.Origin, camera.Origin + side - rise) && sees(camera.Origin, camera.Origin - side - rise) ? 1f : 0f;
    }

    private void Place()
    {
        if (_from is { } held && _next is not null)
        {
            (Eye, Angles) = held;
            return;
        }
        if (Current is not { } camera) return;
        QMath.AngleVectors(camera.Angles, out _, out Vector3 right, out Vector3 up);
        float swing = MathF.Sin(_drift * (MathF.Tau / DriftPeriod));
        Vector3 eye = camera.Origin + _side * (right * (DriftSide * swing) + up * (DriftHeight * MathF.Sin(_drift * (MathF.Tau / DriftHeightPeriod))));
        // Turning against the movement circles whatever is in the middle of the picture.
        Vector3 angles = camera.Angles + new Vector3(0f, DriftTurn * swing, 0f);
        if (_from is { } start && _glide < 1f)
        {
            float t = _glide * _glide * (3f - 2f * _glide);
            eye = Vector3.Lerp(start.Eye, eye, t);
            angles = start.Angles + t * new Vector3(Turn(angles.X - start.Angles.X), Turn(angles.Y - start.Angles.Y), Turn(angles.Z - start.Angles.Z));
        }
        (Eye, Angles) = (eye, angles);

        static float Turn(float degrees) => MathF.IEEERemainder(degrees, 360f);
    }
}
