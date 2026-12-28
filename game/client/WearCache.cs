using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Formats.Cosmetics;
using VortexArena.Formats.Forge;
using VortexArena.Formats.Iqm;
using VortexArena.Game.Loaders;
using VortexArena.Game.Loaders.Models;

namespace VortexArena.Game.Client;

/// <summary>
/// The geometry and the paint of worn hats and capes. Each is cut to the body it is worn on, so there is one mesh for
/// every pair of a character model and an item, made on another thread the first time somebody wears it and shared by
/// everybody who does. Main thread only, but for the cutting itself.
/// </summary>
internal static class WearCache
{
    /// <summary>An item cut to one character model. <see cref="Mesh"/> is null until it is ready, and stays null on a
    /// body it cannot be cut to (one with no head, or no shoulders).</summary>
    internal sealed class Garment
    {
        internal required IqmData Body;
        internal required bool IsCape;
        internal required int Id;
        internal required Task<Cut?>? Work;
        internal int Users;
        internal ulong Left;

        public ArrayMesh? Mesh { get; internal set; }
        /// <summary>Only a hat has one: the head it was cut to.</summary>
        public HeadFit? Head { get; internal set; }
        /// <summary>Only a cape has these.</summary>
        public CapeFit? Back { get; internal set; }
        public CapeCut? Cloth { get; internal set; }
        public bool Ready => Mesh is not null;
    }

    internal sealed record Cut(Vector3[] Points, Vector3[] Normals, Vector2[] Uv, int[] Faces, int[]? Bones, float[]? Weights,
        HeadFit? Head, CapeFit? Back, CapeCut? Cloth, CosmeticImage Paint);

    /// <summary>How many garments nobody wears any more are kept, for whoever puts them back on.</summary>
    private const int Spare = 12;

    private static readonly List<Garment> s_garments = [];
    private static readonly Dictionary<int, ShaderMaterial> s_materials = []; // 0: every hat; else the cape's number
    private static readonly HashSet<ulong> s_owned = [];
    private static readonly List<Resource> s_resources = [];
    private static ArrayMesh? s_warmMesh;

    /// <summary>Whether a resource belongs to this cache. Nobody who tears down a model may free it.</summary>
    public static bool Owns(Resource? r) => r is not null && GodotObject.IsInstanceValid(r) && s_owned.Contains(r.GetInstanceId());

    /// <summary>A Forge character designed with a hat of its own wears no second one.</summary>
    public static bool TakesHat(IqmData body) => !body.Comment.EndsWith(ForgeMesh.Hatted, StringComparison.Ordinal);

    /// <summary>Ask for an item. Give it back with <see cref="Release"/>.</summary>
    public static Garment Rent(IqmData body, bool cape, int id)
    {
        foreach (Garment g in s_garments)
            if (ReferenceEquals(g.Body, body) && g.IsCape == cape && g.Id == id)
            {
                g.Users++;
                return g;
            }
        var made = new Garment { Body = body, IsCape = cape, Id = id, Users = 1, Work = Task.Run(() => cape ? CutCape(body, id) : CutHat(body, id)) };
        s_garments.Add(made);
        return made;
    }

    public static void Release(Garment garment)
    {
        if (--garment.Users > 0)
            return;
        garment.Left = Time.GetTicksMsec(); // capture-audit: LRU cache eviction timestamp; does not alter rendered pixels
        while (true)
        {
            Garment? oldest = null;
            int unused = 0;
            foreach (Garment g in s_garments)
                if (g.Users <= 0)
                {
                    unused++;
                    if (oldest is null || g.Left < oldest.Left) oldest = g;
                }
            if (unused <= Spare || oldest is null)
                return;
            s_garments.Remove(oldest);
            Free(oldest.Mesh);
            oldest.Mesh = null;
        }
    }

    /// <summary>Finish what the other thread has cut. True once nothing more is to be waited for.</summary>
    public static bool Settled(Garment g)
    {
        if (g.Work is not { } work)
            return true;
        if (!work.IsCompleted)
            return false;
        g.Work = null;
        if (!work.IsCompletedSuccessfully)
        {
            GD.PrintErr($"[Wear] could not cut {(g.IsCape ? "cape" : "hat")} {g.Id}: {work.Exception?.InnerException?.Message}");
            return true;
        }
        if (work.Result is { } cut)
        {
            (g.Head, g.Back, g.Cloth) = (cut.Head, cut.Back, cut.Cloth);
            g.Mesh = Build(cut, MaterialFor(g.IsCape ? g.Id : 0, cut.Paint));
        }
        return true;
    }

    // ------------------------------------------------------------------------------------------ the other thread

    private static readonly Lazy<CosmeticImage> s_palette = new(CosmeticPalette.Paint);
    private static readonly Lazy<CosmeticImage>[] s_cloth = MakePaints();

    private static Lazy<CosmeticImage>[] MakePaints()
    {
        var all = new Lazy<CosmeticImage>[PlayerCosmetics.Capes.Count + 1];
        for (int i = 0; i < all.Length; i++)
        {
            int cape = i;
            all[i] = new(() => CapePaint.Paint(cape));
        }
        return all;
    }

    // Measuring a body is most of the work, and trying on one hat after another measures the same one.
    private static readonly ConditionalWeakTable<IqmData, Lazy<HeadFit?>> s_heads = new();
    private static readonly ConditionalWeakTable<IqmData, Lazy<CapeFit?>> s_backs = new();

    private static Cut? CutHat(IqmData body, int id)
    {
        if (PlayerCosmetics.Hat(id) is not { } hat || s_heads.GetValue(body, b => new(() => HeadFit.Measure(b))).Value is not { } head)
            return null;
        return Convert(HatShapes.Build(hat, head), s_palette.Value, head: head);
    }

    private static Cut? CutCape(IqmData body, int id)
    {
        if (PlayerCosmetics.Cape(id) is null || s_backs.GetValue(body, b => new(() => CapeFit.Measure(b))).Value is not { } fit)
            return null;
        CapeSkin skin = CapeShapes.Build(id, fit);
        return Convert(skin.Mesh, s_cloth[id].Value, skin, back: fit, cloth: CapeCut.Of(id));
    }

    private static Cut Convert(CosmeticMesh m, CosmeticImage paint, CapeSkin? skin = null, HeadFit? head = null, CapeFit? back = null, CapeCut? cloth = null)
    {
        int n = m.Points.Count;
        (var points, var normals, var uv, var faces) = (new Vector3[n], new Vector3[n], new Vector2[n], new int[m.Faces.Count]);
        for (int i = 0; i < n; i++)
            (points[i], normals[i], uv[i]) = (Coords.ToGodot(m.Points[i]), Coords.ToGodot(m.Normals[i]), new(m.Uv[i].X, m.Uv[i].Y));
        for (int i = 0; i < faces.Length; i += 3)
            (faces[i], faces[i + 1], faces[i + 2]) = (m.Faces[i], m.Faces[i + 2], m.Faces[i + 1]); // Godot's fronts are clockwise
        return new(points, normals, uv, faces, skin?.Bones.ToArray(), skin?.Weights.ToArray(), head, back, cloth, paint);
    }

    // ------------------------------------------------------------------------------------------- the main thread

    private static ArrayMesh Build(Cut cut, Material material)
    {
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = cut.Points;
        arrays[(int)Mesh.ArrayType.Normal] = cut.Normals;
        arrays[(int)Mesh.ArrayType.TexUV] = cut.Uv;
        if (cut.Bones is not null)
        {
            arrays[(int)Mesh.ArrayType.Bones] = cut.Bones;
            arrays[(int)Mesh.ArrayType.Weights] = cut.Weights!;
        }
        arrays[(int)Mesh.ArrayType.Index] = cut.Faces;
        var mesh = new ArrayMesh { ResourceName = "WornItem" };
        mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays);
        mesh.SurfaceSetMaterial(0, material);
        s_owned.Add(mesh.GetInstanceId());
        IqmBuilder.MarkShared(mesh);
        return mesh;
    }

    private static ShaderMaterial MaterialFor(int key, CosmeticImage paint)
    {
        if (s_materials.TryGetValue(key, out ShaderMaterial? made))
            return made;
        ShaderMaterial m = PlayerSkinShader.CreateMaterial(key == 0 ? "wear/hat" : "wear/cape" + key);
        // The hats' palette is flat cells: smaller versions of it would only mix one hat's colours with another's.
        void Set(string name, string? has, byte[] rgba)
        {
            using Image image = Image.CreateFromData(paint.Width, paint.Height, false, Image.Format.Rgba8, rgba);
            if (key != 0) image.GenerateMipmaps();
            ImageTexture texture = ImageTexture.CreateFromImage(image);
            Keep(texture);
            m.SetShaderParameter(name, texture);
            if (has is not null) m.SetShaderParameter(has, true);
        }
        Set("albedo_tex", null, paint.Albedo);
        Set("pants_mask", "has_pants", paint.Tint);
        Set("gloss_tex", "has_gloss", paint.Gloss);
        Set("glow_tex", "has_glow", paint.Glow);
        PlayerSkinShader.FinalizeMaterial(m);
        Keep(m);
        s_materials[key] = m;
        return m;
    }

    private static void Keep(Resource r)
    {
        s_owned.Add(r.GetInstanceId());
        s_resources.Add(r);
    }

    private static void Free(Resource? r)
    {
        if (r is null || !GodotObject.IsInstanceValid(r))
            return;
        s_owned.Remove(r.GetInstanceId());
        IqmBuilder.UnmarkShared(r);
        r.Dispose();
    }

    /// <summary>Two specks for the loading screen's warm-up, one still and one skinned. Without them the graphics driver
    /// would compile the hats' shader the moment the first one walks into view.</summary>
    public static List<Node3D> BuildWarmupInstances()
    {
        ShaderMaterial material = MaterialFor(0, s_palette.Value);
        if (s_warmMesh is null || !GodotObject.IsInstanceValid(s_warmMesh))
        {
            int[] bones = new int[12];
            float[] weights = [1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0];
            s_warmMesh = Build(new([Vector3.Zero, Vector3.Up, Vector3.Right], [Vector3.Back, Vector3.Back, Vector3.Back], new Vector2[3],
                [0, 1, 2], bones, weights, null, null, null, s_palette.Value), material);
        }
        var skeleton = new Skeleton3D { Name = "WarmCape" };
        skeleton.AddBone("root");
        var skinned = new MeshInstance3D { Name = "Cloth", Mesh = s_warmMesh, Skin = skeleton.CreateSkinFromRestTransforms() };
        skeleton.AddChild(skinned);
        skinned.Skeleton = skinned.GetPathTo(skeleton);
        return [new MeshInstance3D { Name = "WarmHat", Mesh = s_warmMesh }, skeleton];
    }

    /// <summary>Free everything, before the engine looks for leaks as it quits.</summary>
    public static void ReleaseStaticResources()
    {
        foreach (Garment g in s_garments)
        {
            Free(g.Mesh);
            g.Mesh = null;
        }
        s_garments.Clear();
        Free(s_warmMesh);
        s_warmMesh = null;
        for (int i = s_resources.Count - 1; i >= 0; i--) // a material before its textures
            Free(s_resources[i]);
        s_resources.Clear();
        s_materials.Clear();
        s_owned.Clear();
    }
}
