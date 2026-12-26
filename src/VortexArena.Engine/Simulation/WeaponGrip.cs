using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;

namespace VortexArena.Engine.Simulation;

/// <summary>Contact points in the exterior weapon mesh's local space (forward, left, up).
/// Rear is the outside of the handle under the middle knuckles. Front is the underside of
/// the fore-end. Width controls how tightly the support fingers can wrap around it.</summary>
internal readonly record struct WeaponGrip(Vector3 Rear, Vector3 Front, float Width, bool Trigger = true)
{
    public static WeaponGrip For(Entity e, float scale = 1f)
    {
        int id = e.DisplayWeaponId;
        WeaponGrip grip = (uint)id < Weapons.Count ? ForModel(Weapons.ById(id).WorldModel) : default;
        return grip with { Rear = grip.Rear * scale, Front = grip.Front * scale, Width = grip.Width * scale };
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
