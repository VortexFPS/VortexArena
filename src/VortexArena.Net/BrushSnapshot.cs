using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Formats.Bsp;

namespace VortexArena.Net;

/// <summary>Ownership of inline BSP geometry in a native match. Model 0 is the world.
/// Camera/warpzone faces, effects and unknown legacy classes keep their existing map paths.</summary>
public static class BrushSnapshot
{
    public static HashSet<int> EntityModels(BspData bsp)
    {
        var models = new HashSet<int>();
        foreach (var fields in bsp.Entities)
        {
            if (!fields.TryGetValue("classname", out string? name) || !UsesPose(name)
                || !fields.TryGetValue("model", out string? model) || !model.StartsWith('*')
                || !int.TryParse(model.AsSpan(1), out int index) || index <= 0 || index >= bsp.Models.Length)
                continue;
            models.Add(index);
        }
        return models;
    }

    private static bool UsesPose(string name) => name is
        "func_door" or "func_door_rotating" or "func_door_secret" or "func_plat" or "func_button"
        or "func_train" or "func_rotating" or "func_bobbing" or "func_pendulum" or "func_conveyor"
        or "func_fourier" or "func_vectormamamam" or "func_breakable" or "misc_breakablemodel"
        or "func_assault_destructible" or "func_assault_wall" || CanDrawNonSolid(name);

    // Non-solid doors and decorative walls are still visible. Broken/destructible brushes and
    // disabled antiwalls disappear from the snapshot until restored. DoorSetup renames func_door.
    private static bool CanDrawNonSolid(string name) => name is
        "door" or "func_wall" or "func_static" or "func_clientwall" or "func_illusionary"
        or "func_clientillusionary" or "misc_gamemodel" or "misc_clientmodel" or "misc_models";

    public static bool TryCreate(int id, Entity entity, out NetEntityState state)
    {
        state = default;
        if (entity.IsFreed || string.IsNullOrEmpty(entity.Model) || entity.Model[0] != '*')
            return false;

        bool solid = entity.Solid == Solid.Bsp;
        float alpha = entity.AlphaKey != 0f ? entity.AlphaKey : entity.Alpha;
        bool hidden = entity.Inactive || alpha < 0;
        if (!solid && (hidden || !CanDrawNonSolid(entity.ClassName)))
            return false;

        state = NetEntityState.Empty(id);
        state.Kind = solid ? NetEntityKind.BrushCollider : NetEntityKind.BrushModel;
        state.Model = entity.Model;
        (state.Origin, state.Angles) = Follow.RenderPose(entity);
        state.Scale = NetEntityState.EncodeScale(entity.ScaleFactor);
        state.Alpha = hidden ? 255 : alpha is > 0 and < 1 ? Math.Clamp((int)MathF.Round(alpha * 255f), 1, 254) : 0;
        return true;
    }
}
