// Skies that are already pictures: the set that ships with the game, and the ones this machine has made before.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Godot;
using VortexArena.Common.Atmosphere;
using Vec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Atmosphere;

/// <summary>Packs a bake into one picture and one line of text, and reads it back.</summary>
internal static class SkyStore
{
    public const string ShippedFolder = "gfx/atmosphere/";
    public const string ShippedIndex = ShippedFolder + "index.txt";

    public static string Key(AtmoValues sky) => SkyKey.Of(sky);

    // A sheet has the faces in three columns and two rows, and below them their alpha as grey at half the size.
    // Alpha has to be apart: a lossy format forgets the colour of what it thinks is invisible.
    public static Image Pack(Image[] faces)
    {
        int n = faces[0].GetWidth(), half = n / 2;
        Image sheet = Image.CreateEmpty(n * 3, n * 3, false, Image.Format.Rgb8);
        for (int i = 0; i < 6; i++)
        {
            byte[] data = faces[i].GetData();
            byte[] rgb = new byte[n * n * 3], grey = new byte[n * n];
            for (int p = 0; p < n * n; p++)
            {
                rgb[p * 3] = data[p * 4];
                rgb[p * 3 + 1] = data[p * 4 + 1];
                rgb[p * 3 + 2] = data[p * 4 + 2];
                grey[p] = data[p * 4 + 3];
            }
            using Image color = Image.CreateFromData(n, n, false, Image.Format.Rgb8, rgb);
            using Image alpha = Image.CreateFromData(n, n, false, Image.Format.L8, grey);
            alpha.Resize(half, half, Image.Interpolation.Bilinear);
            alpha.Convert(Image.Format.Rgb8);
            sheet.BlitRect(color, new Rect2I(0, 0, n, n), new Vector2I(i % 3 * n, i / 3 * n));
            sheet.BlitRect(alpha, new Rect2I(0, 0, half, half), new Vector2I(i % 3 * half, n * 2 + i / 3 * half));
        }
        return sheet;
    }

    public static Image[] Unpack(Image sheet)
    {
        sheet.Convert(Image.Format.Rgb8);
        int n = sheet.GetWidth() / 3, half = n / 2;
        var faces = new Image[6];
        for (int i = 0; i < 6; i++)
        {
            using Image color = sheet.GetRegion(new Rect2I(i % 3 * n, i / 3 * n, n, n));
            using Image alpha = sheet.GetRegion(new Rect2I(i % 3 * half, n * 2 + i / 3 * half, half, half));
            alpha.Resize(n, n, Image.Interpolation.Bilinear);
            byte[] rgb = color.GetData(), grey = alpha.GetData(), data = new byte[n * n * 4];
            for (int p = 0; p < n * n; p++)
            {
                data[p * 4] = rgb[p * 3];
                data[p * 4 + 1] = rgb[p * 3 + 1];
                data[p * 4 + 2] = rgb[p * 3 + 2];
                data[p * 4 + 3] = grey[p * 3];
            }
            faces[i] = Image.CreateFromData(n, n, false, Image.Format.Rgba8, data);
        }
        return faces;
    }

    public static string Write(SkyLight l)
    {
        Vec3[] v = [l.Sun, l.Sun2, l.AmbientUp, l.AmbientSunward, l.AmbientAway, l.AmbientGround, l.Zenith, l.HorizonSunward, l.HorizonAway, l.Ground];
        IEnumerable<float> all = v.SelectMany(c => new[] { c.X, c.Y, c.Z }).Concat([l.Exposure, l.SunSeen, l.Eye, l.CloudLow, l.CloudHigh]);
        return string.Join(' ', all.Select(f => f.ToString("0.#####", CultureInfo.InvariantCulture)));
    }

    public static SkyLight? ReadLight(string text)
    {
        float[] f = [.. text.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => float.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out float x) ? x : float.NaN)];
        if (f.Length != 35 || f.Any(x => !float.IsFinite(x)))
            return null;
        Vec3 V(int i) => new(f[i * 3], f[i * 3 + 1], f[i * 3 + 2]);
        return new SkyLight(V(0), V(1), V(2), V(3), V(4), V(5), V(6), V(7), V(8), V(9), f[30], f[31], f[32], f[33], f[34]);
    }

    // ---- shipped with the game ---------------------------------------------------------------------------------

    /// <summary>The shipped pictures of a preset, or null when it has none or its values have changed since.</summary>
    public static SkyBake? Shipped(AtmoValues sky, Func<string, byte[]?> read)
    {
        if (read(ShippedIndex) is not { } index)
            return null;
        string key = Key(sky);
        foreach (string line in Encoding.UTF8.GetString(index).Split('\n'))
        {
            string[] parts = line.Split('|');
            if (parts.Length != 3 || parts[1] != key || ReadLight(parts[2]) is not { } light)
                continue;
            if (Decode(read(ShippedFolder + parts[0] + ".webp")) is not { } scene)
                return null;
            return new SkyBake(scene, Decode(read(ShippedFolder + parts[0] + "_clouds.webp")), light);
        }
        return null;
    }

    private static Image[]? Decode(byte[]? file)
    {
        if (file is null)
            return null;
        using var sheet = new Image();
        return sheet.LoadWebpFromBuffer(file) == Error.Ok && sheet.GetWidth() == sheet.GetHeight() ? Unpack(sheet) : null;
    }

#if DEBUG
    /// <summary>Make the shipped files of one preset and put its line in the index.</summary>
    public static void Ship(string folder, string id, AtmoValues sky, SkyBaker baker, float quality)
    {
        Directory.CreateDirectory(Path.Combine(folder, "thumb"));
        // Small on purpose: it is on screen only until this computer has made its own.
        SkyBake bake = baker.Bake(sky, new SkyBakeSize(640, 320, 2, 4096));
        using (Image sheet = Pack(bake.Scene))
            sheet.SaveWebp(Path.Combine(folder, id + ".webp"), true, quality);
        string clouds = Path.Combine(folder, id + "_clouds.webp");
        if (bake.Clouds is not null)
        {
            using Image sheet = Pack(bake.Clouds);
            sheet.SaveWebp(clouds, true, quality);
        }
        else
            File.Delete(clouds);

        // The gallery shows the side with the sun, or the landmark when there is one.
        (Image picture, _) = baker.Picture(sky, 768, 432, View(sky), 12f, 95f, 1, 4096);
        picture.Resize(320, 180, Image.Interpolation.Lanczos);
        picture.Convert(Image.Format.Rgb8);
        picture.SaveWebp(Path.Combine(folder, "thumb", id + ".webp"), true, 0.85f);
        picture.Dispose();

        string index = Path.Combine(folder, "index.txt");
        IEnumerable<string> others = File.Exists(index)
            ? File.ReadAllLines(index).Where(l => !l.StartsWith(id + "|", StringComparison.Ordinal) && AtmoCatalog.Skies.Find(l.Split('|')[0]) is not null)
            : [];
        File.WriteAllLines(index, others.Append($"{id}|{Key(sky)}|{Write(bake.Light)}").Order(StringComparer.Ordinal));
    }

    private static float View(AtmoValues sky)
    {
        if (sky.Get("hole") > 0f)
            return sky.Get("hole_az");
        if (sky.Get("galaxy") > 0f)
            return sky.Get("galaxy_az");
        if (sky.Get("volcano") > 0f)
            return sky.Get("volcano_az");
        if (sky.Get("halo") > 0f)
            return sky.Get("halo_az") + 12f;
        for (int i = 1; i <= 3; i++)
            if (sky.Get($"p{i}_type") > 0f)
                return sky.Get($"p{i}_az");
        if (sky.Get("sun2_power") > 0f)
            return sky.Get("sun_az");
        // Beside the sun rather than straight at it, so that the picture keeps its colours.
        return sky.Get("sun_power") > 0f ? sky.Get("sun_az") + 28f : 20f;
    }
#endif

    // ---- made on this machine ----------------------------------------------------------------------------------

    private const int KeepFiles = 24;

    private static string Folder => UserPaths.Resolve("skycache");

    public static SkyBake? Cached(AtmoValues sky, SkyBakeSize size)
    {
        try
        {
            string stem = Path.Combine(Folder, $"{Key(sky)}_{size.Face}");
            if (!File.Exists(stem + ".txt") || ReadLight(File.ReadAllText(stem + ".txt")) is not { } light)
                return null;
            if (Decode(File.ReadAllBytes(stem + ".webp")) is not { } scene || scene[0].GetWidth() != size.Face)
                return null;
            Image[]? clouds = File.Exists(stem + "_clouds.webp") ? Decode(File.ReadAllBytes(stem + "_clouds.webp")) : null;
            File.SetLastWriteTimeUtc(stem + ".txt", DateTime.UtcNow);
            return new SkyBake(scene, clouds, light);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void Keep(AtmoValues sky, SkyBakeSize size, SkyBake bake)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            string stem = Path.Combine(Folder, $"{Key(sky)}_{size.Face}");
            using (Image sheet = Pack(bake.Scene))
                File.WriteAllBytes(stem + ".webp", sheet.SaveWebpToBuffer(true, 0.96f));
            if (bake.Clouds is { } clouds)
                using (Image sheet = Pack(clouds))
                    File.WriteAllBytes(stem + "_clouds.webp", sheet.SaveWebpToBuffer(true, 0.94f));
            File.WriteAllText(stem + ".txt", Write(bake.Light));   // last, so a half-written set is never read
            foreach (FileInfo old in new DirectoryInfo(Folder).GetFiles("*.txt").OrderByDescending(f => f.LastWriteTimeUtc).Skip(KeepFiles))
                foreach (string end in new[] { ".txt", ".webp", "_clouds.webp" })
                    File.Delete(Path.ChangeExtension(old.FullName, null) + end);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            GD.PushWarning($"[Sky] Could not keep the finished sky: {e.Message}");
        }
    }
}
