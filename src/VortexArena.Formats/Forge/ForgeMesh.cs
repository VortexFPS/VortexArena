using System.IO.Compression;
using System.Numerics;
using VortexArena.Formats.Iqm;
using VortexArena.Formats.Sidecars;
using VortexArena.Formats.Vfs;

namespace VortexArena.Formats.Forge;

public record ForgePart(Vector3[] Points, Vector2[] Uv, byte[] Bones, byte[] Weights, int[] Faces)
{
    public ushort[] BodyIds = [],
        Hidden = [];
    public Dictionary<string, (int Index, Vector3 Offset)[]> Targets = [];

    /// <summary>The shading basis the surface pictures were baked for. Null: smooth normals from the faces.</summary>
    public Vector3[]? Normals { get; init; }
    public Vector4[]? Tangents { get; init; }

    /// <summary>Triangles for the two distant levels of detail, over the same vertices.</summary>
    public int[][] Coarse { get; init; } = [];

    public static ForgePart Read(byte[] packed, int joints)
    {
        using var r = new BinaryReader(
            new GZipStream(new MemoryStream(packed), CompressionMode.Decompress)
        );
        int Count(int max)
        {
            int n = r.ReadInt32();
            return n >= 0 && n <= max
                ? n
                : throw new InvalidDataException("Bad Forge block length");
        }
        if (r.ReadUInt32() != 0x31505856)
            throw new InvalidDataException("Unknown Forge part");
        int n = Count(65535),
            count = Count(600000),
            hidden = Count(65535),
            shapes = Count(64);
        if (count == 0 || count % 3 != 0 || n == 0)
            throw new InvalidDataException();
        var p = new Vector3[n];
        var uv = new Vector2[n];
        for (int i = 0; i < n; i++)
            p[i] = new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        for (int i = 0; i < n; i++)
            uv[i] = new(r.ReadSingle(), r.ReadSingle());
        var part = new ForgePart(p, uv, r.ReadBytes(n * 4), r.ReadBytes(n * 4), new int[count])
        {
            BodyIds = new ushort[n],
            Hidden = new ushort[hidden],
        };
        if (part.Bones.Any(b => b >= joints))
            throw new InvalidDataException("Invalid joint");
        for (int i = 0; i < n; i++)
            part.BodyIds[i] = r.ReadUInt16();
        for (int i = 0; i < count; i++)
            part.Faces[i] = r.ReadUInt16();
        if (part.Faces.Any(v => v >= n))
            throw new InvalidDataException("Invalid triangle");
        for (int i = 0; i < hidden; i++)
            part.Hidden[i] = r.ReadUInt16();
        for (int i = 0; i < shapes; i++)
        {
            string key = "";
            while (r.ReadByte() is byte ch && ch != 0)
            {
                if (key.Length >= 32)
                    throw new InvalidDataException();
                key += (char)ch;
            }
            var deltas = part.Targets[key] = new (int, Vector3)[Count(n)];
            for (int j = 0; j < deltas.Length; j++)
            {
                int index = r.ReadUInt16();
                if (index >= n)
                    throw new InvalidDataException();
                deltas[j] = (
                    index,
                    new Vector3(r.ReadInt16(), r.ReadInt16(), r.ReadInt16()) / 1024
                );
            }
        }
        return part;
    }
}

public record ForgeLayer(string Slot, string Texture, ForgePart Part);

public sealed class ForgeMesh
{
    /// <summary>Whose animation groups, bone notes and voice every Forge character uses.</summary>
    public const string Donor = "models/player/erebus.iqm";

    /// <summary>That player's skeleton and motions with the arm twist corrected (kit/pack.py rig).</summary>
    public const string Skeleton = "forge/rig.iqm";

    /// <summary>Texture names of the baked surfaces: the plates, the garment below them and the gear on top.</summary>
    public const string Armor = "armor",
        Garment = "garment",
        Gear = "gear";
    public const string Signature = "Vortex Arena Player Forge";
    /// <summary>What a character with a hat of its own adds to <see cref="Signature"/>.</summary>
    public const string Hatted = ", hatted";
    /// <summary>Live counterparts of kit/torso.py hinges. The parent carries the
    /// pivot and the plate takes a fraction of the next spine joint's rotation.</summary>
    public static (string Next, float Share)? PlateHinge(string name) => name switch
    {
        "spine_high" => ("spine4", .3f),
        "spine_chest" => ("spine4", .6f),
        "spine_upper" => ("spine3", .8f),
        "spine_middle" => ("spine3", .5f),
        "spine_low" => ("spine3", .2f),
        "spine_base" => ("spine2", .5f),
        _ => null,
    };

    /// <summary>Live counterparts of kit/torso.py struts: the plate a piston is held by, the one it points at, and the
    /// point of that one in the bind pose.</summary>
    public static (string Low, string High, System.Numerics.Vector3 End)? Strut(string name) => name switch
    {
        "strut_front_L" => ("spine_low", "spine_upper", new(2.02f, -5.155f, 18.25f)),
        "strut_front_R" => ("spine_low", "spine_upper", new(-2.02f, -5.155f, 18.25f)),
        "strut_back_L" => ("spine_low", "spine_upper", new(2.02f, 3.295f, 18.25f)),
        "strut_back_R" => ("spine_low", "spine_upper", new(-2.02f, 3.295f, 18.25f)),
        _ => null,
    };

    public readonly IqmData Rig;
    public readonly byte[] Source;
    private readonly VirtualFileSystem _files;
    private readonly Dictionary<string, IqmFrame[]> _motions = [];
    private readonly Dictionary<string, ForgePart> _cache = [];
    private readonly Dictionary<string, ForgeKit> _kits = [],
        _extras = [];
    private readonly Dictionary<string, ForgeKitInfo> _infos;
    private readonly ForgeShape _shape;
    private Matrix4x4[]? _stood; // from the bind pose to the one the human's wardrobe was made in

    public ForgeMesh(VirtualFileSystem files)
    {
        _files = files;
        Rig = IqmReader.Read(Source = files.ReadBytes(Skeleton));
        _shape = new(Rig);
        _infos = ForgeLook.ReadKits(files);
    }

    // Reads these outfit files, or takes them from the shelf. Only they stay there.
    private ForgeKit?[] Take(Dictionary<string, ForgeKit> shelf, params string[] ids)
    {
        foreach (string id in shelf.Keys.Except(ids).ToArray())
            shelf.Remove(id);
        return ids.Select(id =>
            {
                if (id != "" && !shelf.ContainsKey(id))
                    shelf[id] = ForgeKit.Read(
                        _files.ReadBytes($"forge/{id}.vfk"),
                        Rig.Joints.Length,
                        name => _files.ReadBytes($"forge/{name}.vfk")
                    );
                return shelf.GetValueOrDefault(id);
            })
            .ToArray();
    }

    /// <summary>The outfit files a design wears.</summary>
    public ForgeOutfit Outfit(ForgeDesign d)
    {
        string frame = d.Pick("Body") == "female" ? "_f" : "_m",
            suit = d.Pick("Undersuit");
        string[] ids = ForgeKit.Slots.Select(d.Pick).ToArray();
        var kits = Take(_kits, [.. ids.Select(id => id == "" ? "" : id + frame), suit + frame + "_suit"]);
        return new(new(ForgeKit.Slots, ForgeKit.Tiles, ids, kits[..^1]), suit, kits[^1]!, frame);
    }

    /// <summary>The gear a design carries. One size fits every body.</summary>
    public ForgeSheet Extras(ForgeDesign d)
    {
        string[] ids = ForgeKit
            .Extras.Select(slot => _infos.GetValueOrDefault(d.Pick(slot))?.Slot == slot ? d.Pick(slot) : "")
            .ToArray();
        return new(ForgeKit.Extras, ForgeKit.ExtraTiles, ids, Take(_extras, ids));
    }

    // How far armour presses the cloth under it at most, in model units (27 mm each). DEEPEST in kit/clear.py.
    private const float Press = 1.6f;

    /// <summary>
    /// Cloth under a plate moves with the plate, not with the muscles below, and lies a little deeper; towards
    /// the plate's border and at the joints it keeps its own. The change happens in the pose the outfits were made
    /// in, where the cloth fits, so the new weights need new places in the bind pose too.
    /// </summary>
    private static ForgePart Hold(ForgePart part, List<ForgeHold> grip, int from, Matrix4x4[] pose)
    {
        var points = (Vector3[])part.Points.Clone();
        var normals = (Vector3[])part.Normals!.Clone();
        var tangents = (Vector4[])part.Tangents!.Clone();
        byte[] bones = (byte[])part.Bones.Clone(),
            weights = (byte[])part.Weights.Clone();
        var share = new float[pose.Length];
        foreach (
            var held in grip.Where(h => h.Vertex >= from && h.Vertex < from + points.Length)
                .GroupBy(h => h.Vertex - from)
        )
        {
            int i = held.Key;
            float total = held.Sum(h => h.Amount) / 255f,
                scale = Math.Max(total, 1);
            Array.Clear(share);
            for (int k = i * 4; k < i * 4 + 4; k++)
                share[part.Bones[k]] += part.Weights[k] / 255f * (1 - total / scale);
            foreach (var h in held)
            {
                float amount = h.Amount / 255f / scale;
                share[h.A] += amount * h.Share / 255f;
                share[h.B] += amount * (255 - h.Share) / 255f;
            }
            var top = Enumerable
                .Range(0, share.Length)
                .Where(j => share[j] > .002f)
                .OrderByDescending(j => share[j])
                .Take(4)
                .ToArray();
            float sum = top.Sum(j => share[j]);
            int left = 255;
            for (int k = 3; k >= 0; k--)
            {
                int w = k >= top.Length ? 0
                    : k == 0 ? left
                    : (int)MathF.Round(share[top[k]] / sum * 255);
                bones[i * 4 + k] = (byte)(k < top.Length ? top[k] : 0);
                weights[i * 4 + k] = (byte)w;
                left -= w;
            }
            Matrix4x4 Blend(byte[] b, byte[] w)
            {
                var m = new Matrix4x4();
                for (int k = i * 4; k < i * 4 + 4; k++)
                    m += pose[b[k]] * (w[k] / 255f);
                return m;
            }
            var old = Blend(part.Bones, part.Weights);
            if (!Matrix4x4.Invert(Blend(bones, weights), out var back))
                continue;
            var move = old * back;
            Vector3 Turn(Vector3 v)
            {
                var w = Vector3.TransformNormal(v, move);
                return w.LengthSquared() > 1e-15f ? Vector3.Normalize(w) : Vector3.UnitZ;
            }
            var t = part.Tangents[i];
            normals[i] = Turn(part.Normals[i]);
            tangents[i] = new(Turn(new(t.X, t.Y, t.Z)), t.W);
            float press = Press * held.Max(h => h.Press) / 255f;
            points[i] = Vector3.Transform(points[i], move) - normals[i] * press;
        }
        return part with
        {
            Points = points,
            Normals = normals,
            Tangents = tangents,
            Bones = bones,
            Weights = weights,
        };
    }

    private void Equip(ForgeDesign d, List<ForgeLayer> result)
    {
        var outfit = Outfit(d);
        var under = new bool[outfit.Suit.Pieces.Sum(p => p.Part.Points.Length)];
        var grip = new List<ForgeHold>();
        bool bare = _infos.GetValueOrDefault(d.Pick("Helmet"))?.Class == ForgeCatalog.Head;
        bool Taken(string by) => by == ForgeCatalog.Head ? bare : d.Pick(by) != "";
        for (int slot = 0; slot < outfit.Kits.Length; slot++)
        {
            if (outfit.Kits[slot] is not { } kit)
                continue;
            for (int i = 0; i < Math.Min(under.Length, kit.Cover.Length); i++)
                under[i] |= (kit.Cover[i] >> slot & 1) != 0;
            if (slot < kit.Grip.Length)
                grip.AddRange(kit.Grip[slot]);
            var yields = _infos[outfit.Ids[slot]].Yields;
            foreach (var piece in kit.Pieces)
                if (
                    piece.Slot == slot
                    && yields?.Any(y => Taken(y.Key) && y.Value.Any(piece.Name.StartsWith)) != true
                )
                    result.Add(new(ForgeKit.Slots[slot], Armor, _shape.Fit(piece.Part, d, slot == 0)));
        }
        int first = 0;
        foreach (var half in outfit.Suit.Pieces)
        {
            var part = half.Part;
            int from = first;
            // Cloth that can never be seen under a plate only costs time and pokes through it.
            int[] Seen(int[] faces)
            {
                var kept = new List<int>(faces.Length);
                for (int i = 0; i < faces.Length; i += 3)
                    if (
                        !(
                            under[from + faces[i]]
                            && under[from + faces[i + 1]]
                            && under[from + faces[i + 2]]
                        )
                    )
                    {
                        kept.Add(faces[i]);
                        kept.Add(faces[i + 1]);
                        kept.Add(faces[i + 2]);
                    }
                return kept.ToArray();
            }
            part = Hold(part, grip, from, outfit.Suit.Pose);
            first += part.Points.Length;
            result.Add(
                new(
                    "Undersuit",
                    Garment,
                    _shape.Fit(part, d, false) with
                    {
                        Faces = Seen(part.Faces),
                        Coarse = part.Coarse.Select(Seen).ToArray(),
                    }
                )
            );
        }
    }

    // Puts the gear on. It was made for no outfit in particular: every piece moves along its own axis until it
    // rests on what is there.
    private void Carry(ForgeDesign d, List<ForgeLayer> result)
    {
        var gear = Extras(d);
        var worn = result.Select(l => l.Part).ToArray();
        for (int slot = 0; slot < gear.Kits.Length; slot++)
        {
            if (gear.Kits[slot] is not { } kit)
                continue;
            var seats = (_infos[gear.Ids[slot]].Seats ?? []).Select(s => (Seat: s, Move: Settle(worn, s))).ToArray();
            foreach (var piece in kit.Pieces)
            {
                var part = piece.Part;
                var (_, move) = seats
                    .Where(s => piece.Name.StartsWith(s.Seat.Piece) && piece.Name.EndsWith(s.Seat.Side))
                    .MaxBy(s => s.Seat.Piece.Length);
                if (move != Vector3.Zero)
                    part = part with { Points = part.Points.Select(p => p + move).ToArray() };
                result.Add(new(ForgeKit.Extras[slot], Gear, part));
            }
        }
    }

    // How far a piece of gear has to move. Its footprint is a disc of samples; each finds the outermost surface.
    private static Vector3 Settle(ForgePart[] worn, ForgeSeat seat)
    {
        Vector3 at = new(seat.At[0], seat.At[1], seat.At[2]),
            up = Vector3.Normalize(new(seat.Out[0], seat.Out[1], seat.Out[2])),
            right = Vector3.Normalize(Vector3.Cross(up, Math.Abs(up.Z) < .9f ? Vector3.UnitZ : Vector3.UnitX)),
            ahead = Vector3.Cross(right, up);
        const int samples = 61;
        var spots = new Vector2[samples];
        for (int i = 0; i < samples; i++)
        {
            float angle = i * 2.39996f;
            spots[i] = seat.Reach * MathF.Sqrt((i + .5f) / samples) * new Vector2(MathF.Cos(angle), MathF.Sin(angle));
        }
        var heights = new float[samples];
        Array.Fill(heights, float.NegativeInfinity);
        foreach (var part in worn)
        {
            var flat = new Vector3[part.Points.Length];
            for (int i = 0; i < flat.Length; i++)
            {
                var v = part.Points[i] - at;
                flat[i] = new(Vector3.Dot(v, right), Vector3.Dot(v, ahead), Vector3.Dot(v, up));
            }
            for (int f = 0; f < part.Faces.Length; f += 3)
            {
                Vector3 a = flat[part.Faces[f]],
                    b = flat[part.Faces[f + 1]],
                    c = flat[part.Faces[f + 2]],
                    low = Vector3.Min(a, Vector3.Min(b, c)),
                    high = Vector3.Max(a, Vector3.Max(b, c));
                if (low.X > seat.Reach || high.X < -seat.Reach || low.Y > seat.Reach || high.Y < -seat.Reach)
                    continue;
                float area = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
                if (Math.Abs(area) < 1e-9f)
                    continue;
                for (int i = 0; i < samples; i++)
                {
                    var p = spots[i];
                    float v = ((p.X - a.X) * (c.Y - a.Y) - (p.Y - a.Y) * (c.X - a.X)) / area,
                        w = ((b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X)) / area;
                    if (v >= 0 && w >= 0 && v + w <= 1)
                        heights[i] = Math.Max(heights[i], a.Z + v * (b.Z - a.Z) + w * (c.Z - a.Z));
                }
            }
        }
        float[] found = heights.Where(float.IsFinite).OrderDescending().ToArray();
        if (found.Length == 0)
            return Vector3.Zero;
        float rest = found[(int)MathF.Round(Math.Clamp(seat.Rest, 0, 1) * (found.Length - 1))];
        return up * Math.Clamp(rest, -seat.Most, seat.Most);
    }

    public List<ForgeLayer> Dress(ForgeDesign d, List<ForgeLayer>? imported = null)
    {
        var result = new List<ForgeLayer>();
        var used = new HashSet<string>();
        ForgePart Load(string id)
        {
            used.Add(id);
            if (!_cache.TryGetValue(id, out var p))
                _cache[id] = p = ForgePart.Read(
                    _files.ReadBytes($"forge/{id}.vxp"),
                    Rig.Joints.Length
                );
            return p;
        }
        void Wear(string slot, string id, string texture)
        {
            var p = Load(id);
            Vector3[] points = (Vector3[])p.Points.Clone();
            foreach (var (setting, offsets) in p.Targets)
            {
                float value = d.Amount(setting);
                if (value != 0)
                    foreach (var (i, delta) in offsets)
                        points[i] += delta * value;
            }
            var worn = _shape.Fit(p with { Points = points }, d, false);
            float tall = d.Amount("Height") * 2.2f;
            if (tall != 0)
                for (int i = 0; i < worn.Points.Length; i++)
                    worn.Points[i].Z += tall * Math.Clamp((worn.Points[i].Z - 26) / 12, 0, 1);
            _stood ??= ForgeShading.ReadPose(_files.ReadBytes("forge/human.pose"), Rig.Joints.Length);
            result.Add(new(slot, texture, ForgeShading.Smooth(worn, _stood)));
        }
        if (imported != null)
        {
            foreach (var layer in imported)
                if (!d.Hidden.Contains(layer.Slot))
                    result.Add(
                        layer with
                        {
                            Part = layer.Part with
                            {
                                Points = (Vector3[])layer.Part.Points.Clone(),
                            },
                        }
                    );
            if (result.Count == 0)
                throw new InvalidDataException("Keep at least one surface visible.");
        }
        else if (d.Human)
        {
            Wear("Iris", "low_poly", d.Pick("Iris") is { Length: > 0 } eye ? eye : "eye_green");
            foreach (
                string slot in new[]
                {
                    "Brows",
                    "Lashes",
                    "Beard",
                    "Teeth",
                    "Hair",
                    "Suit",
                    "Top",
                    "Bottom",
                    "Glasses",
                    "Gloves",
                    "Shoes",
                    "Hat",
                    "Mask",
                    "Horns",
                }
            )
                if (d.Pick(slot) is { Length: > 0 } id && !_infos.ContainsKey(id))
                    Wear(slot, id, id.Split("__")[0]);
            var hide = result.SelectMany(l => l.Part.Hidden).ToHashSet();
            Wear("Skin", "human", d.Pick("Skin") is { Length: > 0 } skin ? skin : "skin17");
            var skinLayer = result[^1];
            result.RemoveAt(result.Count - 1);
            FitLayers(result, skinLayer.Part, hide);
            ForgeHat.Cover(result, skinLayer.Part, d.Amount("Height") * 2.2f);
            SplitBody(skinLayer, hide, d, result);
        }
        else
            Equip(d, result);
        foreach (string id in _cache.Keys.Except(used).ToArray())
            _cache.Remove(id);
        Carry(d, result);
        ForgeGear.Attach(result, d, Rig);
        foreach (var (_, texture, part) in result)
        {
            if (texture is Armor or Garment or Gear || part.Normals != null)
                continue;
            for (int i = 0; i < part.Points.Length; i++)
            {
                ref Vector3 v = ref part.Points[i];
                string joint = Rig.Joints[part.Bones[i * 4]].Name;
                float bulk = 1 + .16f * d.Amount("Bulk");
                if (joint.StartsWith("upperarm") || joint.StartsWith("forearm"))
                {
                    float z = 27 - Math.Abs(v.X) * .08f;
                    v.Z = z + (v.Z - z) * bulk;
                    v.Y = 1 + (v.Y - 1) * bulk;
                }
                if (joint.StartsWith("upperleg") || joint.StartsWith("lowerleg"))
                {
                    float x = MathF.CopySign(5, v.X);
                    v.X = x + (v.X - x) * bulk;
                    v.Y = 1 + (v.Y - 1) * bulk;
                }
                // Keep hands on the weapon and soles on the floor.
                v.X *= 1 + .16f * d.Amount("Width") * Math.Clamp((25 - Math.Abs(v.X)) / 14, 0, 1);
                v.Z += d.Amount("Height") * Math.Clamp((v.Z - 26) / 12, 0, 1) * 2.2f;
            }
        }
        return result;
    }

    // Garments of different makers on one body, on the fitted copy. One of them has no mask for the body below it.
    private static void FitLayers(List<ForgeLayer> layers, ForgePart body, HashSet<ushort> hide)
    {
        if (layers.Any(l => l.Texture == "toigo_fisherman_sweater"))
        {
            for (int i = 0; i < body.Points.Length; i++)
            {
                var v = body.Points[i];
                float x = Math.Abs(v.X);
                if (x < 27 && v.Z > (x < 8 ? 11 : 18) && v.Z < (x < 4 ? 28 : 31))
                    hide.Add(body.BodyIds[i]);
            }
        }
        // These two tees mask the torso up to the armpit seam but leave the rear deltoid inside the short sleeves.
        float sleeve = layers.Any(l => l.Texture == "male_casualsuit06") ? 12.6f
            : layers.Any(l => l.Texture == "male_casualsuit04") ? 11.2f
            : 0;
        if (sleeve > 0)
        {
            for (int i = 0; i < body.Points.Length; i++)
            {
                var v = body.Points[i];
                float x = Math.Abs(v.X);
                if (x >= 8.5f && x < sleeve && v.Z > 22.8f)
                    hide.Add(body.BodyIds[i]);
            }
        }

        int Worn(params string[] slots) => layers.FindIndex(l => slots.Contains(l.Slot));
        int top = Worn("Top"),
            legs = Worn("Bottom", "Suit"),
            shoes = Worn("Shoes");
        if (top >= 0 && legs >= 0)
            Meet(layers, top, legs, -6, 18, 0);
        if (legs >= 0 && shoes >= 0)
            foreach (int side in new[] { -1, 1 })
                Meet(layers, legs, shoes, -26, -2, side);
    }

    // Two garments that overlap, a shirt and trousers or trousers and boots, were never made for each other. Whichever
    // is the wider one goes on the outside. The other is pulled in where it would show through, and ends a little way
    // under the edge. `side` is 0 for the waist, otherwise which leg.
    private static void Meet(List<ForgeLayer> layers, int upper, int lower, float from, float to, int side)
    {
        const int turns = 40;
        const float step = .4f,
            gap = .12f,
            most = .9f;
        int rows = (int)((to - from) / step) + 1;
        // Along the shin the middle runs from the knee to the ankle of the rig.
        Vector2 Middle(float z) =>
            side == 0 ? new(0, 1.2f) : Vector2.Lerp(new(side * 5.8f, .8f), new(side * 8.3f, 3.2f), Math.Clamp((z + 8.2f) / -17.4f, 0, 1));
        bool Find(Vector3 v, out int cell, out float far)
        {
            var d = new Vector2(v.X, v.Y) - Middle(v.Z);
            far = d.Length();
            int row = (int)MathF.Floor((v.Z - from) / step),
                turn = Math.Clamp((int)((MathF.Atan2(d.Y, d.X) / MathF.Tau + .5f) * turns), 0, turns - 1);
            cell = row * turns + turn;
            return row >= 0 && row < rows && (side == 0 ? Math.Abs(v.X) < 9 : v.X * side > 0);
        }
        // How far out a garment reaches, by height and direction. Zero where it is not.
        float[] Reach(ForgePart p)
        {
            var reach = new float[rows * turns];
            for (int i = 0; i < p.Faces.Length; i += 3)
            {
                Vector3 a = p.Points[p.Faces[i]],
                    b = p.Points[p.Faces[i + 1]],
                    c = p.Points[p.Faces[i + 2]];
                for (int k = 0; k <= 4; k++)
                for (int j = 0; j <= 4 - k; j++)
                    if (Find(a + (b - a) * (k * .25f) + (c - a) * (j * .25f), out int cell, out float far))
                        reach[cell] = Math.Max(reach[cell], far);
            }
            return reach;
        }
        float[] above = Reach(layers[upper].Part),
            below = Reach(layers[lower].Part);
        int[] hem = new int[turns],
            rim = new int[turns];
        int wider = 0,
            both = 0;
        for (int t = 0; t < turns; t++)
        {
            (hem[t], rim[t]) = (rows, -1);
            for (int r = 0; r < rows; r++)
            {
                float a = above[r * turns + t],
                    b = below[r * turns + t];
                if (a > 0)
                    hem[t] = Math.Min(hem[t], r);
                if (b > 0)
                    rim[t] = r;
                if (a > 0 && b > 0)
                    (wider, both) = (wider + (a > b ? 1 : 0), both + 1);
            }
        }
        if (both == 0)
            return;
        bool over = 2 * wider >= both;
        var outer = over ? above : below;
        int inner = over ? lower : upper;
        var part = layers[inner].Part;
        var deep = new bool[part.Points.Length];
        for (int i = 0; i < deep.Length; i++)
        {
            ref var v = ref part.Points[i];
            if (!Find(v, out int cell, out float far))
                continue;
            int turn = cell % turns,
                under = over ? cell / turns - hem[turn] : rim[turn] - cell / turns;
            float limit = outer[cell] - gap;
            deep[i] = under > 3 && outer[cell] > 0;
            // What stands out much further, like the toe of a shoe, is meant to.
            if (outer[cell] == 0 || far <= limit || far > limit + most)
                continue;
            var middle = Middle(v.Z);
            var at = middle + (new Vector2(v.X, v.Y) - middle) * (limit / far);
            (v.X, v.Y) = (at.X, at.Y);
        }
        var faces = new List<int>(part.Faces.Length);
        for (int i = 0; i < part.Faces.Length; i += 3)
            if (!(deep[part.Faces[i]] && deep[part.Faces[i + 1]] && deep[part.Faces[i + 2]]))
                faces.AddRange(part.Faces.AsSpan(i, 3));
        layers[inner] = layers[inner] with { Part = part with { Faces = faces.ToArray() } };
    }

    private static void SplitBody(
        ForgeLayer skin,
        HashSet<ushort> hide,
        ForgeDesign d,
        List<ForgeLayer> layers
    )
    {
        var groups = new Dictionary<string, List<int>>();
        ForgePart p = skin.Part;
        bool Hidden(int i) => hide.Contains(p.BodyIds[i]);
        for (int i = 0; i < p.Faces.Length; i += 3)
        {
            int a = p.Faces[i],
                b = p.Faces[i + 1],
                c = p.Faces[i + 2];
            if (Hidden(a) && Hidden(b) && Hidden(c))
                continue;
            var v = (p.Points[a] + p.Points[b] + p.Points[c]) / 3;
            float x = Math.Abs(v.X);
            string slot = "Skin";
            if (
                v.Z > 9
                && v.Z < (d.Pick("Under top") == "High collar" ? 29 : 26)
                && x < (d.Pick("Under top") == "Long sleeve" ? 28 : 7.7)
            )
                slot = "Under top";
            if (
                v.Z <= 9
                && v.Z
                    > (
                        d.Pick("Under bottom") switch
                        {
                            "Leggings" => -21,
                            "Cycling" => -4,
                            _ => 2,
                        }
                    )
            )
                slot = "Under bottom";
            if (
                d.Pick("Socks") != ""
                && v.Z
                    < (
                        d.Pick("Socks") switch
                        {
                            "High" => -10,
                            "Crew" => -15,
                            _ => -20,
                        }
                    )
            )
                slot = "Socks";
            if (
                d.Pick("Markings") is { Length: > 0 } mark
                && v.Y < 0
                && (
                    mark switch
                    {
                        "Stripe" => v.Z > 32 && Math.Abs(v.X - 1) < .45f,
                        "Circuit" => v.Z > 30 && v.Z < 35 && Math.Abs(x - 2) < .38f,
                        _ => Math.Abs(v.Z - 33 + x * .3f) < .56f && x > .65f,
                    }
                )
            )
                slot = "Markings";
            if (!groups.TryGetValue(slot, out var list))
                groups[slot] = list = [];
            list.Add(a);
            list.Add(b);
            list.Add(c);
        }
        foreach (var (slot, faces) in groups)
            layers.Add(new(slot, slot == "Skin" ? skin.Texture : "fabric", Compact(p, faces)));
    }

    private static ForgePart Compact(ForgePart p, List<int> faces)
    {
        var map = new Dictionary<int, int>();
        foreach (int i in faces)
            map.TryAdd(i, map.Count);
        var keys = map.Keys;
        return new(
            keys.Select(i => p.Points[i]).ToArray(),
            keys.Select(i => p.Uv[i]).ToArray(),
            keys.SelectMany(i => p.Bones[(4 * i)..(4 * i + 4)]).ToArray(),
            keys.SelectMany(i => p.Weights[(4 * i)..(4 * i + 4)]).ToArray(),
            faces.Select(i => map[i]).ToArray()
        )
        {
            Normals = p.Normals is { } normals ? keys.Select(i => normals[i]).ToArray() : null,
            Tangents = p.Tangents is { } tangents ? keys.Select(i => tangents[i]).ToArray() : null,
        };
    }

    public IqmData Assemble(
        List<ForgeLayer> layers,
        Func<ForgeLayer, string> material,
        string moves = "",
        int level = 0
    )
    {
        if (!_motions.TryGetValue(moves, out var frames))
            _motions[moves] = frames = ForgeMotion.Style(
                Rig,
                FrameGroups.Parse(_files.ReadText(Donor + ".framegroups")),
                moves
            );
        var meshes = new List<IqmMesh>();
        int count = layers.Sum(l => l.Part.Points.Length);
        var xyz = new List<Vector3>(count);
        var uv = new List<Vector2>(count);
        var triangles = new List<int>(level == 0 ? layers.Sum(l => l.Part.Faces.Length) : 0);
        var bones = new List<byte>(4 * count);
        var weights = new List<byte>(4 * count);
        var normals = new Vector3[count];
        var tangents = new Vector4[count];
        foreach (var group in layers.GroupBy(material))
        {
            int start = xyz.Count,
                first = triangles.Count;
            foreach (var layer in group)
            {
                var part = layer.Part;
                int[] faces =
                    level == 0 ? part.Faces
                    : part.Coarse.Length > 0 ? part.Coarse[level - 1]
                    : Simplify(part, layer.Slot == "Hat" ? ForgeHat.Cell(level) : level == 1 ? .48f : 1.1f);
                for (int i = 0; i < faces.Length; i += 3)
                {
                    // Source triangles are counterclockwise. IQM and Godot use clockwise winding.
                    triangles.Add(xyz.Count + faces[i]);
                    triangles.Add(xyz.Count + faces[i + 2]);
                    triangles.Add(xyz.Count + faces[i + 1]);
                }
                // Layers have disjoint indices. Never rebuild a baked tangent frame, even
                // if an imported layer in the same material needs generated normals.
                if (part.Normals != null && part.Tangents != null)
                {
                    part.Normals.CopyTo(normals, xyz.Count);
                    part.Tangents.CopyTo(tangents, xyz.Count);
                }
                else
                    CalculateBasis(part, faces, normals.AsSpan(xyz.Count), tangents.AsSpan(xyz.Count));
                xyz.AddRange(part.Points);
                uv.AddRange(part.Uv);
                bones.AddRange(part.Bones);
                weights.AddRange(part.Weights);
            }
            meshes.Add(
                new(
                    $"part{meshes.Count}",
                    group.Key,
                    start,
                    xyz.Count - start,
                    first / 3,
                    (triangles.Count - first) / 3
                )
            );
        }
        return new IqmData
        {
            Version = 2,
            Comment = layers.Exists(l => l.Slot == "Hat") ? Signature + Hatted : Signature,
            Joints = Rig.Joints,
            Poses = Rig.Poses,
            Frames = frames,
            Anims = Rig.Anims,
            Meshes = meshes.ToArray(),
            Positions = xyz.ToArray(),
            TexCoords = uv.ToArray(),
            Normals = normals,
            Tangents = tangents,
            BlendIndexes = bones.ToArray(),
            BlendWeights = weights.ToArray(),
            VertexCount = xyz.Count,
            Triangles = triangles.ToArray(),
        };
    }

    private static void CalculateBasis(
        ForgePart part, int[] faces, Span<Vector3> normals, Span<Vector4> tangents
    )
    {
        var du = new Vector3[part.Points.Length];
        var dv = new Vector3[part.Points.Length];
        for (int i = 0; i < faces.Length; i += 3)
        {
            int a = faces[i],
                b = faces[i + 1],
                c = faces[i + 2];
            var e = part.Points[b] - part.Points[a];
            var f = part.Points[c] - part.Points[a];
            var u = part.Uv[b] - part.Uv[a];
            var v = part.Uv[c] - part.Uv[a];
            int sign = Math.Sign(u.X * v.Y - u.Y * v.X);
            var n = Vector3.Cross(e, f);
            var s = sign * (e * v.Y - f * u.Y);
            var t = sign * (f * u.X - e * v.X);
            normals[a] += n;
            normals[b] += n;
            normals[c] += n;
            du[a] += s;
            du[b] += s;
            du[c] += s;
            dv[a] += t;
            dv[b] += t;
            dv[c] += t;
        }
        for (int i = 0; i < part.Points.Length; i++)
        {
            Vector3 n = normals[i] =
                normals[i].LengthSquared() > 1e-15f ? Vector3.Normalize(normals[i]) : Vector3.UnitZ;
            Vector3 t = du[i] - n * Vector3.Dot(n, du[i]);
            if (t.LengthSquared() < 1e-14f)
                t = Vector3.Cross(n, Math.Abs(n.X) < .9f ? Vector3.UnitX : Vector3.UnitZ);
            tangents[i] = new(
                Vector3.Normalize(t),
                Vector3.Dot(Vector3.Cross(n, t), dv[i]) < 0 ? -1 : 1
            );
        }
    }

    // Merge the vertices of each grid cell that follow the same joint.
    private static int[] Simplify(ForgePart part, float cell)
    {
        var clusters = new Dictionary<(int, int, int, byte), int>();
        int Cluster(int index)
        {
            var p = Vector3.Round(part.Points[index] / cell);
            var key = ((int)p.X, (int)p.Y, (int)p.Z, part.Bones[index * 4]);
            clusters.TryAdd(key, index);
            return clusters[key];
        }
        var faces = new List<int>();
        for (int i = 0; i < part.Faces.Length; i += 3)
        {
            int a = Cluster(part.Faces[i]),
                b = Cluster(part.Faces[i + 1]),
                c = Cluster(part.Faces[i + 2]);
            if (a != b && a != c && b != c)
                faces.AddRange([a, b, c]);
        }
        return faces.Count > 0 ? faces.ToArray() : part.Faces[..3];
    }
}
