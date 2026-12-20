using System.Numerics;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Height-difference reachability tier for the editor reach overlay (backlog H10, overhaul plan §9).
/// </summary>
public enum ReachClass
{
    /// <summary>Walkable without jumping (flat or up to <see cref="EditorScaleAidsModel.StepHeight"/>).</summary>
    Step,

    /// <summary>Reachable with a standing jump (up to <see cref="EditorScaleAidsModel.JumpHeight"/>).</summary>
    Jump,

    /// <summary>Requires a crouch-jump or a ramp/stairs (up to <see cref="EditorScaleAidsModel.CrouchJumpHeight"/>).</summary>
    CrouchJumpOrRamp,

    /// <summary>Too tall to reach on foot from the reference floor height.</summary>
    Unreachable,
}

/// <summary>
/// Godot-free scale &amp; reachability constants matching Xonotic's real player physics
/// (<c>MovementParameters.Defaults</c> and <c>PlayerPhysics</c>) for the H10 player-size ghost and
/// reachability overlay (overhaul plan §9).
/// </summary>
public static class EditorScaleAidsModel
{
    /// <summary>Standing player hull mins (<c>sv_player_mins = '-16 -16 -24'</c>).</summary>
    public static readonly Vector3 PlayerHullMins = new(-16f, -16f, -24f);

    /// <summary>Standing player hull maxs (<c>sv_player_maxs = '16 16 45'</c>).</summary>
    public static readonly Vector3 PlayerHullMaxs = new(16f, 16f, 45f);

    /// <summary>Crouched player hull mins (<c>sv_player_crouch_mins = '-16 -16 -24'</c>).</summary>
    public static readonly Vector3 CrouchHullMins = new(-16f, -16f, -24f);

    /// <summary>Crouched player hull maxs (<c>sv_player_crouch_maxs = '16 16 25'</c>).</summary>
    public static readonly Vector3 CrouchHullMaxs = new(16f, 16f, 25f);

    /// <summary>Standing/crouched player hull XY width in Quake units (<c>32u</c>).</summary>
    public const float PlayerWidth = 32f;

    /// <summary>Total standing player height from feet (<c>-24</c>) to crown (<c>+45</c>): <c>69u</c>.</summary>
    public const float StandingHeight = 69f;

    /// <summary>Total crouched player height from feet (<c>-24</c>) to crown (<c>+25</c>): <c>49u</c>.</summary>
    public const float CrouchHeight = 49f;

    /// <summary>Standing eye Z offset relative to entity origin (<c>PlayerPhysics.StandViewOfs.Z = 35u</c>).</summary>
    public const float EyeOffsetFromOrigin = 35f;

    /// <summary>Standing eye height measured upward from the player's feet (<c>35 - (-24) = 59u</c>).</summary>
    public const float EyeHeightFromFeet = 59f;

    /// <summary>Crouched eye height measured upward from the player's feet (<c>20 - (-24) = 44u</c>).</summary>
    public const float CrouchEyeHeightFromFeet = 44f;

    /// <summary>Distance from entity origin down to the player's feet (<c>24u</c>).</summary>
    public const float FeetOffsetFromOrigin = 24f;

    /// <summary>Maximum height a player walks up without jumping (<c>sv_stepheight = 31u</c> in stock Xonotic).</summary>
    public const float StepHeight = 31f;

    /// <summary>Maximum reliable standing jump height (<c>v² / 2g = 260² / 1600 ≈ 42.25u → 42u</c>).</summary>
    public const float JumpHeight = 42f;

    /// <summary>Maximum crouch-jump clearance height (<c>58u</c>); ledges above this need a ramp, stairs, or jump pad.</summary>
    public const float CrouchJumpHeight = 58f;

    /// <summary>
    /// Classify a vertical rise <paramref name="dz"/> (target ledge Z minus reference standing floor Z)
    /// into its <see cref="ReachClass"/>.
    /// </summary>
    public static ReachClass ClassifyHeightDelta(float dz)
    {
        if (!float.IsFinite(dz))
            return ReachClass.Unreachable;

        if (dz <= StepHeight)
            return ReachClass.Step;

        if (dz <= JumpHeight)
            return ReachClass.Jump;

        if (dz <= CrouchJumpHeight)
            return ReachClass.CrouchJumpOrRamp;

        return ReachClass.Unreachable;
    }

    /// <summary>Plain-English label for a <see cref="ReachClass"/>.</summary>
    public static string ReachLabel(ReachClass reachClass) => reachClass switch
    {
        ReachClass.Step => "Step",
        ReachClass.Jump => "Jump",
        ReachClass.CrouchJumpOrRamp => "Crouch-jump / Ramp",
        _ => "Unreachable",
    };

    /// <summary>
    /// Compute the world-space standing player AABB and eye-level Z for a ghost whose feet rest on
    /// <paramref name="floorPoint"/>.
    /// </summary>
    public static void ComputePlayerHullAtFloor(
        Vector3 floorPoint,
        out Vector3 mins,
        out Vector3 maxs,
        out float eyeZ)
    {
        mins = new Vector3(
            floorPoint.X + PlayerHullMins.X,
            floorPoint.Y + PlayerHullMins.Y,
            floorPoint.Z);
        maxs = new Vector3(
            floorPoint.X + PlayerHullMaxs.X,
            floorPoint.Y + PlayerHullMaxs.Y,
            floorPoint.Z + StandingHeight);
        eyeZ = floorPoint.Z + EyeHeightFromFeet;
    }
}
