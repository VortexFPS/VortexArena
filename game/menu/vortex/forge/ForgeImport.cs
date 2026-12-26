using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using Godot;
using VortexArena.Formats.Forge;
using VortexArena.Formats.Wavefront;
using Uv = System.Numerics.Vector2;
using Vec = System.Numerics.Vector3;

namespace VortexArena.Game.Menu.Vortex;

internal sealed partial class ForgePage
{
    private void Import()
    {
        var dialog = new FileDialog
        {
            FileMode = FileDialog.FileModeEnum.OpenFile,
            Access = FileDialog.AccessEnum.Filesystem,
            Filters =
            [
                "*.glb,*.vrm,*.gltf,*.obj ; Humanoid models",
                "*.forge ; Player Forge characters",
            ],
            Title = "Import a humanoid in a T or A pose",
        };
        AddChild(dialog);
        dialog.Canceled += dialog.QueueFree;
        dialog.FileSelected += path =>
        {
            dialog.QueueFree();
            OpenModel(path);
        };
        dialog.PopupCenteredRatio(.75f);
    }

    private void OpenModel(string path)
    {
        var reader = new ForgeImport(path);
        try
        {
            if (Path.GetExtension(path).ToLowerInvariant() == ".forge")
            {
                if (new FileInfo(path).Length > 16384)
                    throw new InvalidDataException("The recipe is too large.");
                ApplyDesign(_catalog.Decode(File.ReadAllText(path).Trim()));
                _status.Text = "Recipe loaded.";
                return;
            }
            reader.Load();
            int bound = reader.Bind(_forge.Rig);
            Halt();
            ExitImport();
            _past.Clear();
            _future.Clear();
            _paint.Dispose();
            _paint = new(Files) { Imported = reader.Images };
            _import = reader.Layers;
            string name = Path.GetFileNameWithoutExtension(path);
            _d = new ForgeDesign
            {
                Name = name[..Math.Min(name.Length, 24)],
                Parts = { ["Body"] = "human", ["Moves"] = "Quick" },
            };
            _tab = 9;
            _stage.FocusOn();
            _stage.Look(20);
            _pending = true;
            RenderPanel();
            _status.Text =
                bound == 0
                    ? "Fitted by shape. Check the pose and materials before exporting."
                    : $"Transferred skin weights on {bound} of {_import.Count} surfaces. Check the stance and weapon grip.";
            _source = Path.GetFileName(path) + "\n" + _status.Text;
        }
        catch (Exception e)
        {
            foreach (var image in reader.Images.Values)
                image.Dispose();
            ErrorMessage(e);
        }
    }
}

/// <summary>Read a rest mesh and its base colors only. Never attach an imported scene to the tree.</summary>
internal sealed class ForgeImport(string path)
{
    public readonly List<ForgeLayer> Layers = [];
    public readonly Dictionary<string, Image> Images = [];
    private readonly Dictionary<int, ForgeBinding> _skins = [];
    private int _count;
    private long _budget = 64L << 20;

    public int Bind(VortexArena.Formats.Iqm.IqmData rig)
    {
        var mapped = new Dictionary<int, ForgePart>();
        foreach (var (index, skin) in _skins)
        {
            var part = Layers[index].Part;
            var fitted = part with
            {
                Points = (Vec[])part.Points.Clone(),
                Bones = new byte[part.Bones.Length],
                Weights = new byte[part.Weights.Length],
            };
            if (skin.TryBind(fitted, rig))
                mapped.Add(index, fitted);
        }
        // A rigid accessory still needs the full body's bounds, even if every other surface has a skin.
        if (mapped.Count == 0 || mapped.Count != Layers.Count)
            ForgeFit.Bind(Layers, rig);
        foreach (var (index, part) in mapped)
            Layers[index] = Layers[index] with { Part = part };
        return mapped.Count;
    }

    public void Load()
    {
        CheckSize(path);
        byte[] bytes = File.ReadAllBytes(path);
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".obj":
                Obj(bytes);
                break;
            case ".gltf":
                Gltf(bytes, false);
                break;
            case ".vrm":
            case ".glb":
                Gltf(bytes, true);
                break;
            default:
                throw new InvalidDataException("Choose a GLB, glTF, VRM or OBJ file.");
        }
    }

    private void CheckSize(string file)
    {
        var info = new FileInfo(file);
        if (info.LinkTarget != null || (_budget -= info.Length) < 0)
            throw new InvalidDataException("Use local files under 64 MiB in total.");
    }

    private string Sibling(string name, params string[] extensions)
    {
        if (
            !extensions.Contains(Path.GetExtension(name).ToLowerInvariant())
            || name.Any(c => !char.IsAsciiLetterOrDigit(c) && !" _-.".Contains(c))
        )
            throw new InvalidDataException(
                "Put textures and buffers beside the model or embed them in a GLB."
            );
        string file = Path.Combine(Path.GetDirectoryName(path)!, name);
        CheckSize(file);
        return file;
    }

    private static Image Picture(string file)
    {
        CheckPicture(File.ReadAllBytes(file));
        return Image.LoadFromFile(file);
    }

    /// <summary>A small file can hold an enormous picture, so its size is read before any of it is unpacked.</summary>
    private static void CheckPicture(ReadOnlySpan<byte> file)
    {
        var (width, height) = Measure(file);
        if (width is < 1 or > 8192 || height is < 1 or > 8192)
            throw new InvalidDataException("Use PNG, JPEG or WebP textures of at most 8192 x 8192.");
    }

    private static (int Width, int Height) Measure(ReadOnlySpan<byte> f)
    {
        if (f.Length >= 24 && f[..4].SequenceEqual((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G']))
            return (BinaryPrimitives.ReadInt32BigEndian(f[16..]), BinaryPrimitives.ReadInt32BigEndian(f[20..]));
        if (f.Length >= 30 && f[..4].SequenceEqual("RIFF"u8) && f[8..12].SequenceEqual("WEBP"u8))
            return f[15] switch
            {
                (byte)'X' => (1 + (f[24] | f[25] << 8 | f[26] << 16), 1 + (f[27] | f[28] << 8 | f[29] << 16)),
                (byte)'L' => (1 + (f[21] | (f[22] & 63) << 8), 1 + (f[22] >> 6 | f[23] << 2 | (f[24] & 15) << 10)),
                _ => ((f[26] | f[27] << 8) & 16383, (f[28] | f[29] << 8) & 16383),
            };
        if (f.Length < 4 || f[0] != 0xff || f[1] != 0xd8)
            return default;
        for (int at = 2; at + 9 <= f.Length && f[at] == 0xff; )
        {
            int mark = f[at + 1];
            if (mark == 0xff) // padding
                at++;
            else if (mark is >= 0xc0 and <= 0xcf and not (0xc4 or 0xc8 or 0xcc))
                return (f[at + 7] << 8 | f[at + 8], f[at + 5] << 8 | f[at + 6]);
            else
                at += 2 + (f[at + 2] << 8 | f[at + 3]);
        }
        return default;
    }

    /// <summary>The same for the pictures of a glTF file, wherever it keeps them.</summary>
    private void CheckPictures(JsonElement file, ReadOnlySpan<byte> chunk)
    {
        if (!file.TryGetProperty("images", out var images))
            return;
        foreach (var image in images.EnumerateArray())
            if (image.TryGetProperty("uri", out var uri) && uri.GetString() is string at)
                CheckPicture(
                    at.StartsWith("data:", StringComparison.Ordinal)
                        ? Convert.FromBase64String(at[(at.IndexOf(',') + 1)..])
                        : File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(path)!, at))
                );
            else
            {
                var view = file.GetProperty("bufferViews")[image.GetProperty("bufferView").GetInt32()];
                ReadOnlySpan<byte> all = chunk;
                if (
                    file.GetProperty("buffers")[view.GetProperty("buffer").GetInt32()]
                        .TryGetProperty("uri", out var source)
                    && source.GetString() is string from
                )
                    all = from.StartsWith("data:", StringComparison.Ordinal)
                        ? Convert.FromBase64String(from[(from.IndexOf(',') + 1)..])
                        : File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(path)!, from));
                int start = view.TryGetProperty("byteOffset", out var offset) ? offset.GetInt32() : 0;
                CheckPicture(all.Slice(start, view.GetProperty("byteLength").GetInt32()));
            }
    }

    private void Surface(Vec[] points, Uv[] uv, int[] indices, Image? image, Color color)
    {
        using var source = image;
        if (
            points.Length == 0
            || (_count += points.Length) > 250000
            || Layers.Count >= 32
            || indices.Length is 0 or > 1500000
            || indices.Length % 3 != 0
            || indices.Any(i => (uint)i >= points.Length)
            || uv.Length != points.Length
            || uv.Any(p => !float.IsFinite(p.LengthSquared()))
        )
            throw new InvalidDataException(
                "Use a triangle mesh under 250,000 vertices and 32 surfaces."
            );
        // Both source readers return clockwise triangles. The Forge compiler expects CCW.
        for (int i = 0; i < indices.Length; i += 3)
            (indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);
        string id = "import_" + Layers.Count;
        Layers.Add(
            new(
                "Surface " + (Layers.Count + 1),
                id,
                new ForgePart(
                    points,
                    uv,
                    new byte[points.Length * 4],
                    new byte[points.Length * 4],
                    indices
                )
            )
        );
        Image tex = Images[id] = new Image();
        if (source == null || source.IsEmpty())
        {
            tex.SetData(8, 8, false, Image.Format.Rgba8, new byte[8 * 8 * 4]);
            tex.Fill(color);
            return;
        }
        tex.CopyFrom(source);
        if (tex.IsCompressed() && tex.Decompress() != Error.Ok)
            throw new InvalidDataException("Unsupported compressed material.");
        tex.ClearMipmaps();
        int largest = Math.Max(tex.GetWidth(), tex.GetHeight());
        if (largest > 1024)
            tex.Resize(
                Math.Max(1, tex.GetWidth() * 1024 / largest),
                Math.Max(1, tex.GetHeight() * 1024 / largest)
            );
        if (color != Colors.White)
        {
            tex.Convert(Image.Format.Rgba8);
            byte[] pixels = tex.GetData();
            for (int i = 0; i < pixels.Length; i++)
                pixels[i] = (byte)Math.Clamp(pixels[i] * color[i % 4], 0, 255);
            tex.SetData(tex.GetWidth(), tex.GetHeight(), false, Image.Format.Rgba8, pixels);
        }
    }

    private void Obj(byte[] bytes)
    {
        var colors = new Dictionary<string, Color>();
        var textures = new Dictionary<string, string>();
        string material = "";
        string? lib = File.ReadLines(path)
            .FirstOrDefault(l => l.StartsWith("mtllib ", StringComparison.Ordinal));
        string mtl =
            lib == null ? Path.ChangeExtension(path, ".mtl") : Sibling(lib[7..].Trim(), ".mtl");
        if (File.Exists(mtl))
        {
            if (lib == null)
                CheckSize(mtl);
            foreach (string line in File.ReadLines(mtl))
            {
                string[] fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                static float Number(string text) => float.Parse(text, CultureInfo.InvariantCulture);
                if (fields is ["newmtl", var name, ..])
                    material = name;
                if (fields is ["Kd", var r, var g, var b, ..])
                    colors[material] = new(Number(r), Number(g), Number(b));
                if (fields is ["map_Kd", ..])
                    textures[material] = line.Trim()[6..].Trim();
            }
        }
        foreach (var s in ObjReader.Read(bytes).Surfaces)
        {
            var image = textures.TryGetValue(s.Name, out var file)
                ? Picture(Sibling(file, ".png", ".jpg", ".jpeg", ".webp"))
                : null;
            Surface(
                s.FrameVertices[0].Select(v => v.Position).ToArray(),
                s.TexCoords,
                s.Triangles,
                image,
                colors.GetValueOrDefault(s.Name, Colors.White)
            );
        }
    }

    private static Dictionary<string, string> HumanoidNames(JsonElement file, GltfState state)
    {
        var result = new Dictionary<string, string>();
        if (!file.TryGetProperty("extensions", out var extensions))
            return result;
        var nodes = state.GetNodes();
        foreach (string version in new[] { "VRMC_vrm", "VRM" })
        {
            if (
                !extensions.TryGetProperty(version, out var vrm)
                || !vrm.TryGetProperty("humanoid", out var humanoid)
                || !humanoid.TryGetProperty("humanBones", out var bones)
            )
                continue;
            void Assign(string? name, JsonElement bone)
            {
                if (
                    string.IsNullOrWhiteSpace(name)
                    || !bone.TryGetProperty("node", out var value)
                    || !value.TryGetInt32(out int i)
                    || (uint)i >= nodes.Count
                )
                    return;
                var node = nodes[i];
                if (!string.IsNullOrEmpty(node.OriginalName))
                    result[node.OriginalName] = name;
                if (!string.IsNullOrEmpty(node.ResourceName))
                    result[node.ResourceName] = name;
            }
            if (bones.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in bones.EnumerateArray())
                    Assign(item.GetProperty("bone").GetString(), item);
            }
            else if (bones.ValueKind == JsonValueKind.Object)
                foreach (var item in bones.EnumerateObject())
                    Assign(item.Name, item.Value);
        }
        return result;
    }

    private static ForgeJoint[] ReadSkin(
        MeshInstance3D instance,
        Transform3D transform,
        Dictionary<string, string> names
    )
    {
        if (
            instance.Skin is not { } skin
            || skin.GetBindCount() is 0 or > 2048
            || instance.GetNodeOrNull<Skeleton3D>(instance.Skeleton) is not { } skeleton
        )
            return [];
        var joints = new ForgeJoint[skin.GetBindCount()];
        var byBone = new Dictionary<int, int>();
        for (int i = 0; i < joints.Length; i++)
        {
            int bone = skin.GetBindBone(i);
            if (bone < 0)
                bone = skeleton.FindBone(skin.GetBindName(i));
            if ((uint)bone >= skeleton.GetBoneCount())
                return [];
            string name = skeleton.GetBoneName(bone);
            var inverse = skin.GetBindPose(i);
            if (inverse.Basis.Determinant() == 0)
                return [];
            var p = transform * inverse.AffineInverse().Origin;
            joints[i] = new(
                names.GetValueOrDefault(name, name),
                skeleton.GetBoneParent(bone),
                new Vec(p.X, p.Y, p.Z)
            );
            byBone[bone] = i;
        }
        for (int i = 0; i < joints.Length; i++)
            joints[i] = joints[i] with { Parent = byBone.GetValueOrDefault(joints[i].Parent, -1) };
        return joints;
    }

    private void Gltf(byte[] bytes, bool binary)
    {
        if (
            binary
            && (
                bytes.Length < 20
                || !bytes.AsSpan(0, 4).SequenceEqual("glTF"u8)
                || !bytes.AsSpan(16, 4).SequenceEqual("JSON"u8)
            )
        )
            throw new InvalidDataException("Invalid GLB header.");
        var json = binary
            ? bytes.AsMemory(20, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12)))
            : bytes.AsMemory();
        using var document = JsonDocument.Parse(json);
        foreach (string field in new[] { "buffers", "images" })
            if (document.RootElement.TryGetProperty(field, out var entries))
                foreach (var entry in entries.EnumerateArray())
                    if (
                        entry.TryGetProperty("uri", out var uri)
                        && uri.GetString() is string name
                        && !name.StartsWith("data:", StringComparison.Ordinal)
                    )
                        Sibling(
                            name,
                            field == "buffers" ? [".bin"] : [".jpg", ".jpeg", ".png", ".webp"]
                        );
        // The binary part of a GLB follows its text, after a header of eight bytes.
        CheckPictures(
            document.RootElement,
            binary && bytes.Length > 28 + json.Length ? bytes.AsSpan(28 + json.Length) : []
        );
        using var gltf = new GltfDocument();
        using var state = new GltfState();
        if (gltf.AppendFromBuffer(bytes, path, state) != Error.Ok)
            throw new InvalidDataException("Godot could not read this glTF model.");
        var names = HumanoidNames(document.RootElement, state);
        var root = gltf.GenerateScene(state) ?? throw new InvalidDataException("No glTF scene.");
        try
        {
            Visit(root, Transform3D.Identity);
        }
        finally
        {
            root.Free();
        }

        void Visit(Node node, Transform3D parent)
        {
            Transform3D transform = node is Node3D n ? parent * n.Transform : parent;
            if (node is MeshInstance3D { Mesh: ArrayMesh mesh } instance)
            {
                var joints = ReadSkin(instance, transform, names);
                for (int s = 0; s < mesh.GetSurfaceCount(); s++)
                {
                    if (mesh.SurfaceGetPrimitiveType(s) != Mesh.PrimitiveType.Triangles)
                        continue;
                    using var data = mesh.SurfaceGetArrays(s);
                    var points = data[(int)Mesh.ArrayType.Vertex]
                        .AsVector3Array()
                        .Select(p => transform * p)
                        .Select(p => new Vec(p.X, p.Y, p.Z))
                        .ToArray();
                    var uv = data[(int)Mesh.ArrayType.TexUV]
                        .AsVector2Array()
                        .Select(p => new Uv(p.X, p.Y))
                        .ToArray();
                    var triangles = data[(int)Mesh.ArrayType.Index].AsInt32Array();
                    if (triangles.Length == 0)
                        triangles = Enumerable.Range(0, points.Length).ToArray();
                    if (transform.Basis.Determinant() < 0)
                        Array.Reverse(triangles);
                    var m = instance.GetActiveMaterial(s) as BaseMaterial3D;
                    if (
                        joints.Length > 0
                        && data[(int)Mesh.ArrayType.Bones].VariantType != Variant.Type.Nil
                    )
                        _skins[Layers.Count] = new ForgeBinding(
                            joints,
                            data[(int)Mesh.ArrayType.Bones].AsInt32Array(),
                            data[(int)Mesh.ArrayType.Weights].AsFloat32Array()
                        );
                    Surface(
                        points,
                        uv.Length == 0 ? new Uv[points.Length] : uv,
                        triangles,
                        m?.AlbedoTexture?.GetImage(),
                        m?.AlbedoColor ?? Colors.White
                    );
                }
            }
            foreach (Node child in node.GetChildren())
                Visit(child, transform);
        }
    }
}
