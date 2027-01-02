using Godot;
using VortexArena.Formats.Forge;
using VortexArena.Formats.Vfs;
using VortexArena.Game.Loaders;
using Vec = System.Numerics.Vector3;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// Paints the current look and keeps only that resident. <see cref="Prepare"/> and <see cref="Encode"/> may run
/// off the frame thread; <see cref="Upload"/> makes the preview materials from the same bytes on the frame thread.
/// </summary>
internal sealed class ForgePaint(VirtualFileSystem files) : IDisposable
{
    /// <summary>One finished kit material: the painted pictures and, once shown, what the studio draws.</summary>
    private sealed class Coat(string key, ForgePicture picture)
    {
        public readonly string Key = key;
        public readonly ForgePicture Picture = picture;
        public List<(string Suffix, Image Image)>? Images;
        public ShaderMaterial? Material;

        /// <summary>Paints the same again with twice the texels; null once that is done.</summary>
        public Func<CancellationToken, ForgePicture>? Large;
    }

    private sealed record Base(string Key, ForgeMaps Maps, Vec[] Places);

    /// <summary>One baked surface: its pictures as they were made, and painted.</summary>
    private sealed class Sheet
    {
        public Base? Ground;
        public Coat? Coat;
    }

    private readonly Sheet _plates = new(),
        _cloth = new(),
        _gear = new();
    private readonly Dictionary<string, Coat> _coats = [];
    private readonly List<Coat> _shown = [];
    private record Finish(
        string Texture,
        string Ink,
        bool Team,
        string Pattern,
        string SurfaceFinish,
        string Slot,
        string Locks = "",
        byte Band = 0
    );

    private record Surface(
        int Width,
        int Height,
        byte[] Pixels,
        byte[]? Mask,
        byte[]? Glow,
        byte[]? Gloss,
        bool Cut,
        byte[]? Orm = null,
        byte[]? Normal = null,
        byte[]? Levels = null,
        byte Band = 0
    );

    private Dictionary<Finish, Surface> _surfaces = [];
    private Dictionary<Finish, Material> _preview = [];
    private readonly Dictionary<string, Finish> _names = [];
    private Color _teamColor;
    public Dictionary<string, Image> Imported = [];

    private static byte Byte(float v) => (byte)Math.Clamp((int)v, 0, 255);

    internal static (int Size, byte[] Grey) Decode(byte[] packed)
    {
        using var img = new Image();
        var error = packed[0] == 'R' ? img.LoadWebpFromBuffer(packed) : img.LoadJpgFromBuffer(packed);
        if (error != Error.Ok)
            throw new InvalidDataException("An outfit picture cannot be read.");
        img.Convert(Image.Format.L8);
        return (img.GetWidth(), img.GetData());
    }

    // Kits are expensive to unpack and paint, so each stage is kept until something it depends on changes:
    // sliders that only move vertices repaint nothing, a new colour does not decode anything.
    private Coat Dress(
        Sheet sheet,
        ForgeDesign d,
        ForgeOutfit? outfit,
        ForgeSheet gear,
        IReadOnlyDictionary<string, ForgeKitInfo> kits
    )
    {
        string worn =
            sheet == _gear
                ? string.Join(',', gear.Ids)
                : string.Join(',', outfit!.Ids) + "/" + outfit.Frame + "/" + outfit.SuitId;
        string? look = sheet == _gear ? ForgeLook.GearLook(outfit) : null;
        string key = System.Text.Json.JsonSerializer.Serialize(
            new object?[]
            {
                worn,
                look,
                d.Colors.OrderBy(c => c.Key),
                d.Team.Order(),
                d.Pick("Pattern"),
                d.Pick("Finish"),
                ForgeLook.Coverage(d),
                sheet == _plates ? $"{d.Pick("Badge")}/{d.Pick("Badge place")}/{d.Pick("Markings")}/{d.Amount("Number")}" : "",
                d.Amount("Wear"),
                d.Amount("Seed"),
            }
        );
        if (sheet.Coat?.Key == key)
            return sheet.Coat;
        if (sheet.Ground?.Key != worn)
        {
            sheet.Ground = null;
            var (maps, places) =
                sheet == _cloth ? ForgeLook.Garment(outfit!, Decode)
                : ForgeLook.Sheet(sheet == _gear ? gear : outfit!.Plates, Decode);
            sheet.Ground = new(worn, maps, places);
        }
        var inks = ForgeLook.Inks(
            sheet == _cloth ? ForgeMesh.Garment
                : sheet == _gear ? ForgeMesh.Gear
                : ForgeMesh.Armor,
            outfit,
            gear,
            kits,
            d
        );
        var (_, surface, points) = sheet.Ground;
        var stencils =
            sheet == _plates
                ? ForgeDecal.Of(outfit!.Plates, kits, inks, d, outfit.Frame == "_f", (int)Math.Sqrt(surface.Slot.Length))
                : null;
        var coat = sheet.Coat = new(key, ForgeLook.Paint(surface, points, inks, d, stencils: stencils));
        if (sheet != _cloth)
            coat.Large = stop => ForgeLook.Paint(surface, points, inks, d, true, stop, stencils);
        return coat;
    }

    private (Coat Coat, CancellationTokenSource Stop, Task<List<(string Suffix, Image Image)>> Task)? _larger;

    // Four times the texels want a card with memory of its own.
    private static readonly Lazy<bool> Roomy = new(
        () => RenderingServer.GetVideoAdapterType() == RenderingDevice.DeviceType.DiscreteGpu
    );

    /// <summary>One step towards a sharper studio: paints the plates and gear on show again with twice the texels in the
    /// background, then swaps the pictures one per call. Call it once a frame while nothing else is being made; true
    /// while there is something left to do. Frame thread.</summary>
    public bool Sharpen()
    {
        if (_larger is { } job)
        {
            if (!job.Task.IsCompleted)
                return true;
            bool useful =
                job.Task.IsCompletedSuccessfully
                && (job.Coat == _plates.Coat || job.Coat == _gear.Coat)
                && !job.Stop.IsCancellationRequested;
            if (useful && job.Task.Result is { Count: > 0 } left)
            {
                var (suffix, image) = left[^1];
                left.RemoveAt(left.Count - 1);
                using var texture = ImageTexture.CreateFromImage(image);
                job.Coat.Material!.SetShaderParameter(Uniform(suffix), texture);
                if (suffix == "_orm")
                    job.Coat.Material.SetShaderParameter(ForgeSkinShader.OrmKind, texture);
                image.Dispose();
                return true;
            }
            if (useful)
                job.Coat.Large = null;
            else if (job.Task.IsCompletedSuccessfully)
                foreach (var (_, image) in job.Task.Result)
                    image.Dispose();
            else if (job.Task.Exception is { } fault && !job.Stop.IsCancellationRequested)
            {
                GD.PushWarning(fault.ToString());
                job.Coat.Large = null;
            }
            job.Stop.Dispose();
            _larger = null;
        }
        if (
            !Roomy.Value
            || _coats.Values.FirstOrDefault(c => c is { Large: not null, Material: not null })
                is not { Large: { } paint } coat
        )
            return false;
        var stop = new CancellationTokenSource();
        _larger = (coat, stop, Task.Run(() => Pictures(paint(stop.Token), true), stop.Token));
        return true;
    }

    // The material keeps its textures and the mesh its material, as long as they are drawn. Letting go of them here
    // frees a replaced set of large pictures at once instead of whenever memory is next swept. Frame thread.
    private void Release(bool all)
    {
        for (int i = _shown.Count - 1; i >= 0; i--)
        {
            var coat = _shown[i];
            if (!all && (coat == _plates.Coat || coat == _cloth.Coat || coat == _gear.Coat))
                continue;
            coat.Material!.Dispose();
            coat.Material = null;
            _shown.RemoveAt(i);
        }
    }

    public void Dispose()
    {
        Interrupt();
        Release(true);
        foreach (var coat in _coats.Values)
        {
            if (coat.Material is { } mat && GodotObject.IsInstanceValid(mat))
                mat.Dispose();
            coat.Material = null;
            if (coat.Images is { } imgs)
            {
                foreach (var (_, image) in imgs)
                    if (GodotObject.IsInstanceValid(image))
                        image.Dispose();
                coat.Images = null;
            }
        }
        _coats.Clear();
        _plates.Coat = _cloth.Coat = _gear.Coat = null;
        _plates.Ground = _cloth.Ground = _gear.Ground = null;
        foreach (var material in _preview.Values)
            if (GodotObject.IsInstanceValid(material))
                material.Dispose();
        foreach (var image in Imported.Values)
            if (GodotObject.IsInstanceValid(image))
                image.Dispose();
        _preview = [];
        Imported = [];
    }

    /// <summary>Give the processor back: something else has to be made first.</summary>
    public void Interrupt() => _larger?.Stop.Cancel();

    private static StringName Uniform(string suffix) =>
        suffix switch
        {
            "" => PlayerSkinShader.AlbedoUniform,
            "_orm" => ForgeSkinShader.OrmTex,
            "_norm" => NormalTexture,
            "_glow" => PlayerSkinShader.GlowUniform,
            "_shirt" => PlayerSkinShader.ShirtMaskUniform,
            _ => PlayerSkinShader.PantsMaskUniform,
        };

    private static List<(string Suffix, Image Image)> Pictures(ForgePicture p, bool mipmaps)
    {
        var list = new List<(string, Image)>();
        void Add(string suffix, byte[]? bytes, Image.Format format)
        {
            if (bytes is { Length: > 0 })
                list.Add((suffix, Image.CreateFromData(p.Size, p.Size, false, format, bytes)));
        }
        Add("", p.Albedo, Image.Format.Rgb8);
        Add("_norm", p.Normal, p.Normal.Length == 2 * p.Size * p.Size ? Image.Format.Rg8 : Image.Format.Rgb8);
        Add("_orm", p.Orm, Image.Format.Rgba8);
        Add("_glow", p.Glow, Image.Format.Rgb8);
        Add("_shirt", p.Shirt, Image.Format.L8);
        Add("_pants", ForgeLook.PantsAndMarks(p), Image.Format.Rgb8);
        if (mipmaps)
            Parallel.ForEach(list, x => x.Item2.GenerateMipmaps(x.Item1 == "_norm" && x.Item2.GetFormat() == Image.Format.Rgb8));
        return list;
    }

    /// <summary>Paint what the design needs and return the material name of each layer. Any thread.</summary>
    public Func<ForgeLayer, string> Prepare(
        ForgeDesign d,
        ForgeMesh forge,
        IReadOnlyDictionary<string, ForgeKitInfo> kits,
        string prefix = ""
    )
    {
        var names = new Dictionary<Finish, string>();
        var oldSurfaces = _surfaces;
        _surfaces = [];
        _names.Clear();
        _coats.Clear();
        var outfit = d.Human || Imported.Count > 0 ? null : forge.Outfit(d);
        var gear = forge.Extras(d);
        string locks = d.Colors.GetValueOrDefault("Hair", "");
        if (locks == "" && d.Human && d.Pick("Hair") is { Length: > 0 } worn)
            locks = Mean(worn);
        Finish Key(ForgeLayer l)
        {
            bool whole =
                d.Pick("Whole outfit") != ""
                && l.Slot is "Suit" or "Shoes" or "Bottom" or "Top" or "Gloves" or "Under top" or "Under bottom";
            bool fabric =
                l.Texture == "fabric"
                || l.Slot is "Suit" or "Top" or "Bottom" or "Gloves" or "Shoes"
                || Imported.ContainsKey(l.Texture);
            string fallback = l.Texture switch
            {
                "fabric" when l.Slot == "Under top" => ForgeLook.Shirt,
                "fabric" when l.Slot == "Under bottom" => ForgeLook.Shorts,
                "fabric" => "293546",
                "light" => "67edff",
                "alloy" => "52647c",
                // Brows and beard grow from the same head as the hair.
                _ when l.Slot is "Brows" or "Beard" => locks,
                _ => "",
            };
            string paint =
                l.Texture == "light" ? "Lights"
                : l.Texture == "alloy" ? "Trim"
                : l.Slot;
            return new(
                l.Texture,
                d.Colors.GetValueOrDefault(l.Slot, d.Colors.GetValueOrDefault(paint, fallback)),
                whole || d.Team.Contains(l.Slot),
                fabric ? d.Pick("Pattern") : "",
                fabric || l.Texture == "alloy" ? d.Pick("Finish") : "",
                l.Slot,
                l.Slot == "Skin" && d.Pick("Hair") != "" ? locks : "",
                d.Team.Contains("Panels") ? ForgeLook.Worn(ForgeLook.Coverage(d), l.Slot) : (byte)0
            );
        }
        // Keep at most the active outfit. Geometry sliders can reuse uploaded textures unchanged.
        return l =>
        {
            if (l.Texture is ForgeMesh.Armor or ForgeMesh.Garment or ForgeMesh.Gear)
            {
                var (start, sheet) = l.Texture switch
                {
                    ForgeMesh.Armor => (ForgeSkinShader.Armor, _plates),
                    ForgeMesh.Garment => (ForgeSkinShader.Suit, _cloth),
                    _ => (ForgeSkinShader.Gear, _gear),
                };
                string own = start + prefix;
                if (!_coats.ContainsKey(own))
                {
                    var coat = Dress(sheet, d, outfit, gear, kits);
                    if (prefix == "" && coat.Material == null)
                        coat.Images ??= Pictures(coat.Picture, true);
                    _coats[own] = coat;
                }
                return own;
            }
            var key = Key(l);
            if (names.TryGetValue(key, out string? name))
                return name;
            if (!oldSurfaces.TryGetValue(key, out var s))
                s = Bake(key);
            _surfaces[key] = s;
            name =
                (
                    s.Orm != null ? $"{ForgeSkinShader.Clothes}{Span(l.Part):000}{(s.Cut ? ForgeSkinShader.Holes : '_')}"
                    : s.Cut ? "models/player/vfcut_"
                    : "models/player/vf_"
                )
                + prefix
                + "_"
                + names.Count;
            names.Add(key, name);
            _names.Add(name, key);
            return name;
        };
    }

    private readonly Dictionary<string, string> _means = [];

    /// <summary>The colour a picture has on the whole, where it is not clear.</summary>
    private string Mean(string id)
    {
        if (_means.TryGetValue(id, out string? known))
            return known;
        using var img = new Image();
        if (img.LoadWebpFromBuffer(files.ReadBytes($"forge/{id}.webp")) != Error.Ok)
            return "";
        img.Convert(Image.Format.Rgba8);
        byte[] rgba = img.GetData();
        long count = 1;
        var sum = new long[3];
        for (int i = 0; i < rgba.Length; i += 4 * 7)
        {
            if (rgba[i + 3] < 200)
                continue;
            count++;
            for (int k = 0; k < 3; k++)
                sum[k] += rgba[i + k];
        }
        return _means[id] = string.Concat(sum.Select(v => (v / count).ToString("x2")));
    }

    /// <summary>How many model units one repeat of this layer's texture covers.</summary>
    private static int Span(ForgePart part)
    {
        double area = 0,
            texels = 0;
        for (int i = 0; i < part.Faces.Length; i += 3)
        {
            int a = part.Faces[i],
                b = part.Faces[i + 1],
                c = part.Faces[i + 2];
            area += Vec.Cross(part.Points[b] - part.Points[a], part.Points[c] - part.Points[a]).Length();
            var (u, v) = (part.Uv[b] - part.Uv[a], part.Uv[c] - part.Uv[a]);
            texels += Math.Abs(u.X * v.Y - u.Y * v.X);
        }
        return (int)Math.Clamp(Math.Sqrt(area / Math.Max(texels, 1e-6)), 1, 999);
    }

    /// <summary>The textures of the last <see cref="Prepare"/> as files. Any thread.</summary>
    public Dictionary<string, byte[]> Encode()
    {
        var images = new List<(string Name, Image Image)>();
        foreach (var (name, coat) in _coats)
            images.AddRange(Pictures(coat.Picture, false).Select(x => (name + x.Suffix, x.Image)));
        foreach (var (name, key) in _names)
        {
            var s = _surfaces[key];
            void Store(string suffix, byte[]? bytes, Image.Format format)
            {
                if (bytes != null)
                    images.Add((name + suffix, Image.CreateFromData(s.Width, s.Height, false, format, bytes)));
            }
            Store("", s.Pixels, Image.Format.Rgba8);
            if (s.Orm != null)
                Store("_pants", Marks(s), Image.Format.Rgb8);
            else
                Store(key.Texture == "light" ? "_shirt" : "_pants", s.Mask, Image.Format.L8);
            Store("_glow", s.Glow, Image.Format.Rgb8);
            Store("_gloss", s.Gloss, Image.Format.Rgba8);
            Store("_orm", s.Orm, Image.Format.Rgba8);
            Store("_norm", s.Normal, Image.Format.Rgb8);
        }
        var files = new Dictionary<string, byte[]>();
        Parallel.ForEach(
            images,
            x =>
            {
                byte[] png = x.Image.SavePngToBuffer();
                x.Image.Dispose();
                lock (files)
                    files.Add(x.Name + ".png", png);
            }
        );
        return files;
    }

    /// <summary>Studio materials of the last <see cref="Prepare"/>. Frame thread.</summary>
    public Dictionary<string, Material> Upload(Color team)
    {
        var materials = new Dictionary<string, Material>();
        foreach (var (name, coat) in _coats)
        {
            if (coat.Material == null)
            {
                var textures = coat.Images!.ToDictionary(x => x.Suffix, x => ImageTexture.CreateFromImage(x.Image));
                foreach (var (_, image) in coat.Images!)
                    image.Dispose();
                coat.Images = null;
                var m = coat.Material = ForgeSkinShader.Preview(name, files, textures["_orm"]);
                foreach (var (suffix, texture) in textures)
                    m.SetShaderParameter(Uniform(suffix), texture);
                m.SetShaderParameter(HasGlow, textures.ContainsKey("_glow"));
                m.SetShaderParameter(HasShirt, textures.ContainsKey("_shirt"));
                m.SetShaderParameter(HasPants, textures.ContainsKey("_pants"));
                foreach (var texture in textures.Values)
                    texture.Dispose();
                _shown.Add(coat);
            }
            materials[name] = coat.Material;
        }
        Release(false);
        var old = _preview;
        _preview = [];
        foreach (var (name, key) in _names)
        {
            if (!old.TryGetValue(key, out var mat) || key.Team && _teamColor != team)
                mat = _surfaces[key] is { Orm: not null } s ? Clothe(name, s) : Preview(_surfaces[key], team, key);
            materials[name] = _preview[key] = mat;
        }
        foreach (var (key, mat) in old)
            if (_preview.GetValueOrDefault(key) != mat)
                mat.Dispose();
        _teamColor = team;
        return materials;
    }

    private static readonly StringName NormalTexture = "normal_tex",
        HasGlow = "has_glow",
        HasShirt = "has_shirt",
        HasPants = "has_pants";

    /// <summary>The kit materials in a form that glTF can hold: team colours painted in, no detail tiles.</summary>
    public Dictionary<string, Material> Portable(Color team)
    {
        var materials = new Dictionary<string, Material>();
        foreach (var (name, coat) in _coats)
        {
            var p = coat.Picture;
            var rgb = (byte[])p.Albedo.Clone();
            void Tint(byte[]? mask, Color c)
            {
                if (mask == null)
                    return;
                for (int i = 0; i < mask.Length; i++)
                    if (mask[i] != 0)
                    {
                        rgb[3 * i] = Byte(rgb[3 * i] + mask[i] * c.R);
                        rgb[3 * i + 1] = Byte(rgb[3 * i + 1] + mask[i] * c.G);
                        rgb[3 * i + 2] = Byte(rgb[3 * i + 2] + mask[i] * c.B);
                    }
            }
            Tint(p.Shirt, team);
            Tint(p.Pants, team);
            if (p.Marks != null)
                for (int i = 0; i < p.Marks.Length; i++)
                {
                    if (p.Levels is { } tones && tones[i] > 0)
                    {
                        var (own, side) = (Linear(rgb[3 * i], rgb[3 * i + 1], rgb[3 * i + 2]), team.SrgbToLinear());
                        float light = .3f * own.X + .55f * own.Y + .15f * own.Z, level = tones[i] / 255f;
                        own = own.Lerp(Vector3.One * (light / (1 + 5 * light)), Math.Min(1, p.Marks[i] / 127.5f))
                            .Lerp(new Vector3(side.R, side.G, side.B) * level * level, Math.Max(0, p.Marks[i] / 127.5f - 1));
                        (rgb[3 * i], rgb[3 * i + 1], rgb[3 * i + 2]) = (Shown(own.X), Shown(own.Y), Shown(own.Z));
                        continue;
                    }
                    float f = p.Marks[i] / 255f;
                    rgb[3 * i] = Byte(rgb[3 * i] * (1 - f) + 204 * f * team.R);
                    rgb[3 * i + 1] = Byte(rgb[3 * i + 1] * (1 - f) + 204 * f * team.G);
                    rgb[3 * i + 2] = Byte(rgb[3 * i + 2] * (1 - f) + 204 * f * team.B);
                }
            Texture2D Map(byte[] bytes, Image.Format format)
            {
                using var image = Image.CreateFromData(p.Size, p.Size, false, format, bytes);
                if (format == Image.Format.Rgba8)
                    image.Convert(Image.Format.Rgb8);
                return ImageTexture.CreateFromImage(image);
            }
            var orm = Map(p.Orm, Image.Format.Rgba8);
            var m = new StandardMaterial3D
            {
                AlbedoTexture = Map(rgb, Image.Format.Rgb8),
                NormalEnabled = true,
                NormalTexture = Map(p.Normal, Image.Format.Rgb8),
                AOEnabled = true,
                AOTexture = orm,
                Roughness = 1,
                RoughnessTexture = orm,
                RoughnessTextureChannel = BaseMaterial3D.TextureChannel.Green,
                Metallic = 1,
                MetallicTexture = orm,
                MetallicTextureChannel = BaseMaterial3D.TextureChannel.Blue,
            };
            if (p.Glow != null)
            {
                m.EmissionEnabled = true;
                m.EmissionTexture = Map(p.Glow, Image.Format.Rgb8);
            }
            materials[name] = m;
        }
        foreach (var (name, key) in _names)
            materials[name] = _surfaces[key].Orm != null ? Preview(_surfaces[key], team, key) : _preview[key];
        return materials;
    }

    /// <summary>Greyscale tiles side by side in one picture, read at any place.</summary>
    private sealed class Tiles(int width, int height, byte[] grey)
    {
        public float At(int tile, float u, float v)
        {
            float x = Math.Clamp(u * height - .5f, 0, height - 1.001f),
                y = Math.Clamp(v * height - .5f, 0, height - 1.001f);
            int left = (int)x,
                top = (int)y,
                i = top * width + tile * height + left;
            (x, y) = (x - left, y - top);
            return (grey[i] * (1 - x) + grey[i + 1] * x) * (1 - y)
                + (grey[i + width] * (1 - x) + grey[i + width + 1] * x) * y;
        }
    }

    private Tiles? Strip(string id)
    {
        string path = $"forge/{id}.webp";
        if (!files.Exists(path))
            return null;
        using var img = new Image();
        if (img.LoadWebpFromBuffer(files.ReadBytes(path)) != Error.Ok)
            throw new InvalidDataException(id);
        img.Convert(Image.Format.L8);
        return new(img.GetWidth(), img.GetHeight(), img.GetData());
    }

    // What it takes to light everyday clothes like the outfits: what they are made of from where they are worn, relief
    // and shade from the maps of tools/playerforge/wardrobe/maps.py. A piece without them gets its relief from the light
    // and dark of its picture.
    private (byte[] Orm, byte[] Normal) Matter(byte[] rgba, int width, int height, Finish key)
    {
        var (kind, rough, metal, depth) = key.Slot switch
        {
            "Skin" => (7, .52f, .16f, .9f),
            "Iris" => (9, .16f, 0, 0),
            "Teeth" => (0, .3f, 0, 0),
            "Hair" => (8, .33f, 0, 1f),
            "Brows" or "Lashes" or "Beard" => (8, .8f, 0, .6f),
            "Glasses" => (0, .3f, 0, .5f),
            "Shoes" or "Gloves" or "Mask" or "Horns" or "Hat" => (5, .58f, 0, 1.6f),
            _ when key.Texture == "alloy" => (2, .36f, .85f, 0f),
            _ => (6, .88f, 0, 2.2f),
        };
        if (key.SurfaceFinish != "" && kind is not (7 or 8 or 9))
            (kind, rough, metal) = key.SurfaceFinish switch
            {
                "Matte" => (kind, .95f, metal),
                "Satin" => (kind, .52f, metal),
                "Lacquer" => (0, .18f, metal),
                _ => (2, .34f, .85f),
            };
        var relief = Strip(key.Texture + "_n");
        var strands = kind == 8 ? Strip(key.Texture + "_s") : null;
        int n = width * height;
        var light = new float[n];
        for (int i = 0; i < n; i++)
            light[i] = (rgba[4 * i] + 2 * rgba[4 * i + 1] + rgba[4 * i + 2]) / 1020f;
        byte[] orm = new byte[4 * n],
            normal = new byte[3 * n];
        // Hair is lighter where it lies on top.
        float middle = 0;
        if (key.Slot == "Hair")
        {
            int seen = 1;
            for (int i = 0; i < n; i += 7)
                if (rgba[4 * i + 3] > 200)
                    (middle, seen) = (middle + light[i], seen + 1);
            middle /= seen;
        }
        // Slopes are per texel: a picture with more of them has flatter ones.
        float steep = depth * width / 1024f * (relief != null ? .4f : 1);
        Parallel.For(
            0,
            height,
            y =>
            {
                int up = Math.Max(y - 1, 0) * width,
                    down = Math.Min(y + 1, height - 1) * width;
                for (int x = 0; x < width; x++)
                {
                    int i = y * width + x,
                        left = Math.Max(x - 1, 0),
                        right = Math.Min(x + 1, width - 1);
                    // Seams between two islands of the picture are no relief.
                    float dx = Math.Clamp((light[y * width + left] - light[y * width + right]) * steep, -.3f, .3f),
                        dy = Math.Clamp((light[down + x] - light[up + x]) * steep, -.3f, .3f),
                        open = 255,
                        u = (x + .5f) / width,
                        v = (y + .5f) / height;
                    if (relief != null)
                    {
                        dx += (relief.At(0, u, v) - 128) / 127;
                        dy += (relief.At(1, u, v) - 128) / 127;
                        open = relief.At(2, u, v);
                    }
                    if (middle > 0)
                        open *= .3f + .4f * Math.Clamp(light[i] / middle, 0, 1.6f);
                    float over = MathF.Max(1, MathF.Sqrt(dx * dx + dy * dy) / .95f);
                    (dx, dy) = (dx / over, dy / over);
                    float dz = MathF.Sqrt(1 - dx * dx - dy * dy);
                    normal[3 * i] = (byte)(128.5f + 127 * dx);
                    normal[3 * i + 1] = (byte)(128.5f + 127 * dy);
                    normal[3 * i + 2] = (byte)(128.5f + 127 * dz);
                    // Skin is oilier where it is light and dull in its creases.
                    float dull = kind == 7 ? rough + .16f * (.55f - light[i]) : rough;
                    orm[4 * i] = Byte(open);
                    orm[4 * i + 1] = Byte(dull * 255);
                    orm[4 * i + 2] = Byte(metal * 255);
                    if (strands != null)
                    {
                        float turn = .5f * MathF.Atan2(strands.At(1, u, v) - 127.5f, strands.At(0, u, v) - 127.5f);
                        orm[4 * i + 2] = Byte((turn / MathF.PI + 1) % 1 * 255);
                    }
                    orm[4 * i + 3] = (byte)Math.Min(kind * 28 + 14, 254);
                }
            }
        );
        return (orm, normal);
    }

    private static float Soft(float a, float b, float x)
    {
        float t = Math.Clamp((x - a) / (b - a), 0, 1);
        return t * t * (3 - 2 * t);
    }

    private static Vector3 Linear(byte r, byte g, byte b) =>
        new(MathF.Pow(r / 255f, 2.2f), MathF.Pow(g / 255f, 2.2f), MathF.Pow(b / 255f, 2.2f));

    private static byte Shown(float linear) => Byte(255 * MathF.Pow(MathF.Max(linear, 0), 1 / 2.2f));

    // The wardrobe's eyes: both balls in one picture, painted like those of the sculpted heads (kit/faces.py). The iris
    // gets the depth of a real one, a dark rim and a lighter ring around a wider pupil; the white is not white; and the
    // upper lid shades it all. Returns that shade.
    private static byte[] Eyes(byte[] rgba, int width, string ink)
    {
        const float iris = .113f,
            pupil = .042f;
        var shade = new byte[width * width];
        Vector3? chosen = ink.Length == 6 && new Color(ink) is var dyed ? Linear(Byte(dyed.R * 255), Byte(dyed.G * 255), Byte(dyed.B * 255)) : null;
        // What this picture calls white, and the light and colour of its iris.
        Vector3 pale = default,
            mean = default;
        int whites = 0,
            irises = 0;
        for (int y = 0; y < width; y += 3)
            for (int x = 0; x < width; x += 3)
            {
                float dx = (x + .5f) / width - .7075f,
                    dy = (y + .5f) / width - .2955f,
                    r = MathF.Sqrt(dx * dx + dy * dy);
                int i = 4 * (y * width + x);
                if (r is > .13f and < .2f)
                    (pale, whites) = (pale + Linear(rgba[i], rgba[i + 1], rgba[i + 2]), whites + 1);
                if (r is > .05f and < .1f)
                    (mean, irises) = (mean + Linear(rgba[i], rgba[i + 1], rgba[i + 2]), irises + 1);
            }
        (pale, mean) = (pale / whites, mean / irises);
        static float Light(Vector3 v) => .3f * v.X + .55f * v.Y + .15f * v.Z;
        float light = Light(mean);
        // The photographs are of very bright eyes: about half of their colour, and never much light. Brown ones are
        // darker than the others and keep what makes them brown, short of red.
        float brown = Soft(1.3f, 2.2f, mean.X / mean.Z);
        var hue = mean.Lerp(new(light, light, light), .45f - .4f * brown);
        hue.Y = MathF.Max(hue.Y, hue.X / 2.1f);
        hue.Z = MathF.Max(hue.Z, hue.Y / 3);
        var own = hue * (Math.Clamp(light, .05f - .033f * brown, .14f - .111f * brown) / Light(hue));
        var tint = chosen ?? own;
        Parallel.For(
            0,
            width,
            y =>
            {
                for (int x = 0; x < width; x++)
                {
                    float u = (x + .5f) / width,
                        v = (y + .5f) / width,
                        side = u - v > 0 ? 1 : -1,
                        dx = u - (side > 0 ? .7075f : .2935f),
                        dy = v - (side > 0 ? .2955f : .702f),
                        r = MathF.Sqrt(dx * dx + dy * dy),
                        t = Math.Clamp((r - pupil) / (iris - pupil), 0, 1);
                    int i = 4 * (y * width + x);
                    var seen = Linear(rgba[i], rgba[i + 1], rgba[i + 2]);
                    // Warmer and darker towards the corners.
                    float far = Soft(.12f, .27f, r),
                        dim = 1 - .24f * far,
                        fibre = Math.Clamp(Light(seen) / light, .4f, 1.8f) * .5f + .5f;
                    var white = new Vector3(
                        .47f * dim * MathF.Min(seen.X / pale.X, 1.15f),
                        .435f * dim * (1 - .28f * far) * MathF.Min(seen.Y / pale.Y, 1.15f),
                        .40f * dim * (1 - .30f * far) * MathF.Min(seen.Z / pale.Z, 1.15f)
                    );
                    float ring =
                        .8f
                        * fibre
                        * (.75f + .75f * MathF.Exp(-(t - .35f) * (t - .35f) / .078f))
                        * (1 - .8f * Soft(.72f, 1, t))
                        * Soft(pupil - .005f, pupil + .007f, r);
                    float warm = MathF.Exp(-(t - .12f) * (t - .12f) / .04f);
                    var colour = tint * new Vector3(1 + .35f * warm, 1 + .1f * warm, 1 - .1f * warm) * ring + Vector3.One * (.002f + .005f * Soft(pupil - .005f, pupil + .007f, r));
                    float inside = Soft(iris + .008f, iris - .007f, r);
                    var all = (white * (1 - .55f * inside)).Lerp(colour, inside);
                    // Where the edge of the upper lid lies on the ball: it and the lashes throw a soft shadow.
                    float below = dy + .058f - .9f * dx * dx,
                        lid = 1 - .42f * Soft(.15f, .038f, below) - .36f * Soft(.057f, .002f, below);
                    all *= lid;
                    rgba[i] = Shown(all.X);
                    rgba[i + 1] = Shown(all.Y);
                    rgba[i + 2] = Shown(all.Z);
                    rgba[i + 3] = 255;
                    // Nothing shines out of a pupil.
                    shade[y * width + x] = Byte(255 * (.3f + .7f * lid) * (.12f + .88f * Soft(pupil - .012f, pupil + .012f, r)));
                }
            }
        );
        return shade;
    }

    // The photographs that the skins were made from are brighter and paler than skin is, some faces more than others:
    // the face gets the tone of the sculpted heads, all else moves with it. Cheeks, nose and ears have more blood under
    // them; the scalp takes the colour of the hair that grows on it.
    private static void Flesh(byte[] rgba, int width, string locks)
    {
        var sum = Vector3.Zero;
        int count = 0;
        for (int y = width * 40 / 100; y < width * 62 / 100; y += 5)
            for (int x = width * 80 / 100; x < width * 95 / 100; x += 5)
            {
                int i = 4 * (y * width + x);
                (sum, count) = (sum + Linear(rgba[i], rgba[i + 1], rgba[i + 2]), count + 1);
            }
        var face = sum / count;
        float fair = Soft(.2f, .6f, face.X),
            red = face.X / (1 + .65f * face.X),
            // The dark ones were photographed in orange light.
            warmth = MathF.Min(face.X / face.Y, 2.35f),
            depth = MathF.Min(face.Y / face.Z, 1.85f),
            green = red / Mathf.Lerp(warmth, MathF.Max(warmth, 1.86f), fair),
            blue = green / Mathf.Lerp(depth, MathF.Max(depth, 1.58f), fair);
        var gain = new Vector3(red / face.X, green / face.Y, blue / face.Z);
        float level = Light(face);
        static float Light(Vector3 v) => .3f * v.X + .55f * v.Y + .15f * v.Z;
        static float Calm(float ratio, float most) => ratio > most ? most + .2f * (ratio - most) : ratio;
        static float Spot(float u, float v, float x, float y, float wide)
        {
            float d = ((u - x) * (u - x) + (v - y) * (v - y)) / (wide * wide);
            return d > 6 ? 0 : MathF.Exp(-d);
        }
        Vector3? hair = locks.Length == 6 && new Color(locks) is var root ? Linear(Byte(root.R * 255), Byte(root.G * 255), Byte(root.B * 255)) : null;
        Parallel.For(
            0,
            width,
            y =>
            {
                for (int x = 0; x < width; x++)
                {
                    int i = 4 * (y * width + x);
                    float u = (x + .5f) / width,
                        v = (y + .5f) / width;
                    var c = Linear(rgba[i], rgba[i + 1], rgba[i + 2]);
                    float dark = Light(c) / level;
                    c *= gain;
                    bool head = ForgeLook.Head(u, v);
                    // Knees and elbows were photographed after kneeling on them.
                    if (!head)
                    {
                        float was = Light(c),
                            warm = Calm(c.X / c.Y, 1.04f * red / green),
                            deep = Calm(c.X / c.Z, 1.04f * red / blue);
                        c = new(c.X, c.X / warm, c.X / deep);
                        c *= was / Light(c);
                    }
                    if (head)
                    {
                        float blood =
                            Spot(u, v, .885f, .447f, .034f)
                            + Spot(u, v, .885f, .586f, .034f)
                            + Spot(u, v, .876f, .517f, .020f)
                            + Spot(u, v, .847f, .37f, .024f)
                            + Spot(u, v, .847f, .658f, .024f);
                        blood = MathF.Min(blood, 1) * (.10f + .10f * fair);
                        c *= new Vector3(1 - .2f * blood, 1 - blood, 1 - .9f * blood);
                        // The stubble is painted on the scalp: where it is darker than the face.
                        if (hair is { } h && u < .83f && v is > .16f and < .88f)
                        {
                            float grown = .85f * Soft(.95f, .6f, dark) * Soft(.83f, .80f, u);
                            c = c.Lerp(h * (.35f + 1.1f * dark), grown);
                        }
                    }
                    rgba[i] = Shown(c.X);
                    rgba[i + 1] = Shown(c.Y);
                    rgba[i + 2] = Shown(c.Z);
                }
            }
        );
    }

    // The outfits' material reads its marks as linear light, and the team's panels from the second channel.
    private static byte[]? Marks(Surface s)
    {
        if (s.Mask == null && s.Levels == null)
            return null;
        var all = new byte[s.Width * s.Height * 3];
        for (int i = 0; i < s.Width * s.Height; i++)
        {
            if (s.Mask != null)
                all[3 * i] = Byte(255 * MathF.Pow(s.Mask[i] / 255f, 2.2f));
            if (s.Levels != null)
                (all[3 * i + 1], all[3 * i + 2]) = (s.Band == 1 ? (byte)128 : (byte)255, s.Levels[i]);
        }
        return all;
    }

    private ShaderMaterial Clothe(string name, Surface s)
    {
        Texture2D Map(byte[] pixels, Image.Format format, bool mipmaps = true)
        {
            using var image = Image.CreateFromData(s.Width, s.Height, false, format, pixels);
            if (mipmaps)
                image.GenerateMipmaps(format == Image.Format.Rgb8 && pixels == s.Normal);
            return ImageTexture.CreateFromImage(image);
        }
        var m = ForgeSkinShader.Preview(name, files, Map(s.Orm!, Image.Format.Rgba8));
        m.SetShaderParameter(Uniform(""), Map(s.Pixels, Image.Format.Rgba8));
        m.SetShaderParameter(Uniform("_norm"), Map(s.Normal!, Image.Format.Rgb8));
        if (Marks(s) is { } marks)
            m.SetShaderParameter(Uniform("_pants"), Map(marks, Image.Format.Rgb8));
        m.SetShaderParameter(HasPants, s.Mask != null || s.Levels != null);
        return m;
    }

    private Surface Bake(Finish key)
    {
        string id = key.Texture;
        bool flat = id is "light" or "alloy" or "fabric";
        using var img = new Image();
        if (flat)
        {
            img.SetData(64, 64, false, Image.Format.Rgba8, new byte[64 * 64 * 4]);
            img.Fill(Colors.White);
        }
        else if (Imported.TryGetValue(id, out var source))
            img.CopyFrom(source);
        else if (img.LoadWebpFromBuffer(files.ReadBytes($"forge/{id}.webp")) != Error.Ok)
            throw new InvalidDataException(id);
        img.Convert(Image.Format.Rgba8);
        int width = img.GetWidth(),
            height = img.GetHeight(),
            n = width * height;
        byte[] rgb = img.GetData();
        byte[]? mask = key.Team ? new byte[n] : null,
            glow = id == "light" ? new byte[n * 3] : null,
            gloss = key.SurfaceFinish != "" ? new byte[n * 4] : null;
        Color tint = key.Ink.Length == 6 ? new Color(key.Ink) : Colors.White;
        bool hairy = key.Slot is "Hair" or "Brows" or "Beard" or "Lashes";
        // Paint on hair is the colour it has on the whole; the picture says what is lighter and darker than that.
        float even = 1;
        if (hairy && key.Ink != "" && Mean(id) is { Length: 6 } mean)
            even = 255 / Math.Max(12, new Color(mean) is var m ? (m.R + 2 * m.G + m.B) * 63.75f : 1);
        if (key.Slot == "Brows")
            tint = tint.Darkened(.35f);
        if (key.Slot == "Hair")
            Hairline(rgb, width, height);
        bool eye = key.Slot == "Iris" && id.StartsWith("eye_") && width == height;
        bool cut = false;
        // How light the team's colour is: the cloth's own folds and seams, whatever shade it was dyed.
        byte[]? levels = key.Band > 0 && glow == null && !Imported.ContainsKey(id) ? new byte[n] : null;
        float middling = levels == null || flat ? 1 : Mean(id) is { Length: 6 } whole
            ? Math.Max(.03f, new Color(whole) is var w ? (w.R + 2 * w.G + w.B) / 4 : 1) : 1;
        for (int i = 0; i < n; i++)
        {
            int j = i * 4;
            int r = rgb[j],
                g = rgb[j + 1],
                b = rgb[j + 2];
            cut |= rgb[j + 3] < 105;
            int value = (r + 2 * g + b) / 4;
            float fold = flat ? 1 : Math.Clamp(MathF.Pow(value / 255f / middling, 1.3f), .25f, 1.15f);
            if (key.Ink != "" && !eye)
            {
                float brightness = hairy ? 255 * MathF.Min(1.9f, MathF.Pow(value / 255f * even, .8f))
                    : flat ? 210 + ((i + i / width) % 4) * 10 : Math.Min(305, value * 1.52f + 10);
                r = Byte(brightness * tint.R);
                g = Byte(brightness * tint.G);
                b = Byte(brightness * tint.B);
            }
            if (key.Pattern != "")
            {
                int x = i % width,
                    y = i / width,
                    k = Math.Max(1, width / 256);
                float weave = key.Pattern switch
                {
                    "Herringbone" => ((x + (x / (8 * k) % 2 == 0 ? y : -y)) / (2 * k) & 1) == 0
                        ? .84f
                        : 1,
                    "Carbon" => ((x / (2 * k) + y / k) & 1) == 0 ? .7f : 1,
                    "Digital camo" => .6f
                        + .1f * ((x / (7 * k) * 37 ^ y / (7 * k) * 29 ^ x / (21 * k) * 57) % 5),
                    "Tiger stripe" => MathF.Sin(
                        (x + y * .42f) / k * .29f + 2 * MathF.Sin(y * .15f / k)
                    ) > .54f
                        ? .63f
                        : 1,
                    "Pinstripe" => x % (11 * k) < k ? 1.45f : 1,
                    "Honeycomb" => Hex(x / (7f * k), y / (7f * k)),
                    _ => 1,
                };
                fold *= MathF.Pow(weave, 1.6f);
                r = Byte(r * weave);
                g = Byte(g * weave);
                b = Byte(b * weave);
            }
            if (gloss != null && key.SurfaceFinish != "")
            {
                byte spec = key.SurfaceFinish switch
                {
                    "Matte" => 14,
                    "Satin" => 51,
                    "Lacquer" => 165,
                    _ => (byte)(93 + i / width % 7 * 3),
                };
                gloss[j] = gloss[j + 1] = gloss[j + 2] = spec;
                gloss[j + 3] = key.SurfaceFinish == "Lacquer" ? (byte)235 : (byte)107;
            }
            if (glow != null)
            {
                glow[i * 3] = (byte)(r / 2);
                glow[i * 3 + 1] = (byte)(g / 2);
                glow[i * 3 + 2] = (byte)(b / 2);
            }
            if (levels != null)
                levels[i] = (byte)Math.Clamp(MathF.Sqrt(Math.Min(1, ForgeLook.Level(key.Band) * (key.Band == 1 ? 1 : fold))) * 255, 8, 255);
            if (mask != null)
            {
                mask[i] = Byte(Math.Max(26, value * .78f));
                r /= 2;
                g /= 2;
                b /= 2;
            }
            rgb[j] = (byte)r;
            rgb[j + 1] = (byte)g;
            rgb[j + 2] = (byte)b;
        }
        if (glow != null || Imported.ContainsKey(id))
            return new(width, height, rgb, mask, glow, gloss, cut);
        byte[]? shade = eye ? Eyes(rgb, width, key.Ink) : null;
        if (key.Slot == "Skin")
            Flesh(rgb, width, key.Locks);
        var (orm, normal) = Matter(rgb, width, height, key);
        for (int i = 0; i < shade?.Length; i++)
            orm[4 * i] = shade[i];
        return new(width, height, rgb, mask, glow, null, cut, orm, normal, levels, key.Band);
    }

    // Hair was photographed with the forehead it grew from: along the edges of a broad sheet there is a rim of pale skin.
    // It takes the colour of the hair further in. Single locks have no such rim.
    private static void Hairline(byte[] rgba, int width, int height)
    {
        int n = width * height;
        float[] Box(float[] from, int r)
        {
            float[] across = new float[n],
                all = new float[n];
            Parallel.For(0, height, y =>
            {
                float sum = 0;
                for (int x = -r; x < width; x++)
                {
                    sum += x + r < width ? from[y * width + x + r] : 0;
                    sum -= x - r - 1 >= 0 ? from[y * width + x - r - 1] : 0;
                    if (x >= 0)
                        across[y * width + x] = sum / (2 * r + 1);
                }
            });
            Parallel.For(0, width, x =>
            {
                float sum = 0;
                for (int y = -r; y < height; y++)
                {
                    sum += y + r < height ? across[(y + r) * width + x] : 0;
                    sum -= y - r - 1 >= 0 ? across[(y - r - 1) * width + x] : 0;
                    if (y >= 0)
                        all[y * width + x] = sum / (2 * r + 1);
                }
            });
            return all;
        }
        var cover = new float[n];
        for (int i = 0; i < n; i++)
            cover[i] = rgba[4 * i + 3] / 255f;
        float[] near = Box(cover, width * 24 / 1024),
            broad = Box(cover, width * 64 / 1024);
        float Inner(int i) => cover[i] * Soft(.93f, 1, near[i]);
        var inner = new float[4][];
        Parallel.For(0, 4, k =>
        {
            var part = new float[n];
            for (int i = 0; i < n; i++)
                part[i] = Inner(i) * (k < 3 ? rgba[4 * i + k] : 1);
            inner[k] = Box(part, width * 64 / 1024);
        });
        Parallel.For(0, n, i =>
        {
            float rim = Soft(1, .85f, near[i]) * Soft(.25f, .4f, broad[i]) * Soft(.005f, .03f, inner[3][i]);
            if (rim == 0)
                return;
            float r = inner[0][i] / inner[3][i],
                g = inner[1][i] / inner[3][i],
                b = inner[2][i] / inner[3][i],
                much = Math.Clamp((rgba[4 * i] + 2 * rgba[4 * i + 1] + rgba[4 * i + 2]) / (r + 2 * g + b), .55f, 1.05f);
            rgba[4 * i] = Byte(Mathf.Lerp(rgba[4 * i], r * much, rim));
            rgba[4 * i + 1] = Byte(Mathf.Lerp(rgba[4 * i + 1], g * much, rim));
            rgba[4 * i + 2] = Byte(Mathf.Lerp(rgba[4 * i + 2], b * much, rim));
        });
    }

    private static float Hex(float x, float y)
    {
        float a = x - MathF.Round(x),
            b = y - MathF.Round(y / 1.732f) * 1.732f;
        float c = MathF.Abs(a) - .5f,
            d = MathF.Abs(b) - .866f;
        if (a * a + b * b > c * c + d * d)
        {
            a = c;
            b = d;
        }
        return Math.Max(MathF.Abs(a), MathF.Abs(b) * .866f + MathF.Abs(a) * .5f) > .449f ? .65f : 1;
    }

    private static Material Preview(Surface s, Color team, Finish key)
    {
        string id = key.Texture;
        var data = s.Pixels;
        if (s.Mask != null)
        {
            data = (byte[])data.Clone();
            for (int i = 0; i < s.Mask.Length; i++)
            {
                data[i * 4] = Byte(data[i * 4] + s.Mask[i] * team.R);
                data[i * 4 + 1] = Byte(data[i * 4 + 1] + s.Mask[i] * team.G);
                data[i * 4 + 2] = Byte(data[i * 4 + 2] + s.Mask[i] * team.B);
            }
        }
        Texture2D Map(byte[] pixels, Image.Format format)
        {
            using var img = Image.CreateFromData(s.Width, s.Height, false, format, pixels);
            img.GenerateMipmaps();
            return ImageTexture.CreateFromImage(img);
        }
        var m = new StandardMaterial3D
        {
            AlbedoTexture = Map(data, Image.Format.Rgba8),
            Roughness = id == "alloy" ? .34f : .72f,
            Metallic = id == "alloy" ? .68f : 0,
        };
        if (key.SurfaceFinish != "")
        {
            m.Roughness = key.SurfaceFinish switch
            {
                "Matte" => .91f,
                "Satin" => .5f,
                "Lacquer" => .18f,
                _ => .34f,
            };
            m.Metallic = key.SurfaceFinish == "Brushed metal" ? .68f : .1f;
        }
        if (s.Glow != null)
        {
            m.EmissionEnabled = true;
            m.EmissionTexture = Map(s.Glow, Image.Format.Rgb8);
        }
        if (s.Cut)
        {
            m.CullMode = BaseMaterial3D.CullModeEnum.Disabled;
            m.Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor;
            m.AlphaScissorThreshold = .4f;
        }
        return m;
    }
}
