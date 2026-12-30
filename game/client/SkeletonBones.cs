using System;
using Godot;

namespace VortexArena.Game.Client;

/// <summary>
/// Hands the bones of a RenderingServer skeleton to the renderer. Godot takes them one call at a time
/// (<c>skeleton_bone_set_transform</c>), and with the renderer on its own thread each call is also a locked
/// push into its command queue: some sixty per visible player per frame. The Vortex engine takes them all in
/// one (<c>skeleton_set_bone_transforms</c>, tools/engine-patches/godot-4.6.3-skeleton-bulk-bones.patch).
/// The stock editor and older export templates lack the method, so callers must do without it there.
/// </summary>
internal static class SkeletonBones
{
    private static readonly StringName s_method = "skeleton_set_bone_transforms";

    /// <summary>Whether this engine takes a whole skeleton in one call. VORTEX_NO_BULK_BONES=1 turns it off, to
    /// compare the two ways on one engine.</summary>
    public static readonly bool Bulk = System.Environment.GetEnvironmentVariable("VORTEX_NO_BULK_BONES") != "1"
        && RenderingServer.Singleton.HasMethod(s_method);

    /// <summary>Set every bone. <paramref name="bones"/> must be as long as the skeleton. <paramref name="buffer"/>
    /// belongs to the caller, who keeps it for the next call; it is only used when <see cref="Bulk"/>.</summary>
    public static void SetAll(Rid skeleton, ReadOnlySpan<Transform3D> bones, ref float[]? buffer)
    {
        if (!Bulk)
        {
            for (int i = 0; i < bones.Length; i++)
                RenderingServer.SkeletonBoneSetTransform(skeleton, i, bones[i]);
            return;
        }
        if (buffer is null || buffer.Length != bones.Length * 12)
            buffer = new float[bones.Length * 12];
        for (int i = 0; i < bones.Length; i++)
        {
            ref readonly Transform3D bone = ref bones[i];
            Span<float> to = buffer.AsSpan(i * 12, 12);
            Write(to, bone.Basis.Row0, bone.Origin.X);
            Write(to[4..], bone.Basis.Row1, bone.Origin.Y);
            Write(to[8..], bone.Basis.Row2, bone.Origin.Z);
        }
        using Variant packed = buffer; // holds the engine's own copy; disposing frees it now and not in a finalizer
        RenderingServer.Singleton.Call(s_method, skeleton, packed);
    }

    private static void Write(Span<float> to, Vector3 row, float origin)
    {
        to[3] = origin;
        to[0] = row.X;
        to[1] = row.Y;
        to[2] = row.Z;
    }
}
