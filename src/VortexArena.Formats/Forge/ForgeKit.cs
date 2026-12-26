using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace VortexArena.Formats.Forge;

/// <summary>One plate, piece of gear or garment half, in the rig's bind pose, with the shading basis its textures were baked for.</summary>
public sealed record ForgePiece(string Name, int Slot, ForgePart Part);

/// <summary>A vertex of the garment under a plate: it follows the plate's one or two joints instead of its own.</summary>
public readonly record struct ForgeHold(ushort Vertex, byte A, byte B, byte Share, byte Amount, byte Press);

/// <summary>
/// A baked outfit file (<c>.vfk</c>, written by tools/playerforge/kit/pack.py): the plates of one kit, the
/// garment under them, or a piece of gear, with the pictures that describe their surface. Pictures stay encoded here; the game
/// decodes them when it paints an outfit.
/// </summary>
public sealed class ForgeKit
{
    /// <summary>The armour slots, in the order the kit files number them.</summary>
    public static readonly string[] Slots =
    [
        "Helmet",
        "Chest",
        "Shoulders",
        "Arms",
        "Gauntlets",
        "Waist",
        "Thighs",
        "Knees",
        "Shins",
        "Boots",
    ];

    /// <summary>The rectangle of the shared armour texture that belongs to each slot, in 2048ths.</summary>
    public static readonly (int X, int Y, int Width, int Height)[] Tiles =
    [
        (0, 0, 1024, 944),
        (1024, 0, 1024, 816),
        (1536, 1376, 512, 512),
        (1024, 1376, 512, 512),
        (1024, 1888, 1024, 160),
        (0, 944, 1024, 384),
        (1024, 816, 512, 560),
        (0, 1328, 512, 720),
        (1536, 816, 512, 560),
        (512, 1328, 512, 720),
    ];

    /// <summary>What goes on top of an outfit, in the order the kit files number it. It has a texture of its own.</summary>
    public static readonly string[] Extras =
    [
        "Back",
        "Wings",
        "Tail",
        "Ear gear",
        "Visor",
        "Mask",
        "Belt kit",
    ];

    /// <summary>The rectangle of the shared gear texture that belongs to each of the extras, in 2048ths.</summary>
    public static readonly (int X, int Y, int Width, int Height)[] ExtraTiles =
    [
        (0, 0, 1024, 1024),
        (1024, 0, 1024, 1024),
        (0, 1024, 1024, 512),
        (1024, 1024, 512, 512),
        (1536, 1024, 512, 512),
        (0, 1536, 512, 512),
        (512, 1536, 1024, 512),
    ];

    public required ForgePiece[] Pieces { get; init; }

    /// <summary>Encoded pictures by tag: NRMX NRMY SHAD EDGE BULG SLOT, and OVER in armour files.</summary>
    public required Dictionary<string, byte[]> Pictures { get; init; }

    /// <summary>For each vertex of the garment (left half, then right half): the armour slots that cover it.</summary>
    public ushort[] Cover { get; init; } = [];

    /// <summary>By slot: the vertices of the garment that the plates of this kit take hold of.</summary>
    public ForgeHold[][] Grip { get; init; } = [];

    /// <summary>Garment files: from the bind pose to the pose the outfits were made in, for every joint.</summary>
    public Matrix4x4[] Pose { get; init; } = [];

    /// <param name="open">Opens another outfit file by name: the same outfit refitted for the other body only
    /// carries its geometry (kit/refit.py) and takes the rest from the first one.</param>
    public static ForgeKit Read(byte[] data, int joints, Func<string, byte[]>? open = null)
    {
        var blocks = Blocks(data);
        if (blocks.Remove("BASE", out var name))
        {
            if (open == null)
                throw new InvalidDataException("The outfit extends another file.");
            var own = blocks;
            blocks = Blocks(open(Encoding.ASCII.GetString(name)));
            foreach (var (tag, block) in own)
                blocks[tag] = block;
        }
        ushort[] Marks(string tag)
        {
            if (!blocks.Remove(tag, out var packed))
                return [];
            byte[] raw = Unpack(packed);
            var marks = new ushort[raw.Length / 2];
            Buffer.BlockCopy(raw, 0, marks, 0, marks.Length * 2);
            return marks;
        }
        ushort[] cover = Marks("HIDE");
        ForgeHold[][] grip = [];
        if (blocks.Remove("GRIP", out var held))
        {
            using var r = new BinaryReader(new MemoryStream(Unpack(held)));
            grip = new ForgeHold[Slots.Length][];
            for (int s = 0; s < grip.Length; s++)
            {
                int count = r.ReadInt32();
                if (count is < 0 or > 65535)
                    throw new InvalidDataException("Damaged outfit file.");
                grip[s] = new ForgeHold[count];
                for (int i = 0; i < count; i++)
                {
                    grip[s][i] = new(
                        r.ReadUInt16(),
                        r.ReadByte(),
                        r.ReadByte(),
                        r.ReadByte(),
                        r.ReadByte(),
                        r.ReadByte()
                    );
                    if (grip[s][i].A >= joints || grip[s][i].B >= joints)
                        throw new InvalidDataException("Unknown joint.");
                }
            }
        }
        Matrix4x4[] pose = [];
        if (blocks.Remove("POSE", out var posed))
        {
            if (posed.Length != joints * 64)
                throw new InvalidDataException("The outfit was made for another skeleton.");
            pose = MemoryMarshal.Cast<byte, Matrix4x4>(posed).ToArray();
        }
        if (!blocks.Remove("MESH", out var mesh))
            throw new InvalidDataException("The outfit has no geometry.");
        return new()
        {
            Pieces = Geometry(Unpack(mesh), joints),
            Pictures = blocks,
            Cover = cover,
            Grip = grip,
            Pose = pose,
        };
    }

    private static Dictionary<string, byte[]> Blocks(byte[] data)
    {
        if (data.Length < 4 || Encoding.ASCII.GetString(data, 0, 4) != "VFK1")
            throw new InvalidDataException("Not an outfit file.");
        var blocks = new Dictionary<string, byte[]>();
        for (int at = 4; at < data.Length; )
        {
            if (data.Length - at < 8)
                throw new InvalidDataException("Damaged outfit file.");
            string tag = Encoding.ASCII.GetString(data, at, 4);
            int length = BitConverter.ToInt32(data, at + 4);
            if (length < 0 || length > data.Length - at - 8)
                throw new InvalidDataException("Damaged outfit file.");
            blocks[tag] = data[(at + 8)..(at + 8 + length)];
            at += 8 + length;
        }
        return blocks;
    }

    private static byte[] Unpack(byte[] data)
    {
        using var gzip = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        using var all = new MemoryStream();
        var part = new byte[81920];
        for (int n; (n = gzip.Read(part)) > 0; all.Write(part, 0, n))
            if (all.Length > 64 << 20)
                throw new InvalidDataException("The outfit is too large.");
        return all.ToArray();
    }

    private static ForgePiece[] Geometry(byte[] data, int joints)
    {
        using var r = new BinaryReader(new MemoryStream(data));
        int count = r.ReadInt32();
        if (count is < 1 or > 512)
            throw new InvalidDataException("Bad piece count.");
        var pieces = new ForgePiece[count];
        for (int k = 0; k < count; k++)
        {
            string name = Encoding.ASCII.GetString(r.ReadBytes(32)).TrimEnd('\0');
            int slot = r.ReadByte(),
                n = r.ReadInt32();
            if (n is < 3 or > 65535)
                throw new InvalidDataException("Bad vertex count.");
            var points = new Vector3[n];
            var uv = new Vector2[n];
            var normals = new Vector3[n];
            var tangents = new Vector4[n];
            for (int i = 0; i < n; i++)
                points[i] = new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            if (points.Any(p => !float.IsFinite(p.LengthSquared())))
                throw new InvalidDataException("Bad vertex.");
            for (int i = 0; i < n; i++)
                uv[i] = new Vector2(r.ReadUInt16(), r.ReadUInt16()) / 65535;
            for (int i = 0; i < n; i++)
            {
                var v = new Vector3(r.ReadInt16(), r.ReadInt16(), r.ReadInt16());
                normals[i] = v.LengthSquared() > 0 ? Vector3.Normalize(v) : Vector3.UnitZ;
            }
            for (int i = 0; i < n; i++)
            {
                var v = new Vector3(r.ReadInt16(), r.ReadInt16(), r.ReadInt16());
                var nrm = normals[i];
                var t = v.LengthSquared() > 0
                    ? Vector3.Normalize(v)
                    : Vector3.Normalize(Vector3.Cross(nrm, Math.Abs(nrm.X) < .9f ? Vector3.UnitX : Vector3.UnitZ));
                tangents[i] = new(t, r.ReadInt16() < 0 ? -1 : 1);
            }
            byte[] bones = r.ReadBytes(n * 4),
                weights = r.ReadBytes(n * 4);
            if (bones.Any(b => b >= joints))
                throw new InvalidDataException("Unknown joint.");
            var lods = new int[3][];
            for (int l = 0; l < 3; l++)
            {
                int length = r.ReadInt32();
                if (length < 0 || length % 3 != 0 || length > 600000)
                    throw new InvalidDataException("Bad triangle count.");
                lods[l] = new int[length];
                for (int i = 0; i < length; i++)
                    if ((lods[l][i] = r.ReadUInt16()) >= n)
                        throw new InvalidDataException("Bad triangle.");
            }
            pieces[k] = new(
                name,
                slot,
                new(points, uv, bones, weights, lods[0])
                {
                    Normals = normals,
                    Tangents = tangents,
                    Coarse = [lods[1], lods[2]],
                }
            );
        }
        return pieces;
    }
}
