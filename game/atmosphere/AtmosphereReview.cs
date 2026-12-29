#if DEBUG
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using VortexArena.Common.Atmosphere;

namespace VortexArena.Game.Atmosphere;

/// <summary>
/// Renders skies to files without starting a game. Arguments after "--": "out=folder", "size=960x540", "yaw=", "pitch=",
/// "fov=", "samples=", "land=" and preset ids or categories. "terrain=1" filters the list to terrain.
/// "ship=1" writes the pictures that ship with the game instead:
/// a baked sheet, the light and a gallery picture for each preset, for data/core.pk3dir/gfx/atmosphere. An id may carry changes: "alps:sun_el=5,haze=2".
/// </summary>
public partial class AtmosphereReview : Node
{
    public override async void _Ready()
    {
        int code = 0;
        string[] args = OS.GetCmdlineUserArgs();
        string Arg(string key, string def) => args.FirstOrDefault(a => a.StartsWith(key + "=", StringComparison.Ordinal))?[(key.Length + 1)..] ?? def;
        string folder = Arg("out", "");
        Directory.CreateDirectory(folder);
        int[] size = [.. Arg("size", "960x540").Split('x').Select(int.Parse)];
        await Task.Run(() =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew(); // capture-audit: standalone atmosphere review tool timing log
            using SkyBaker? baker = SkyBaker.TryCreate();
            if (baker is null)
            {
                GD.Print("[Review] no device");
                code = 2;
                return;
            }
            GD.Print($"[Review] device ready in {clock.ElapsedMilliseconds} ms");
            string[] wanted = [.. args.Where(a => !a.Split(':')[0].Contains('='))];
            var all = AtmoCatalog.Skies.Presets.Where(p => wanted.Length == 0 || wanted.Contains(p.Category)).Select(p => p.Id)
                .Concat(wanted.Where(w => AtmoCatalog.Skies.Find(w.Split(':')[0]) is not null));
            foreach (string item in all)
            {
                string[] parts = item.Split(':', 2);
                AtmoValues sky = AtmoCatalog.Skies.Find(parts[0])!.Values.Clone();
                if (parts.Length > 1 && sky.Apply(parts[1].Replace(',', ' ')) > 0)
                    GD.Print($"[Review] {item}: some changes were not understood");
                if (Arg("terrain", "") == "1" && !SkyKey.HasTerrain(sky)) continue;
                clock.Restart();
                try
                {
                    if (Arg("ship", "") != "")
                    {
                        SkyStore.Ship(folder, parts[0], sky, baker, float.Parse(Arg("quality", "0.96")));
                        GD.Print($"[Review] {parts[0]} shipped in {clock.ElapsedMilliseconds} ms");
                        continue;
                    }
                    if (Arg("bake", "") is { Length: > 0 } tier)
                    {
                        var dimensions = tier == "high" ? SkyBakeSize.High : tier == "low" ? SkyBakeSize.Low : SkyBakeSize.Medium;
                        SkyBake bake = baker.Bake(sky, dimensions);
                        GD.Print($"[Review] {parts[0]} baked {tier} in {clock.ElapsedMilliseconds} ms");
                        if (Arg("checkcache", "") == "1")
                        {
                            SkyStore.Keep(sky, dimensions, bake, default);
                            var cached = SkyStore.Cached(sky, dimensions, default);
                            static bool Matches(Image[] a, Image[] b) => a.Length == b.Length
                                && a.Zip(b).All(pair => pair.First.GetData().AsSpan().SequenceEqual(pair.Second.GetData()));
                            if (cached == null || SkyStore.Write(cached.Light) != SkyStore.Write(bake.Light)
                                || !Matches(bake.Scene, cached.Scene) || !Matches(bake.Clouds ?? [], cached.Clouds ?? []))
                                throw new InvalidDataException("Cached sky differs from the bake");
                            GD.Print($"[Review] {parts[0]} cache round trip matched");
                        }
                        for (int i = 0; i < 6 && Arg("faces", "") != ""; i++)
                            bake.Scene[i].SavePng(Path.Combine(folder, $"{parts[0]}_{i}.png"));
                        continue;
                    }
                    (Image image, SkyLight light) = baker.Picture(sky, size[0], size[1], float.Parse(Arg("yaw", "20")), float.Parse(Arg("pitch", "14")),
                        float.Parse(Arg("fov", "95")), int.Parse(Arg("samples", "1")), int.Parse(Arg("land", "4096")));
                    long ms = clock.ElapsedMilliseconds;
                    image.Convert(Image.Format.Rgb8);
                    image.SavePng(Path.Combine(folder, parts[0] + Arg("tag", "") + ".png"));
                    GD.Print($"[Review] {parts[0]} {ms} ms sun {light.Sun:0.00} up {light.AmbientUp:0.00} eye {light.Eye:0}");
                }
                catch (Exception e)
                {
                    GD.Print($"[Review] {item} FAILED: {e.Message}");
                    code = 1;
                }
            }
        });
        GetTree().Quit(code);
    }
}
#endif
