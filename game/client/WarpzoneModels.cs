using System.Collections.Generic;
using Godot;
using VortexArena.Game.Loaders;
using VortexArena.Common.Gameplay;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Client;

/// <summary>Draw each crossing mesh twice, sharing its live skin, pose and material.
/// The two world-space clip planes keep complementary halves in their own rooms.</summary>
internal sealed class WarpzoneModels
{
    private static readonly StringName Plane = "warp_plane";
    private readonly List<MeshInstance3D> _halves = new();
    private readonly Dictionary<MeshInstance3D, MeshInstance3D> _copies = new();
    private readonly Dictionary<MeshInstance3D, (Material? OrigOverride, Material?[]? OrigSurfaces)> _savedMats = new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ShaderMaterial, ShaderMaterial> _warpMatCache = new();
    private readonly HashSet<MeshInstance3D> _used = new();
    private readonly List<MeshInstance3D> _expired = new();
    public bool Active => _copies.Count != 0;

    private ShaderMaterial? WarpVariantFor(Material? mat)
    {
        if (mat is not ShaderMaterial sm || sm.Shader is null)
            return null;
        Shader? warpShader = null;
        if (PlayerSkinShader.IsPlayerSkinShader(sm.Shader))
            warpShader = PlayerSkinShader.GetWarpClipShader(DpDynamicLightBuffer.UnshadedActive, sm.Shader);
        else if (ReferenceEquals(sm.Shader, Md3MorphShader.Shader))
            warpShader = Md3MorphShader.WarpClipShader;
        if (warpShader is null)
            return null;
        if (_warpMatCache.TryGetValue(sm, out ShaderMaterial? cached) && GodotObject.IsInstanceValid(cached))
        {
            if (!ReferenceEquals(cached.Shader, warpShader))
                cached.Shader = warpShader;
            return cached;
        }
        var dup = (ShaderMaterial)sm.Duplicate();
        dup.Shader = warpShader;
        _warpMatCache.AddOrUpdate(sm, dup);
        return dup;
    }

    private void ApplyWarpMaterials(MeshInstance3D source, MeshInstance3D copy)
    {
        if (!_savedMats.TryGetValue(source, out var saved))
        {
            int surfCount = source.Mesh?.GetSurfaceCount() ?? 0;
            Material?[]? origSurfs = surfCount > 0 ? new Material?[surfCount] : null;
            for (int i = 0; i < surfCount; i++)
                origSurfs![i] = source.GetSurfaceOverrideMaterial(i);
            saved = (source.MaterialOverride, origSurfs);
            _savedMats[source] = saved;
        }
        if (saved.OrigOverride is not null)
        {
            Material ov = WarpVariantFor(saved.OrigOverride) ?? saved.OrigOverride;
            source.MaterialOverride = ov;
            copy.MaterialOverride = ov;
        }
        else
        {
            copy.MaterialOverride = null;
            int surfCount = source.Mesh is { } srcMesh && GodotObject.IsInstanceValid(srcMesh) ? srcMesh.GetSurfaceCount() : 0;
            int sourceLimit = System.Math.Min(surfCount, source.GetSurfaceOverrideMaterialCount());
            int copySurfCount = copy.Mesh is { } copyMesh && GodotObject.IsInstanceValid(copyMesh) ? copyMesh.GetSurfaceCount() : 0;
            int copyLimit = System.Math.Min(copySurfCount, copy.GetSurfaceOverrideMaterialCount());
            for (int i = 0; i < surfCount; i++)
            {
                Material? orig = saved.OrigSurfaces is not null && i < saved.OrigSurfaces.Length ? saved.OrigSurfaces[i] : null;
                Material? eff = orig ?? source.Mesh!.SurfaceGetMaterial(i);
                ShaderMaterial? warpMat = WarpVariantFor(eff);
                if (warpMat is not null)
                {
                    if (i < sourceLimit) source.SetSurfaceOverrideMaterial(i, warpMat);
                    if (i < copyLimit) copy.SetSurfaceOverrideMaterial(i, warpMat);
                }
                else if (i < copyLimit)
                {
                    copy.SetSurfaceOverrideMaterial(i, orig);
                }
            }
        }
    }

    private static Vector4 Clip(NVec3 normal, NVec3 point)
    {
        Vector3 n = Coords.ToGodot(normal);
        return new(n.X, n.Y, n.Z, -NVec3.Dot(normal, point));
    }

    public List<MeshInstance3D> Draw(Node3D root, List<MeshInstance3D> meshes, WarpzoneTransform t)
    {
        _halves.Clear();
        Vector3 Rotate(Vector3 v) => Coords.ToGodot(t.Rotate(Coords.ToQuake(v)));
        var rotation = new Basis(Rotate(Vector3.Right), Rotate(Vector3.Up), Rotate(Vector3.Back));
        var warp = new Transform3D(rotation, Coords.ToGodot(t.TransformOrigin(default)));
        foreach (var source in meshes)
        {
            if (!GodotObject.IsInstanceValid(source) || !source.IsVisibleInTree() || source.Mesh is null)
                continue;
            if (!_copies.TryGetValue(source, out var copy))
            {
                copy = new MeshInstance3D { Name = "WarpHalf", Mesh = source.Mesh, Skin = source.Skin };
                root.AddChild(copy);
                if (PlayerModel.TryGetDirectSkeletonRid(source, out Rid directSkel))
                    RenderingServer.InstanceAttachSkeleton(copy.GetInstance(), directSkel);
                else if (source.Skin != null && source.GetNodeOrNull<Skeleton3D>(source.Skeleton) is { } skeleton)
                    copy.Skeleton = copy.GetPathTo(skeleton);
                copy.SetInstanceShaderParameter(PlayerSkinShader.GridLitUniform, 1f);
                _copies.Add(source, copy);
            }
            _used.Add(source);
            copy.GlobalTransform = warp * source.GlobalTransform;
            copy.Layers = source.Layers;
            copy.Transparency = source.Transparency;
            copy.CastShadow = source.CastShadow;
            copy.MaterialOverlay = source.MaterialOverlay;
            copy.CustomAabb = source.CustomAabb;
            if (copy.Mesh != source.Mesh) copy.Mesh = source.Mesh;
            ApplyWarpMaterials(source, copy);
            _halves.Add(copy);
            source.SetInstanceShaderParameter(Plane, Clip(t.InForward, t.InOrigin));
            copy.SetInstanceShaderParameter(Plane, Clip(t.OutForward, t.OutOrigin));
        }
        return _halves;
    }

    public void EndFrame()
    {
        foreach (var (source, copy) in _copies)
        {
            if (_used.Contains(source)) continue;
            if (GodotObject.IsInstanceValid(source))
            {
                source.SetInstanceShaderParameter(Plane, Vector4.Zero);
                if (_savedMats.Remove(source, out var saved))
                {
                    source.MaterialOverride = saved.OrigOverride;
                    if (saved.OrigSurfaces is not null)
                    {
                        int meshSurfaces = source.Mesh is { } mesh && GodotObject.IsInstanceValid(mesh) ? mesh.GetSurfaceCount() : 0;
                        int count = System.Math.Min(saved.OrigSurfaces.Length, System.Math.Min(source.GetSurfaceOverrideMaterialCount(), meshSurfaces));
                        for (int i = 0; i < count; i++)
                            source.SetSurfaceOverrideMaterial(i, saved.OrigSurfaces[i]);
                    }
                }
            }
            else
            {
                _savedMats.Remove(source);
            }
            copy.Visible = false;
            copy.QueueFree();
            _expired.Add(source);
        }
        foreach (var key in _expired) _copies.Remove(key);
        _halves.Clear();
        _expired.Clear();
        _used.Clear();
    }
}
