// Action camera (T79) — the tunables, and the cl_actioncam_* cvars that carry them.
//
// Design note. The director reads one immutable ActionCamSettings per evaluation (the game builds it from the
// cvars each frame through a provider, as FollowDirector reads cl_camera_follow_grace), so a cvar change takes
// effect on the next frame and a test can pin every value. The cvar table lives here, Godot-free, so the native
// client (NetGame.Camera) and the legacy .dem host (LegacyGame.Replay) register and read the same names with the
// same defaults and help text. Sanitized() is the only place a value is range-checked: a NaN or a negative from a
// config must never put the camera inside a wall or stop it cutting.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace VortexArena.Net.Camera;

/// <summary>[T79] The action camera's tunables (Quake units and seconds). Immutable; compare by value.</summary>
public sealed record ActionCamSettings
{
    /// <summary>The defaults the cvars ship with.</summary>
    public static readonly ActionCamSettings Default = new();

    /// <summary>The distance from the player's eye a shot prefers (<c>cl_actioncam_distance</c>).</summary>
    public float PreferredDistance { get; init; } = 256f;

    /// <summary>Closer than this to the eye is never a shot (<c>cl_actioncam_min_distance</c>).</summary>
    public float MinDistance { get; init; } = 96f;

    /// <summary>Farther than this the shot is re-framed, and no anchor is placed beyond it (<c>cl_actioncam_max_distance</c>).</summary>
    public float MaxDistance { get; init; } = 768f;

    /// <summary>The height above the eye a shot prefers (<c>cl_actioncam_height</c>).</summary>
    public float PreferredHeight { get; init; } = 64f;

    /// <summary>A shot lasts at least this long before a room change or a better framing may cut it — an occluded
    /// or teleported subject still cuts at once (<c>cl_actioncam_min_shot</c>).</summary>
    public float MinShotSeconds { get; init; } = 1.5f;

    /// <summary>The player must be in a new room this long before the camera follows (doorway hysteresis,
    /// <c>cl_actioncam_room_dwell</c>).</summary>
    public float RoomDwellSeconds { get; init; } = 0.4f;

    /// <summary>The camera's line of sight to the player may be blocked this long before it is re-placed
    /// (<c>cl_actioncam_occlusion</c>).</summary>
    public float OcclusionSeconds { get; init; } = 0.3f;

    /// <summary>After this long the shot is re-scored (it is kept when it is still good); 0 = never
    /// (<c>cl_actioncam_max_shot</c>).</summary>
    public float MaxShotSeconds { get; init; } = 12f;

    /// <summary>Natural frequency (1/s) of the critically-damped look; higher follows tighter
    /// (<c>cl_actioncam_look_rate</c>).</summary>
    public float LookRate { get; init; } = 5f;

    /// <summary>How far toward what the player looks at the camera aims: 0 = at the player, 1 = at the aim point
    /// (<c>cl_actioncam_aim_bias</c>).</summary>
    public float AimBias { get; init; } = 0.35f;

    /// <summary>The shot's fov (the <c>fov</c> cvar unit); 0 = the viewer's own (<c>cl_actioncam_fov</c>).</summary>
    public float Fov { get; init; }

    /// <summary>Every value clamped into a range the director can use; NaN reads as the default.</summary>
    public ActionCamSettings Sanitized()
    {
        float min = Pick(MinDistance, Default.MinDistance, 32f, 1024f);
        float max = Math.Max(Pick(MaxDistance, Default.MaxDistance, 128f, 4096f), min + 64f);
        return new ActionCamSettings
        {
            MinDistance = min,
            MaxDistance = max,
            PreferredDistance = Math.Clamp(Pick(PreferredDistance, Default.PreferredDistance, 32f, 4096f), min, max),
            PreferredHeight = Pick(PreferredHeight, Default.PreferredHeight, -256f, 512f),
            MinShotSeconds = Pick(MinShotSeconds, Default.MinShotSeconds, 0f, 30f),
            RoomDwellSeconds = Pick(RoomDwellSeconds, Default.RoomDwellSeconds, 0f, 5f),
            OcclusionSeconds = Pick(OcclusionSeconds, Default.OcclusionSeconds, 0f, 5f),
            MaxShotSeconds = Pick(MaxShotSeconds, Default.MaxShotSeconds, 0f, 600f),
            LookRate = Pick(LookRate, Default.LookRate, 0.5f, 50f),
            AimBias = Pick(AimBias, Default.AimBias, 0f, 1f),
            Fov = Fov > 0f ? Pick(Fov, 0f, 10f, 170f) : 0f,
        };
    }

    private static float Pick(float v, float fallback, float lo, float hi)
        => float.IsFinite(v) ? Math.Clamp(v, lo, hi) : fallback;

    /// <summary>One <c>cl_actioncam_*</c> cvar: its name, default (invariant text) and help string.</summary>
    public readonly record struct CvarInfo(string Name, string DefaultValue, string Help);

    /// <summary>Every <c>cl_actioncam_*</c> cvar, for registration. Client-side; the hosts register them SAVED
    /// (<c>CvarFlags.Save</c>), so tuning persists in config.cfg like the other camera preferences.</summary>
    public static IReadOnlyList<CvarInfo> Cvars { get; } = new CvarInfo[]
    {
        new("cl_actioncam_distance", F(Default.PreferredDistance), "action camera: preferred distance from the followed player's eye (qu)"),
        new("cl_actioncam_min_distance", F(Default.MinDistance), "action camera: never closer to the player than this (qu)"),
        new("cl_actioncam_max_distance", F(Default.MaxDistance), "action camera: re-frame when the player gets farther than this (qu)"),
        new("cl_actioncam_height", F(Default.PreferredHeight), "action camera: preferred height above the player's eye (qu)"),
        new("cl_actioncam_min_shot", F(Default.MinShotSeconds), "action camera: shortest shot before a room change may cut (s); occlusion cuts sooner"),
        new("cl_actioncam_room_dwell", F(Default.RoomDwellSeconds), "action camera: seconds in a new room before the camera follows (doorway hysteresis)"),
        new("cl_actioncam_occlusion", F(Default.OcclusionSeconds), "action camera: seconds the player may be hidden before the camera is re-placed"),
        new("cl_actioncam_max_shot", F(Default.MaxShotSeconds), "action camera: re-score the shot after this many seconds (kept if still good); 0 = never"),
        new("cl_actioncam_look_rate", F(Default.LookRate), "action camera: how tightly the critically-damped look tracks (1/s)"),
        new("cl_actioncam_aim_bias", F(Default.AimBias), "action camera: 0 = aim at the player, 1 = at what they look at"),
        new("cl_actioncam_fov", F(Default.Fov), "action camera: field of view (fov cvar unit); 0 = your own fov"),
    };

    /// <summary>
    /// Settings from the cvars, through <paramref name="read"/> (a cvar's value, or null when it is not
    /// registered — that value keeps its default). Sanitized.
    /// </summary>
    public static ActionCamSettings FromCvars(Func<string, float?> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        float V(string name, float fallback) => read(name) ?? fallback;
        ActionCamSettings d = Default;
        return new ActionCamSettings
        {
            PreferredDistance = V("cl_actioncam_distance", d.PreferredDistance),
            MinDistance = V("cl_actioncam_min_distance", d.MinDistance),
            MaxDistance = V("cl_actioncam_max_distance", d.MaxDistance),
            PreferredHeight = V("cl_actioncam_height", d.PreferredHeight),
            MinShotSeconds = V("cl_actioncam_min_shot", d.MinShotSeconds),
            RoomDwellSeconds = V("cl_actioncam_room_dwell", d.RoomDwellSeconds),
            OcclusionSeconds = V("cl_actioncam_occlusion", d.OcclusionSeconds),
            MaxShotSeconds = V("cl_actioncam_max_shot", d.MaxShotSeconds),
            LookRate = V("cl_actioncam_look_rate", d.LookRate),
            AimBias = V("cl_actioncam_aim_bias", d.AimBias),
            Fov = V("cl_actioncam_fov", d.Fov),
        }.Sanitized();
    }

    private static string F(float v) => v.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// [T79] Settings from the cvars, rebuilt only when a value changed: a host reads it every frame (eleven cvar reads,
/// no allocation in the steady state), and the director then sees the SAME instance frame after frame, which is
/// what its time-pure memo compares.
/// </summary>
public sealed class ActionCamSettingsCache
{
    private readonly float?[] _last = new float?[ActionCamSettings.Cvars.Count];
    private ActionCamSettings? _settings;

    /// <summary>The current settings; <paramref name="read"/> as for <see cref="ActionCamSettings.FromCvars"/>.</summary>
    public ActionCamSettings Get(Func<string, float?> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        bool changed = _settings is null;
        IReadOnlyList<ActionCamSettings.CvarInfo> cvars = ActionCamSettings.Cvars;
        for (int i = 0; i < cvars.Count; i++)
        {
            float? v = read(cvars[i].Name);
            // NaN never equals itself: compare the bits so a NaN cvar does not rebuild every frame.
            if (v.HasValue != _last[i].HasValue
                || (v.HasValue && BitConverter.SingleToInt32Bits(v.Value) != BitConverter.SingleToInt32Bits(_last[i]!.Value)))
            {
                _last[i] = v;
                changed = true;
            }
        }
        if (changed)
            _settings = ActionCamSettings.FromCvars(read);
        return _settings!;
    }
}
