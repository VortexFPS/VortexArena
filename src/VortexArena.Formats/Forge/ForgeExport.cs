using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using VortexArena.Formats.Iqm;
using VortexArena.Formats.Sidecars;
using VortexArena.Formats.Vfs;

namespace VortexArena.Formats.Forge;

/// <summary>Write an ordinary player pack. Rig blocks and joint name offsets stay byte-compatible with Erebus.</summary>
public static class ForgeExport
{
    public static float Tempo(string moves, int action) =>
        action is 6 or 7 or 12 or 13 or 14 or 15 or 16 or >= 19 and <= 22
            ? moves switch
            {
                "Quick" => 1.16f,
                "Heavy" => .84f,
                _ => 1,
            }
            : 1;

    public static string Description(VirtualFileSystem files, ForgeDesign design, bool hidden = false)
    {
        string name = design.Name.Trim();
        if (name.Length is < 1 or > 24 || name.Any(char.IsControl))
            throw new InvalidDataException("Use a name of 1 to 24 characters.");
        return $"name {name}\nspecies human\n{(hidden ? "hidden 1\n" : "")}"
            + string.Join(
                '\n',
                files
                    .ReadText(ForgeMesh.Donor + "_0.txt")
                    .Split('\n')
                    .Where(line => line.StartsWith("bone_") || line.StartsWith("fixbone "))
            )
            + "\n";
    }

    public static string Groups(VirtualFileSystem files, ForgeDesign design)
    {
        var groups = FrameGroups.Parse(files.ReadText(ForgeMesh.Donor + ".framegroups"));
        return string.Join(
                '\n',
                groups.Select(
                    (g, i) =>
                        FormattableString.Invariant(
                            $"{g.FirstFrame} {g.FrameCount} {g.Fps * Tempo(design.Pick("Moves"), i):F5} {(g.Loop ? 1 : 0)}"
                        )
                )
            ) + "\n";
    }

    public static byte[] Model(ForgeMesh forge, IqmData mesh)
    {
        byte[] donor = forge.Source;
        int Field(int i) => BinaryPrimitives.ReadInt32LittleEndian(donor.AsSpan(16 + 4 * i));
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        int Align()
        {
            while (stream.Position % 4 != 0)
                w.Write((byte)0);
            return checked((int)stream.Position);
        }
        int[] h = new int[27];
        stream.Position = 124;
        h[0] = 2;
        h[4] = Align();
        w.Write(donor, Field(4), Field(3));
        int Name(string value)
        {
            int at = (int)stream.Position - h[4];
            w.Write(Encoding.UTF8.GetBytes(value));
            w.Write((byte)0);
            return at;
        }
        var names = mesh.Meshes.Select(m => (Name(m.Name), Name(m.Material))).ToArray();
        h[3] = (int)stream.Position - h[4];
        var indices = new List<int>();
        var vertices = new List<int>();
        h[5] = mesh.Meshes.Length;
        h[6] = Align();
        for (int i = 0; i < mesh.Meshes.Length; i++)
        {
            var m = mesh.Meshes[i];
            int start = vertices.Count,
                first = indices.Count;
            var compact = new Dictionary<int, int>();
            void Emit(int index)
            {
                if (compact.TryAdd(index, vertices.Count))
                    vertices.Add(index);
                indices.Add(compact[index]);
            }
            for (int j = 0; j < m.TriangleCount * 3; j++)
                Emit(mesh.Triangles[m.FirstTriangle * 3 + j]);
            w.Write(names[i].Item1);
            w.Write(names[i].Item2);
            w.Write(start);
            w.Write(vertices.Count - start);
            w.Write(first / 3);
            w.Write((indices.Count - first) / 3);
        }
        h[7] = 6;
        h[8] = vertices.Count;
        h[9] = Align();
        int offset = h[9] + 6 * 20;
        for (int i = 0; i < 6; i++)
        {
            int size =
                i == 0 || i == 2 ? 3
                : i == 1 ? 2
                : 4;
            w.Write(i);
            w.Write(0);
            w.Write(i >= 4 ? 1 : 7);
            w.Write(size);
            w.Write(offset);
            offset += vertices.Count * size * (i >= 4 ? 1 : 4);
        }
        foreach (int i in vertices)
        {
            var v = mesh.Positions[i];
            w.Write(v.X);
            w.Write(v.Y);
            w.Write(v.Z);
        }
        foreach (int i in vertices)
        {
            var v = mesh.TexCoords[i];
            w.Write(v.X);
            w.Write(v.Y);
        }
        foreach (int i in vertices)
        {
            var v = mesh.Normals![i];
            w.Write(v.X);
            w.Write(v.Y);
            w.Write(v.Z);
        }
        foreach (int i in vertices)
        {
            var v = mesh.Tangents![i];
            w.Write(v.X);
            w.Write(v.Y);
            w.Write(v.Z);
            w.Write(v.W);
        }
        foreach (int i in vertices)
            w.Write(mesh.BlendIndexes!, i * 4, 4);
        foreach (int i in vertices)
            w.Write(mesh.BlendWeights!, i * 4, 4);
        h[10] = indices.Count / 3;
        h[11] = Align();
        foreach (int i in indices)
            w.Write(i);
        foreach (var (i, stride) in new[] { (13, 48), (15, 88), (17, 20) })
        {
            h[i] = Field(i);
            h[i + 1] = Align();
            w.Write(donor, Field(i + 1), checked(stride * h[i]));
        }
        h[19] = Field(19);
        h[20] = Field(20);
        h[21] = Align();
        w.Write(
            ForgeMotion.Encode(
                donor.AsSpan(Field(21), checked(h[19] * h[20] * 2)),
                h[20],
                mesh,
                forge.Rig
            )
        );
        h[22] = Align();
        Bounds(w, mesh);
        h[24] = Align();
        Name(ForgeMesh.Signature);
        h[23] = (int)stream.Position - h[24];
        h[1] = (int)stream.Position;
        stream.Position = 0;
        w.Write("INTERQUAKEMODEL\0"u8);
        foreach (int n in h)
            w.Write(n);
        return stream.ToArray();
    }

    // A weighted vertex lies in the hull of its rigid images. Bound each bone's contributing points once.
    private static void Bounds(BinaryWriter writer, IqmData m)
    {
        int count = m.Joints.Length;
        var min = Enumerable.Repeat(new Vector3(float.PositiveInfinity), count).ToArray();
        var max = Enumerable.Repeat(new Vector3(float.NegativeInfinity), count).ToArray();
        for (int i = 0; i < m.VertexCount * 4; i++)
        {
            if (m.BlendWeights![i] == 0)
                continue;
            byte b = m.BlendIndexes![i];
            min[b] = Vector3.Min(min[b], m.Positions[i / 4]);
            max[b] = Vector3.Max(max[b], m.Positions[i / 4]);
        }
        Matrix4x4[] world = new Matrix4x4[count],
            inverse = new Matrix4x4[count];
        Matrix4x4 World(int i, IqmBonePose pose)
        {
            int parent = m.Joints[i].Parent;
            var local =
                Matrix4x4.CreateScale(pose.Scale)
                * Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(pose.Rotate))
                * Matrix4x4.CreateTranslation(pose.Translate);
            return world[i] = parent < 0 ? local : local * world[parent];
        }
        for (int i = 0; i < count; i++)
            Matrix4x4.Invert(World(i, m.Joints[i].Local), out inverse[i]);
        foreach (var frame in m.Frames)
        {
            Vector3 lo = new(float.PositiveInfinity),
                hi = new(float.NegativeInfinity);
            for (int i = 0; i < count; i++)
            {
                var transform = inverse[i] * World(i, frame.Bones[i]);
                if (min[i].X > max[i].X)
                    continue;
                for (int c = 0; c < 8; c++)
                {
                    var p = new Vector3(
                        (c & 1) == 0 ? min[i].X : max[i].X,
                        (c & 2) == 0 ? min[i].Y : max[i].Y,
                        (c & 4) == 0 ? min[i].Z : max[i].Z
                    );
                    p = Vector3.Transform(p, transform);
                    lo = Vector3.Min(lo, p);
                    hi = Vector3.Max(hi, p);
                }
            }
            lo -= new Vector3(.02f);
            hi += new Vector3(.02f);
            var far = Vector3.Max(Vector3.Abs(lo), Vector3.Abs(hi));
            writer.Write(lo.X);
            writer.Write(lo.Y);
            writer.Write(lo.Z);
            writer.Write(hi.X);
            writer.Write(hi.Y);
            writer.Write(hi.Z);
            writer.Write(new Vector2(far.X, far.Y).Length());
            writer.Write(far.Length());
        }
    }

    public static void Pack(
        Stream destination,
        VirtualFileSystem vfs,
        ForgeMesh forge,
        IqmData[] levels,
        ForgeDesign design,
        string path,
        Dictionary<string, byte[]> textures,
        byte[] portrait,
        bool includeRecipe = true,
        bool hidden = false // not offered in the list of player models
    )
    {
        using var zip = new ZipArchive(destination, ZipArchiveMode.Create, true);
        void File(string name, byte[] bytes)
        {
            // Pictures are packed already: deflating them again only makes them larger.
            bool packed = name.EndsWith(".png", StringComparison.Ordinal);
            using Stream entry = zip.CreateEntry(name, packed ? CompressionLevel.NoCompression : CompressionLevel.Optimal).Open();
            entry.Write(bytes);
        }
        var groups = Encoding.UTF8.GetBytes(Groups(vfs, design));
        for (int i = 0; i < levels.Length; i++)
        {
            string model = path + (i == 0 ? "" : $"_lod{i}") + ".iqm";
            File(model, Model(forge, levels[i]));
            File(model + ".framegroups", groups);
        }
        File(path + ".iqm_0.txt", Encoding.UTF8.GetBytes(Description(vfs, design, hidden)));
        File(path + ".iqm_0.sounds", vfs.ReadBytes(ForgeMesh.Donor + "_0.sounds"));
        File(path + ".iqm_0.png", portrait);
        if (includeRecipe)
            File(path + ".forge", Encoding.UTF8.GetBytes(design.Encode()));
        foreach (var (key, value) in textures)
            File(key, value);
    }
}
