using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;

namespace VortexArena.Engine.Simulation;

/// <summary>Contact points in the exterior weapon mesh's local space (forward, left, up).
/// Rear is the outside of the handle under the middle knuckles. Front is the underside of
/// the fore-end. Width controls how tightly the support fingers can wrap around it.
/// Hands with five fingers use Grasp instead, where every joint has been fitted to the mesh.</summary>
internal readonly record struct WeaponGrip(Vector3 Rear, Vector3 Front, float Width, bool Trigger = true)
{
    public WeaponGrasp? Grasp { get; private init; }
    /// <summary>Size of the weapon in the hands. The contact points above include it, the grasp does not.</summary>
    public float Scale { get; private init; } = 1f;

    public static WeaponGrip For(Entity e, float scale = 1f)
    {
        int id = e.DisplayWeaponId;
        if ((uint)id >= Weapons.Count) return default;
        string? model = Weapons.ById(id).WorldModel;
        WeaponGrip grip = ForModel(model);
        return grip with
        {
            Rear = grip.Rear * scale, Front = grip.Front * scale, Width = grip.Width * scale, Scale = scale,
            Grasp = WeaponGrasp.For(model)
        };
    }

    // Match the exterior mesh independently of registry order. The Tuba
    // uses a cupped hand with no trigger pull.
    private static WeaponGrip ForModel(string? model) => model switch
    {
        "v_arc.md3"          => new(new(-1.5f, 0.2f, 1), new(5, 1, -3.1f), 1.7f),
        "v_campingrifle.md3" => new(new(1, -0.45f, -1), new(8, 0, 0), 1.4f),
        "v_crylink.md3"      => new(new(0, -1.3f, 1), new(6, 0, -2.1f), 3.6f),
        "v_electro.md3"      => new(new(2, -1, 0), new(8, 0, -2.8f), 4),
        "v_fireball.md3"     => new(new(2, -0.9f, 0), new(8, 0, 0), 4),
        "v_gl.md3"           => new(new(0, -0.8f, 0), new(5, 0.2f, -2.7f), 1.2f),
        "v_hagar.md3"        => new(new(1, -1.4f, 0), new(7, 0, -1.2f), 2),
        "v_hlac.md3"         => new(new(3, -0.6f, -4), new(9, 0, -2.4f), 2.5f),
        "v_hookgun.md3"      => new(new(4.7f, 0, -1), new(10, 0.45f, 1.5f), 1.2f),
        "v_laser.md3"        => new(new(1.5f, -0.1f, 0), new(8, 1, -2.8f), 1.9f),
        "v_minelayer.md3"    => new(new(1, -1.1f, 0), new(6, 0, -4.4f), 3),
        "v_minstanex.md3"    => new(new(0, -0.6f, -1), new(7, 0, -0.4f), 1.5f),
        "v_nex.md3"          => new(new(1.5f, -0.7f, -0.5f), new(7, 0, -0.3f), 1.7f),
        "v_ok_hmg.md3"       => new(new(1.5f, -1.1f, -2), new(9, 0, -0.3f), 2.5f),
        "v_ok_mg.md3"        => new(new(3, 1.2f, -1), new(9, 2.1f, -2.4f), 1.4f),
        "v_ok_rl.md3"        => new(new(3, 1.2f, 0), new(9, 2.3f, 3.1f), 4),
        "v_ok_shotgun.md3"   => new(new(3, 0.9f, -3), new(10, 1.9f, -0.6f), 2),
        "v_ok_sniper.md3"    => new(new(3, 1, -3), new(10, 2.1f, -3.6f), 1.7f),
        "v_porto.md3"        => new(new(3.5f, -0.55f, -1), new(10, 0, 0), 3.5f),
        "v_rl.md3"           => new(new(0, -0.85f, -1), new(6, 0, -0.1f), 1.5f),
        "v_seeker.md3"       => new(new(3, -0.8f, 0), new(7, 0, -5.8f), 2),
        "v_shotgun.md3"      => new(new(2, -0.15f, -2), new(8.5f, 0.9f, -0.8f), 1.5f),
        "v_uzi.md3"          => new(new(1, -0.1f, -1.5f), new(8.1f, 0.55f, -5.7f), 1.2f),
        "v_tuba.md3"         => new(new(4, -0.3f, -5), new(5, 3, -8), 3, false),
        _ => default
    };
}

/// <summary>Both hands closed round one weapon. The table is computed offline, see WeaponGrasp.g.cs.</summary>
/// <param name="press">The index finger's four angles while it pulls the trigger; null if there is none.</param>
internal sealed partial class WeaponGrasp(HandGrasp right, HandGrasp left, float[]? press)
{
    public HandGrasp Right => right;
    public HandGrasp Left => left;
    public float[]? Press => press;

    public static WeaponGrasp? For(string? model) => model != null && All.TryGetValue(model, out var g) ? g : null;
    public static IReadOnlyDictionary<string, WeaponGrasp> Table => All;
}

/// <summary>One hand on a weapon, in terms that suit a hand of any size: the middle of the knuckles in weapon
/// space, the ways from the wrist to them and from the little finger to the index finger, and angles in degrees.
/// Fingers from the index finger on have a splay and three bends, each added to the one before. The thumb has
/// the turn of its first bone as a rotation vector and two bends.</summary>
internal sealed record HandGrasp(Vector3 Knuckles, Vector3 Ahead, Vector3 Across, float[] Angles);
