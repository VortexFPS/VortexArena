using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Atmosphere;
using VortexArena.Common.Gameplay;
using VortexArena.Engine.Collision;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Vmap;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

/// <summary>Procedural skies and weather: presets, map text, the weather over time, and the open-sky map.</summary>
public class AtmosphereTests
{
    public static TheoryData<string> Catalogs => new() { "sky", "weather" };

    private static AtmoCatalog Catalog(string kind) => kind == "sky" ? AtmoCatalog.Skies : AtmoCatalog.Weathers;

    [Fact]
    public void There_are_enough_skies_of_each_kind()
    {
        Assert.True(AtmoCatalog.Skies.Presets.Count >= 50, $"{AtmoCatalog.Skies.Presets.Count} skies");
        foreach (string id in new[] { "tropical_island", "alpine_ring", "halo_day", "solar_system", "alien_system" })
            Assert.NotNull(AtmoCatalog.Skies.Find(id));
        foreach (string id in new[] { "rain", "acid_rain", "snow", "ashfall", "fog", "clear" })
            Assert.NotNull(AtmoCatalog.Weathers.Find(id));
    }

    [Theory, MemberData(nameof(Catalogs))]
    public void Presets_are_complete_and_differ(string kind)
    {
        AtmoCatalog catalog = Catalog(kind);
        Assert.All(catalog.Presets, p =>
        {
            Assert.NotEmpty(p.Title);
            Assert.NotEmpty(p.Help);
            Assert.Contains(p.Category, catalog.Categories);
            Assert.Matches("^[a-z0-9_]+$", p.Id);
        });
        Assert.Equal(catalog.Presets.Count, catalog.Presets.Select(p => p.Id).Distinct().Count());
        Assert.Equal(catalog.Presets.Count, catalog.Presets.Select(p => p.Values).Distinct().Count());
    }

    [Theory, MemberData(nameof(Catalogs))]
    public void Any_look_survives_being_written_into_a_map(string kind)
    {
        AtmoCatalog catalog = Catalog(kind);
        var random = new Random(7);
        foreach (AtmoPreset preset in catalog.Presets)
        {
            AtmoValues values = preset.Values.Clone();
            foreach (AtmoParam p in catalog.Schema.Params)
            {
                if (p.Kind == AtmoParamKind.Color)
                    values.SetColor(p, new Vector3(random.NextSingle(), random.NextSingle(), random.NextSingle()));
                else
                    values.Set(p, p.Min + (p.Max - p.Min) * random.NextSingle());
            }
            string text = AtmoChoice.From(preset, values).ToString();
            Assert.True(text.Length <= AtmoChoice.MaxLength, $"{preset.Id} takes {text.Length} characters");
            Assert.DoesNotContain('"', text);
            Assert.True(AtmoChoice.TryParse(text, catalog, out AtmoChoice back));
            // Writing it a second time gives the same text, so nothing is lost beyond the printed digits.
            Assert.Equal(text, AtmoChoice.From(preset, back.Resolve(catalog)).ToString());
        }
    }

    [Fact]
    public void Forest_bakes_require_trees_and_plant_cover_on_terrain()
    {
        AtmoValues sky = AtmoCatalog.Skies.Find("alpine_ring")!.Values.Clone();
        Assert.True(SkyKey.HasForest(sky));
        string key = SkyKey.Of(sky);
        foreach (string change in new[] { "trees=0", "green=0", "land=none", "land=sky-islands", "land=city" })
        {
            AtmoValues changed = sky.Clone();
            Assert.Equal(0, changed.Apply(change));
            Assert.False(SkyKey.HasForest(changed));
            Assert.NotEqual(key, SkyKey.Of(changed));
        }
        Assert.Equal(key, SkyKey.Of(sky.Clone()));
    }

    [Fact]
    public void Shipped_pictures_match_the_presets()
    {
        string folder = Path.Combine(TestPaths.Data, "core.pk3dir", "gfx", "atmosphere");
        Dictionary<string, string> index = File.ReadAllLines(Path.Combine(folder, "index.txt"))
            .Select(l => l.Split('|')).ToDictionary(p => p[0], p => p[1]);
        // After a preset or the generator changes: docs/ATMOSPHERE.md, "Making the shipped pictures".
        string[] stale = [.. AtmoCatalog.Skies.Presets.Where(p => index.GetValueOrDefault(p.Id) != SkyKey.Of(p.Values)
            || !File.Exists(Path.Combine(folder, p.Id + ".webp")) || !File.Exists(Path.Combine(folder, "thumb", p.Id + ".webp"))).Select(p => p.Id)];
        Assert.True(stale.Length == 0, "Make these again: " + string.Join(' ', stale));
        Assert.Equal(AtmoCatalog.Skies.Presets.Count, index.Count);
        foreach (AtmoPreset preset in AtmoCatalog.Skies.Presets)
        {
            var sky = preset.Values;
            bool clouds = sky.Get("cloud_cover") > 0 || sky.Get("cirrus") > 0 || sky.Get("aurora") > 0;
            Assert.True(clouds == File.Exists(Path.Combine(folder, preset.Id + "_clouds.webp")),
                $"Cloud layer does not match {preset.Id}");
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("no_such_sky")]
    [InlineData("no_such_sky wind=3")]
    public void Unknown_presets_are_refused(string text) => Assert.False(AtmoChoice.TryParse(text, AtmoCatalog.Skies, out _));

    [Fact]
    public void Broken_settings_are_skipped_and_large_ones_are_limited()
    {
        Assert.True(AtmoChoice.TryParse("clear_noon wind=9999 nonsense=1 haze=abc stars=NaN sun_el", AtmoCatalog.Skies, out AtmoChoice choice));
        AtmoValues values = choice.Resolve(AtmoCatalog.Skies);
        AtmoValues preset = AtmoCatalog.Skies.Find("clear_noon")!.Values;
        Assert.Equal(SkySchema.Schema["wind"].Max, values.Get("wind"));
        Assert.Equal(preset.Get("haze"), values.Get("haze"));
        Assert.Equal(preset.Get("stars"), values.Get("stars"));
    }

    [Fact]
    public void Ready_made_cycles_are_valid()
    {
        foreach (ReadyCycle ready in ReadyCycles.All)
        {
            WeatherCycle? cycle = WeatherCycle.Parse(ready.Text);
            Assert.True(cycle is not null, ready.Title);
            Assert.Equal(ready.Text, cycle.ToString());
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("rain:abc")]
    [InlineData("rain:NaN")]
    [InlineData("rain:10:20")]
    [InlineData("frogs:10")]
    [InlineData("fade:10")]
    public void Broken_cycles_are_refused(string text) => Assert.Null(WeatherCycle.Parse(text));

    [Fact]
    public void A_cycle_goes_round_without_jumps()
    {
        var clock = new WeatherClock { Order = new WeatherOrder("", "", 0f, 0f, "clear:20 rain:30 snow:25 fade:8") };
        Assert.Equal(0f, clock.At(5).Get("amount"));
        AtmoValues rain = AtmoCatalog.Weathers.Find("rain")!.Values, snow = AtmoCatalog.Weathers.Find("snow")!.Values;
        Assert.Equal(rain.Get("amount"), clock.At(45).Get("amount"), 3);
        Assert.Equal(snow.Get("fall"), clock.At(74).Get("fall"));
        Assert.Equal(rain.Get("amount"), clock.At(45 + 75 * 40).Get("amount"), 3);

        float before = clock.At(0).Get("amount");
        for (double t = 0; t < 160; t += 0.05)
        {
            float now = clock.At(t).Get("amount");
            Assert.True(MathF.Abs(now - before) < 0.03f, $"the rain jumps from {before} to {now} at {t:0.00} s");
            before = now;
        }
    }

    [Fact]
    public void Rain_ends_before_snow_begins()
    {
        var clock = new WeatherClock { Order = new WeatherOrder("rain", "snow", 100f, 10f, "") };
        float kind = clock.At(100).Get("fall");
        bool swapped = false;
        for (double t = 100; t <= 111; t += 0.02)
        {
            AtmoValues now = clock.At(t);
            if (now.Get("fall") == kind)
                continue;
            Assert.False(swapped);
            swapped = true;
            kind = now.Get("fall");
            Assert.True(now.Get("amount") < 0.02f);
        }
        Assert.True(swapped);
    }

    [Fact]
    public void Map_weather_changes_from_what_it_is_now_and_returns()
    {
        try
        {
            MapWeather.Load(new Dictionary<string, string> { [AtmoKeys.Weather] = "rain amount=0.4" });
            WeatherOrder start = MapWeather.Order;
            Assert.False(MapWeather.Change("frogs", 5f, 10));
            Assert.Same(start, MapWeather.Order);

            Assert.True(MapWeather.Change("downpour", 10f, 100));
            var clock = new WeatherClock { Order = MapWeather.Order };
            Assert.Equal(0.4f, clock.At(100).Get("amount"), 2);
            float half = clock.At(105).Get("amount");

            // A second change half way through starts from the weather at that moment.
            Assert.True(MapWeather.Change("map", 10f, 105));
            clock.Order = MapWeather.Order;
            Assert.Equal(half, clock.At(105).Get("amount"), 2);
            Assert.Equal(0.4f, clock.At(116).Get("amount"), 2);

            Assert.True(MapWeather.Change("clear:30 rain:30", 0f, 120));
            Assert.NotEmpty(MapWeather.Order.Cycle);
            MapWeather.Reset();
            Assert.Same(start, MapWeather.Order);
        }
        finally
        {
            MapWeather.Load(null);
        }
        Assert.True(MapWeather.Order.IsEmpty);
    }

    [Fact]
    public void Weather_message_round_trips_and_refuses_damage()
    {
        var order = new WeatherOrder("rain amount=0.5", "snow", 12.5f, 8f, "");
        var w = new BitWriter();
        WeatherWire.Write(w, order);
        byte[] data = w.ToArray();
        var r = new BitReader(data);
        Assert.Equal(order, WeatherWire.Read(ref r));
        for (int cut = 0; cut < data.Length; cut++)
        {
            var broken = new BitReader(data.AsSpan(0, cut));
            Assert.Null(WeatherWire.Read(ref broken));
        }
        w = new BitWriter();
        WeatherWire.Write(w, order with { Fade = float.NaN });
        var bad = new BitReader(w.ToArray());
        Assert.Null(WeatherWire.Read(ref bad));
    }

    [Fact]
    public void Rain_reaches_the_yard_but_not_the_room()
    {
        const int solid = SuperContents.Solid;
        Brush[] level =
        [
            Brush.FromBox(new(-512, -512, -16), new(512, 512, 0), solid),
            Brush.FromBox(new(0, -512, 200), new(512, 512, 216), solid),
            Brush.FromBox(new(-512, -512, 1000), new(512, 512, 1016), SuperContents.Sky, Q3SurfaceFlags.Sky),
            // Above the sky, so outside the level: it must not shelter anything.
            Brush.FromBox(new(-512, -512, 1100), new(512, 512, 1200), solid),
        ];
        SkyExposure map = SkyExposure.Build(level)!;
        Assert.True(map.IsOpen(new Vector3(-200, 0, 24)));
        Assert.False(map.IsOpen(new Vector3(200, 0, 24)));
        Assert.True(map.IsOpen(new Vector3(200, 0, 220)));
        Assert.Equal(0f, map.TopAt(-200, 0), 1);
        Assert.Equal(216f, map.TopAt(200, 0), 1);
        Assert.Equal(1f, map.OpenAround(new Vector3(-300, 0, 24), 150f));
        Assert.Equal(0f, map.OpenAround(new Vector3(300, 0, 24), 150f));
        // The mist lies on the floor here, and no higher than the roof.
        Assert.Equal(map.GroundWidth * map.GroundHeight, map.Ground.Length);
        Assert.All(map.Ground, height => Assert.InRange(height, -0.1f, 216.1f));
        // Smoothed, so a little of the roof reaches the far corner.
        Assert.InRange(map.Ground[0], -0.1f, 20f);
        Assert.Null(SkyExposure.Build([]));
    }

    [Fact]
    public void Light_for_the_bake_agrees_with_the_finished_skies()
    {
        // The sky generator stored the sun and the open sky it measured on the graphics card.
        string index = Path.Combine(TestPaths.Data, "core.pk3dir", "gfx", "atmosphere", "index.txt");
        var wrong = new List<string>();
        int read = 0;
        foreach (string line in File.ReadLines(index))
        {
            string[] parts = line.Split('|');
            if (parts.Length < 3 || AtmoCatalog.Skies.Find(parts[0]) is not { } preset)
                continue;
            float[] v = parts[2].Split(' ').Select(t => float.Parse(t, CultureInfo.InvariantCulture)).ToArray();
            read++;
            SkyRadiance r = SkyRadiance.Of(preset.Values);
            static float Luma(Vector3 c) => c.X * 0.2126f + c.Y * 0.7152f + c.Z * 0.0722f;
            float sun = Luma(r.Sun) * r.Exposure, sunWant = Luma(new(v[0], v[1], v[2])) * v[30];
            float up = Luma(r.Up) * r.Exposure, upWant = Luma(new(v[6], v[7], v[8])) * v[30];
            Assert.InRange(r.Exposure, v[30] - 0.001f, v[30] + 0.001f);
            // Under broken clouds the generator says whether one of them covers the sun just now. A map is lit once.
            float cover = preset.Values.Get("cloud_cover");
            string found = FormattableString.Invariant($"{parts[0],-18} sun {sun:0.00} / {sunWant:0.00}  up {up:0.000} / {upWant:0.000}  seen {r.SunSeen:0.00} / {v[31]:0.00}");
            if (MathF.Abs(sun - sunWant) > 0.05f + 0.25f * sunWant || up > upWant * 2.2f + 0.03f || up < upWant / 2.2f - 0.03f
                || (cover is < 0.3f or > 0.65f) && MathF.Abs(r.SunSeen - v[31]) > 0.2f)
                wrong.Add(found);
        }
        Assert.True(read >= 50, $"only {read} skies");
        Assert.True(wrong.Count == 0, string.Join('\n', wrong));
    }

    [Fact]
    public void Sky_and_weather_do_not_throw_away_baked_light()
    {
        static VmapDocument Doc(params (string Key, string Value)[] keys)
        {
            var world = new VmapEntity { Id = 1, ClassName = "worldspawn" };
            foreach ((string key, string value) in keys)
                world.Fields[key] = value;
            var doc = new VmapDocument();
            doc.Entities.Add(world);
            return doc;
        }
        string plain = VmapBuildCache.ComputeDocumentHash(Doc(("message", "Test")));
        Assert.Equal(plain, VmapBuildCache.ComputeDocumentHash(Doc(("message", "Test"), (AtmoKeys.Weather, "rain"), (AtmoKeys.Cycle, "clear:60 rain:60"))));
        Assert.NotEqual(plain, VmapBuildCache.ComputeDocumentHash(Doc(("message", "Other"))));

        // A sky lights the map, so the saved light goes with its sun and air, but not with its stars or mountains.
        string lit = VmapBuildCache.ComputeDocumentHash(Doc(("message", "Test"), (AtmoKeys.Sky, "halo_day")));
        Assert.NotEqual(plain, lit);
        Assert.Equal(lit, VmapBuildCache.ComputeDocumentHash(Doc(("message", "Test"), (AtmoKeys.Sky, "halo_day stars=0.1 seed=7"), (AtmoKeys.Weather, "snow"))));
        Assert.NotEqual(lit, VmapBuildCache.ComputeDocumentHash(Doc(("message", "Test"), (AtmoKeys.Sky, "halo_day sun_az=10"))));
        Assert.Equal(plain, VmapBuildCache.ComputeDocumentHash(Doc(("message", "Test"), (AtmoKeys.Sky, "halo_day"), (AtmoKeys.Light, SkyLighting.KeepMapLight))));
        // The external compiler does not know these skies.
        Assert.Equal(VmapBuildCache.ComputeDocumentHash(Doc((MapLighting.Key, "q3map2"))),
            VmapBuildCache.ComputeDocumentHash(Doc((MapLighting.Key, "q3map2"), (AtmoKeys.Sky, "halo_day"))));
    }

    [Fact]
    public void Grouped_edits_skip_repeated_values_and_undo_all_changes_together()
    {
        var doc = new VmapDocument();
        var world = new VmapEntity { Id = 1, ClassName = "worldspawn" };
        world.Fields["message"] = "Test";
        doc.Entities.Add(world);
        var session = new VmapEditSession(doc);
        var group = new CompositeVmapOp("sky and weather",
            [new SetEntityKeyOp(1, AtmoKeys.Sky, "halo_day"), new SetEntityKeyOp(1, "message", "Test"),
             new SetEntityKeyOp(1, AtmoKeys.Weather, "rain")]);

        Assert.True(session.Apply(group));
        Assert.Equal("rain", doc.FindEntity(1)!.Fields[AtmoKeys.Weather]);
        Assert.False(session.Apply(group));
        Assert.True(session.Undo());
        Assert.Single(doc.FindEntity(1)!.Fields);
        Assert.False(session.Undo());
        Assert.True(session.Redo());
        Assert.Equal("halo_day", doc.FindEntity(1)!.Fields[AtmoKeys.Sky]);
        Assert.Equal("rain", doc.FindEntity(1)!.Fields[AtmoKeys.Weather]);
    }

    [Fact]
    public void Changing_and_undoing_the_sky_leaves_the_built_world_alone()
    {
        var doc = new VmapDocument();
        var world = new VmapEntity { Id = 1, ClassName = "worldspawn" };
        world.Fields["message"] = "Test";
        doc.Entities.Add(world);
        var session = new VmapEditSession(doc);
        uint built = session.GeometryVersion;

        Assert.True(session.Apply(new SetEntityKeyOp(1, AtmoKeys.Sky, "halo_day")));
        Assert.Equal(built, session.GeometryVersion);
        Assert.True(session.Undo());
        Assert.False(doc.FindEntity(1)!.Fields.ContainsKey(AtmoKeys.Sky));
        Assert.Equal(built, session.GeometryVersion);
        Assert.False(session.LastTransitionTouchedBrushes);
        Assert.True(session.Redo());
        Assert.Equal("halo_day", doc.FindEntity(1)!.Fields[AtmoKeys.Sky]);
        Assert.Equal(built, session.GeometryVersion);

        // Any other key can change what is built, alone or in the same step as the weather.
        Assert.True(session.Apply(new CompositeVmapOp("both",
            [new SetEntityKeyOp(1, AtmoKeys.Weather, "rain"), new SetEntityKeyOp(1, "message", "Other")])));
        Assert.NotEqual(built, session.GeometryVersion);
        Assert.True(session.Undo());
        Assert.True(session.LastTransitionTouchedBrushes);
    }

    [Fact]
    public void Editor_knows_the_weather_trigger()
    {
        EntityDefs defs = EntityDefs.Parse("<?xml version=\"1.0\"?><classes><point name=\"light\" color=\"0 1 0\" box=\"-8 -8 -8 8 8 8\">A light.</point></classes>").WithOwnEntities();
        EntityClassDef? def = defs.Get("target_weather");
        Assert.NotNull(def);
        Assert.Contains(def.Keys, k => k.Key == AtmoKeys.Weather);
    }
}
