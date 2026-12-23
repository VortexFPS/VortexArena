using System;
using Godot;

namespace VortexArena.Game.Loaders;

/// <summary>
/// The only way this project hands a Godot array or dictionary to a mesh, layered-texture or rendering-device upload.
/// </summary>
/// <remarks>
/// <para>The generated C# binding passes the engine a collection's native handle without taking a reference
/// and without keeping the managed wrapper reachable. In optimised code a local array is therefore already
/// dead when the native call starts, so a garbage collection during the call (from any thread) may finalize
/// it, which frees the native array the engine is reading. The result is an access violation in
/// <c>NativeCalls.godot_icall_5_179</c>, or a <c>p_arrays.size() != ARRAY_MAX</c> error and a missing
/// surface, which leaves every later surface of that mesh with its neighbour's material.</para>
/// <para>Arguments left <c>null</c> have the same problem: the binding fills each one with a new, equally
/// unreferenced collection. So these methods pass retained empty ones. Keeping only <c>arrays</c> alive still logged freed-array errors under stress.</para>
/// <para>The mesh crash was reproduced with a small release-export stress program. The image-array methods
/// have the same binding shape and are guarded as a precaution; they did not fail in the same stress.</para>
/// <para>It never happens with the Debug GodotSharp the editor loads, where a local lives to the end of its
/// method: reproduce it in a release export only. <c>EngineCollectionLifetimeTests</c> rejects direct
/// calls.</para>
/// </remarks>
internal static class EngineCollections
{
    private static readonly Godot.Collections.Array<Godot.Collections.Array> NoBlendShapes = new();
    private static readonly Godot.Collections.Dictionary NoLods = new();

    /// <summary><see cref="ArrayMesh.AddSurfaceFromArrays"/>, with <paramref name="arrays"/> kept alive until
    /// the engine returns.</summary>
    public static void AddSurfaceKept(this ArrayMesh mesh, Mesh.PrimitiveType primitive,
        Godot.Collections.Array arrays, Mesh.ArrayFormat flags = 0)
    {
        mesh.AddSurfaceFromArrays(primitive, arrays, NoBlendShapes, NoLods, flags);
        GC.KeepAlive(arrays);
    }

    /// <summary><see cref="ImageTextureLayered.CreateFromImages"/>, with <paramref name="images"/> kept alive
    /// until the engine returns.</summary>
    public static Error CreateFromImagesKept(this ImageTextureLayered texture, Godot.Collections.Array<Image> images)
    {
        Error result = texture.CreateFromImages(images);
        GC.KeepAlive(images);
        return result;
    }

    /// <summary><see cref="ImageTexture3D.Create"/>, with <paramref name="slices"/> kept alive until the engine
    /// returns.</summary>
    public static Error CreateKept(this ImageTexture3D texture, Image.Format format, int width, int height, int depth,
        bool useMipmaps, Godot.Collections.Array<Image> slices)
    {
        Error result = texture.Create(format, width, height, depth, useMipmaps, slices);
        GC.KeepAlive(slices);
        return result;
    }

    private static readonly Godot.Collections.Array<byte[]> NoData = new();

    /// <summary><see cref="RenderingDevice.TextureCreate"/>, with the bytes in <paramref name="data"/> kept alive
    /// until the engine returns. Null makes an empty texture.</summary>
    public static Rid TextureCreateKept(this RenderingDevice device, RDTextureFormat format, RDTextureView view, byte[]? data = null)
    {
        Godot.Collections.Array<byte[]> layers = data is null ? NoData : [data];
        Rid result = device.TextureCreate(format, view, layers);
        GC.KeepAlive(layers);
        return result;
    }

    /// <summary><see cref="RenderingDevice.UniformSetCreate"/>, with <paramref name="uniforms"/> kept alive until
    /// the engine returns.</summary>
    public static Rid UniformSetCreateKept(this RenderingDevice device, Godot.Collections.Array<RDUniform> uniforms, Rid shader, uint set)
    {
        Rid result = device.UniformSetCreate(uniforms, shader, set);
        GC.KeepAlive(uniforms);
        return result;
    }
}
