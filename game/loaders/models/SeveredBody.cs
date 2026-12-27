using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Engine.Rendering;
using SN = System.Numerics;

namespace VortexArena.Game.Loaders.Models;

/// <summary>
/// One piece of a player model, uploaded: the cut skin in the model's own materials and, as the last surface, the
/// raw flesh that closes the cuts. GoreMeshBuilder does the cutting. Owned by the model cache with the mesh it
/// came from, and shared by everyone who wears that model.
/// </summary>
internal sealed class SeveredBody
{
    public required ArrayMesh Mesh { get; init; }
    public required GorePart Part { get; init; }
    public required int Anchor { get; init; }
    /// <summary>The middle of the piece in the bind pose, and the way it is longest (Godot space).</summary>
    public required Vector3 Center { get; init; }
    public required Vector3 LongAxis { get; init; }
    public required float HalfLength { get; init; }
    public required float Thickness { get; init; }
    public required int SkinSurfaces { get; init; }
    /// <summary>Which surface is the raw flesh, or -1 when nothing was cut.</summary>
    public required int FleshSurface { get; init; }

    public static SeveredBody[] Build(GorePartMesh[] pieces, ArrayMesh source)
        => Array.ConvertAll(pieces, piece => Build(piece, source));

    private static SeveredBody Build(GorePartMesh piece, ArrayMesh source)
    {
        var mesh = new ArrayMesh { ResourceName = "Severed" + piece.Part };
        foreach (GoreSurface skin in piece.Skin)
        {
            Material? material = skin.Source < source.GetSurfaceCount() ? source.SurfaceGetMaterial(skin.Source) : null;
            AddSurface(mesh, skin, takesBlood: !HasHoles(material));
            if (material is not null)
                mesh.SurfaceSetMaterial(mesh.GetSurfaceCount() - 1, material);
        }
        bool cut = piece.Flesh.Indices.Count > 0;
        if (cut)
            AddSurface(mesh, piece.Flesh);
        IqmBuilder.MarkShared(mesh);
        return new SeveredBody
        {
            Mesh = mesh, Part = piece.Part, Anchor = piece.Anchor, Center = ToGodot(piece.Center),
            LongAxis = ToGodot(piece.LongAxis), HalfLength = piece.HalfLength, Thickness = piece.Thickness,
            SkinSurfaces = piece.Skin.Count, FleshSurface = cut ? piece.Skin.Count : -1,
        };
    }

    // Hair and lace are sheets with clear parts. A coat of blood drawn over them would fill the holes.
    private static bool HasHoles(Material? material)
    {
        string name = material?.ResourceName ?? "";
        return name.StartsWith("models/player/vfcut_", StringComparison.Ordinal)
            || (ForgeSkinShader.Owns(name) && ForgeSkinShader.Covers(name) == ForgeSkinShader.Cover.Cut);
    }

    /// <summary>Upload one surface of gore. Its numbers are already in the engine's space.</summary>
    internal static void AddSurface(ArrayMesh mesh, GoreSurface from, bool takesBlood = true)
    {
        var colors = new Color[from.Colors.Count];
        for (int i = 0; i < colors.Length; i++)
        {
            SN.Vector4 c = from.Colors[i];
            colors[i] = new Color(c.X, takesBlood ? c.Y : 0f, c.Z, c.W);
        }
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Godot.Mesh.ArrayType.Max);
        arrays[(int)Godot.Mesh.ArrayType.Vertex] = Plain(from.Positions);
        arrays[(int)Godot.Mesh.ArrayType.Normal] = Plain(from.Normals);
        arrays[(int)Godot.Mesh.ArrayType.TexUV] = from.Uvs.ConvertAll(uv => new Vector2(uv.X, uv.Y)).ToArray();
        arrays[(int)Godot.Mesh.ArrayType.Color] = colors;
        if (from.Tangents is { } tangents)
            arrays[(int)Godot.Mesh.ArrayType.Tangent] = tangents.ToArray();
        arrays[(int)Godot.Mesh.ArrayType.Index] = from.Indices.ToArray();
        mesh.AddSurfaceKept(Godot.Mesh.PrimitiveType.Triangles, arrays);
    }

    private static Vector3[] Plain(List<SN.Vector3> from) => from.ConvertAll(ToGodot).ToArray();
    private static Vector3 ToGodot(SN.Vector3 v) => new(v.X, v.Y, v.Z);
}
