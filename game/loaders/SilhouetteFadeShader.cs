using Godot;
using VortexArena.Formats.Materials;

namespace VortexArena.Game.Loaders;

/// <summary>The shaders of <see cref="SilhouetteFadeShaderGen"/>, each compiled once.</summary>
public static class SilhouetteFadeShader
{
    private static readonly Shader?[] s_shaders = new Shader?[6];

    public static Shader For(SilhouetteFadeShaderGen.Cull cull, bool cutout)
    {
        ref Shader? slot = ref s_shaders[(int)cull * 2 + (cutout ? 1 : 0)];
        if (slot is null || !GodotObject.IsInstanceValid(slot))
            slot = new Shader { Code = SilhouetteFadeShaderGen.Code(cull, cutout) };
        return slot;
    }
}
