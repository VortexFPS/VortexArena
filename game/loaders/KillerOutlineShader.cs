using Godot;
using VortexArena.Formats.Materials;

namespace VortexArena.Game.Loaders;

/// <summary>The two shaders of <see cref="KillerOutlineShaderGen"/>, each compiled once.</summary>
public static class KillerOutlineShader
{
    private static Shader? s_wash, s_line;

    public static Shader For(bool line)
    {
        ref Shader? slot = ref line ? ref s_line : ref s_wash;
        if (slot is null || !GodotObject.IsInstanceValid(slot))
            slot = new Shader { Code = KillerOutlineShaderGen.Code(line) };
        return slot;
    }
}
