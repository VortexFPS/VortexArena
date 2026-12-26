#if DEBUG
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Godot;

namespace VortexArena.Game.Decor;

public partial class DecorReview
{
    /// <summary>Draw the present view with one part of the picture left out at a time, and print what each costs.</summary>
    private async Task Ablate(string name)
    {
        var viewport = GetViewport();
        var shapes = FindChildren("*", nameof(GeometryInstance3D), true, false).OfType<GeometryInstance3D>()
            .Where(n => n.IsVisibleInTree()).ToArray();
        var lights = FindChildren("*", nameof(Light3D), true, false).OfType<Light3D>().Where(n => n.IsVisibleInTree()).ToArray();
        GeometryInstance3D[] Named(params string[] starts) => shapes.Where(n => starts.Any(((string)n.Name).StartsWith)).ToArray();

        // Each entry turns something off and returns what turns it on again.
        Action Hide(IEnumerable<Node3D> nodes)
        {
            var list = nodes.ToArray();
            foreach (var node in list) node.Visible = false;
            return () => { foreach (var node in list) node.Visible = true; };
        }
        Action Bare(IEnumerable<GeometryInstance3D> nodes)
        {
            var list = nodes.Select(n => (n, n.CastShadow)).ToArray();
            foreach (var (node, _) in list) node.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;
            return () => { foreach (var (node, was) in list) node.CastShadow = was; };
        }
        Action Set<T>(Func<T> get, Action<T> set, T value)
        {
            T was = get();
            set(value);
            return () => set(was);
        }
        Action Unshadowed(IEnumerable<Light3D> nodes)
        {
            var list = nodes.Where(n => n.ShadowEnabled).ToArray();
            foreach (var node in list) node.ShadowEnabled = false;
            return () => { foreach (var node in list) node.ShadowEnabled = true; };
        }
        var sun = lights.OfType<DirectionalLight3D>().FirstOrDefault(l => l.Name == "DecorSun");
        var lamps = lights.Where(l => l is not DirectionalLight3D).ToArray();
        bool stir = false;
        var lit = new StandardMaterial3D { AlbedoColor = Colors.Gray };
        var unlit = new StandardMaterial3D { AlbedoColor = Colors.Gray, ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded };
        Action Wear(IEnumerable<GeometryInstance3D> nodes, Material what)
        {
            var list = nodes.Select(n => (n, n.MaterialOverride)).ToArray();
            foreach (var (node, _) in list) node.MaterialOverride = what;
            return () => { foreach (var (node, was) in list) node.MaterialOverride = was; };
        }
        const string early = "rendering/driver/depth_prepass/enable";
        bool Prepass() => ProjectSettings.GetSetting(early).AsBool();
        void SetPrepass(bool on) => ProjectSettings.SetSetting(early, on);
        // Draw the same materials with a piece of their shader changed.
        Action Rewritten(params (string Find, string Replace)[] edits)
        {
            var made = new Dictionary<Shader, Shader>();
            var worn = new List<(ShaderMaterial, Shader)>();
            foreach (var mat in shapes.Select(n => n.MaterialOverride).OfType<ShaderMaterial>().Distinct())
            {
                if (mat.Shader is not { } was || !was.Code.Contains("decor_noise")) continue;
                if (!made.TryGetValue(was, out var now))
                {
                    string code = was.Code;
                    foreach (var (find, replace) in edits) code = Regex.Replace(code, find, replace, RegexOptions.Singleline);
                    made[was] = now = new Shader { Code = code };
                }
                worn.Add((mat, was));
                mat.Shader = now;
            }
            GD.Print($"[Cost] {name} | {made.Count(m => m.Key.Code != m.Value.Code)} of {made.Count} shaders rewritten, {made.Values.Sum(v => v.Code.Length) / 1000} kB");
            return () => { foreach (var (mat, was) in worn) mat.Shader = was; };
        }
        // Whatever samples the picture or its depth makes the engine copy it first.
        bool Reads(GeometryInstance3D n, string what)
        {
            var worn = new List<Material?> { n.MaterialOverride, n.MaterialOverlay };
            if (n is MeshInstance3D m)
                for (int i = 0; i < (m.Mesh?.GetSurfaceCount() ?? 0); i++) worn.Add(m.GetActiveMaterial(i));
            return worn.OfType<ShaderMaterial>().Any(k => k.Shader?.Code.Contains(what) == true);
        }
        var readers = shapes.Where(n => Reads(n, "hint_screen_texture") || Reads(n, "hint_depth_texture")).ToArray();
        GD.Print($"[Cost] {name} | reads the picture: {string.Join(", ", readers.Where(n => Reads(n, "hint_screen_texture")).Select(n => n.Name))}; its depth: "
            + string.Join(", ", readers.Where(n => Reads(n, "hint_depth_texture")).Select(n => n.Name)));
        (string, string) Skip(string function, string result = "") => ($@"(\n\w+ {function}\([^{{]*\{{)", $"$1 return {result};");
        // "cut=noise+tap" leaves out several pieces of the material at once.
        IEnumerable<(string, Func<Action?>)> Combined()
        {
            var pieces = new Dictionary<string, (string, string)[]>
            {
                ["noise"] = [Skip("decor_noise", ".5")],
                ["weather"] = [Skip("decor_weather")],
                ["finish"] = [Skip("decor_finish")],
                ["radiance"] = [Skip("decor_radiance", "vec4(0.)")],
                ["bump"] = [Skip("decor_bump", "n")],
                ["layers"] = [(@"const bool layer(\d)_enabled = true;", "const bool layer$1_enabled = false;")],
                ["tap"] = [(@"for \(int i = 0; i < 3; i\+\+\) \{(\s+vec2 vertex)", "for (int i = 0; i < 1; i++) {$1")],
                ["parallax"] = [(@"if \(dot\(parallax, parallax\) > 1e-10\)", "if (false)")],
                ["floor"] = [Skip("decor_floor", "vec3(.3)"), Skip("decor_paving")],
                ["jambs"] = [(@"j<jamb_count", "j<0")],
            };
            foreach (string arg in OS.GetCmdlineUserArgs().Where(a => a.StartsWith("cut=")))
            foreach (string cut in arg["cut=".Length..].Split(','))
                yield return (cut, () => Rewritten(cut.Split('+').SelectMany(c => pieces[c]).ToArray()));
        }
        (string Name, Func<Action?> Off)[] parts =
        [
            ("all", () => null),
            ("whole shaders", () =>
            {
                var own = shapes.Select(n => n.MaterialOverride).OfType<ShaderMaterial>().Distinct().ToArray();
                foreach (var mat in own) EditorDecorShader.Generalise(mat);
                return () => { foreach (var mat in own) EditorDecorShader.Specialise(mat); };
            }),
            ("no sun shadow", () => Unshadowed(sun is null ? [] : [sun])),
            ("sun 2 splits", () => sun is null ? null : Set(() => sun.DirectionalShadowMode, v => sun.DirectionalShadowMode = v,
                DirectionalLight3D.ShadowMode.Parallel2Splits)),
            ("sun hard splits", () => sun is null ? null : Set(() => sun.DirectionalShadowBlendSplits, v => sun.DirectionalShadowBlendSplits = v, false)),
            ("no lamp shadow", () => Unshadowed(lamps)),
            ("lamps redrawn", () => { stir = true; return () => stir = false; }),
            ("point lamps", () =>
            {
                var list = lamps.Select(l => (l, l.LightSize)).ToArray();
                foreach (var (l, _) in list) l.LightSize = 0;
                return () => { foreach (var (l, was) in list) l.LightSize = was; };
            }),
            ("no lamps", () => Hide(lamps)),
            ("no ssr", () => Set(() => _env.SsrEnabled, v => _env.SsrEnabled = v, false)),
            ("no glow", () => Set(() => _env.GlowEnabled, v => _env.GlowEnabled = v, false)),
            ("cubic glow", () => { RenderingServer.EnvironmentGlowSetUseBicubicUpscale(true); return () => RenderingServer.EnvironmentGlowSetUseBicubicUpscale(false); }),
            ("scale 77", () => Set(() => viewport.Scaling3DScale, v => viewport.Scaling3DScale = v, .77f)),
            ("scale 67", () => Set(() => viewport.Scaling3DScale, v => viewport.Scaling3DScale = v, .67f)),
            ("scale 75 fsr", () =>
            {
                var a = Set(() => viewport.Scaling3DMode, v => viewport.Scaling3DMode = v, Viewport.Scaling3DModeEnum.Fsr);
                var b = Set(() => viewport.Scaling3DScale, v => viewport.Scaling3DScale = v, .75f);
                return () => { b(); a(); };
            }),
            ("no volume fog", () => Set(() => _env.VolumetricFogEnabled, v => _env.VolumetricFogEnabled = v, false)),
            ("no msaa", () => Set(() => viewport.Msaa3D, v => viewport.Msaa3D = v, Viewport.Msaa.Disabled)),
            ("msaa 2x", () => Set(() => viewport.Msaa3D, v => viewport.Msaa3D = v, Viewport.Msaa.Msaa2X)),
            ("no ssao", () => Set(() => _env.SsaoEnabled, v => _env.SsaoEnabled = v, false)),
            ("no ssr, ssao", () =>
            {
                var a = Set(() => _env.SsrEnabled, v => _env.SsrEnabled = v, false);
                var b = Set(() => _env.SsaoEnabled, v => _env.SsaoEnabled = v, false);
                return () => { a(); b(); };
            }),
            ("no sun", () => Hide(sun is null ? [] : [sun])),
            ("no lights", () => Hide(lights)),
            ("no probes", () => Hide(FindChildren("*", nameof(ReflectionProbe), true, false).OfType<ReflectionProbe>())),
            ("plain skins", () => Wear(Named("SurfaceOverlay"), lit)),
            ("unlit skins", () => Wear(Named("SurfaceOverlay"), unlit)),
            ("unlit all", () => Wear(shapes, unlit)),
            ("no contact", () => Hide(Named("SmallScaleContact", "FloorContact"))),
            ("no base", () => Hide(Named("VmapSolid", "VmapPierced", "VmapCovered"))),
            ("marked base", () =>
            {
                Material Flat(Color c) => new StandardMaterial3D { AlbedoColor = c, ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded };
                var a = Wear(Named("VmapSolid"), Flat(new Color(1, 0, 1)));
                var b = Wear(Named("VmapPierced"), Flat(new Color(1, 1, 0)));
                var c = Wear(Named("VmapCovered"), Flat(new Color(0, 1, 0)));
                return () => { a(); b(); c(); };
            }),
            ("unlit base", () => Wear(Named("VmapSolid", "VmapPierced", "VmapCovered"), unlit)),
            ("no covered", () => Hide(Named("VmapCovered"))),
            ("no solid", () => Hide(Named("VmapSolid"))),
            ("no pierced", () => Hide(Named("VmapPierced"))),
            ("no base shadow", () => Bare(Named("VmapSolid", "VmapPierced", "VmapShadow"))),
            ("no skin", () => Hide(Named("SurfaceOverlay"))),
            ("no pieces", () => Hide(Named("Batch"))),
            ("no piece shadow", () => Hide(Named("RoomShadow"))),
            ("no screen reads", () => Hide(readers)),
            ("no copies", () => Hide(readers.Where(n => Reads(n, "hint_screen_texture")))),
            ("no water", () => Hide(Named("VmapLiquid", "PoolLight", "DiveWater"))),
            ("prepass", () => Set(Prepass, SetPrepass, true)),
            ("lean", () =>
            {
                var a = Set(() => _env.SsrEnabled, v => _env.SsrEnabled = v, false);
                var b = Hide(Named("SmallScaleContact"));
                return () => { a(); b(); };
            }),
            ("lean prepass", () =>
            {
                var a = Set(() => _env.SsrEnabled, v => _env.SsrEnabled = v, false);
                var b = Hide(Named("SmallScaleContact"));
                var c = Set(Prepass, SetPrepass, true);
                return () => { a(); b(); c(); };
            }),
            ("lean prepass unlit", () =>
            {
                var a = Set(() => _env.SsrEnabled, v => _env.SsrEnabled = v, false);
                var b = Hide(Named("SmallScaleContact"));
                var c = Set(Prepass, SetPrepass, true);
                var d = Hide(lights);
                return () => { a(); b(); c(); d(); };
            }),
            ("lean prepass flat", () =>
            {
                var a = Set(() => _env.SsrEnabled, v => _env.SsrEnabled = v, false);
                var b = Hide(Named("SmallScaleContact"));
                var c = Set(Prepass, SetPrepass, true);
                var d = Wear(Named("SurfaceOverlay", "Batch"), unlit);
                return () => { a(); b(); c(); d(); };
            }),
            ("lean prepass plain", () =>
            {
                var a = Set(() => _env.SsrEnabled, v => _env.SsrEnabled = v, false);
                var b = Hide(Named("SmallScaleContact"));
                var c = Set(Prepass, SetPrepass, true);
                var d = Wear(Named("SurfaceOverlay", "Batch"), lit);
                return () => { a(); b(); c(); d(); };
            }),
            ("no sky", () => Set(() => _env.BackgroundMode, v => _env.BackgroundMode = v, Godot.Environment.BGMode.Color)),
            ("flat noise", () => Rewritten(Skip("decor_noise", ".5"))),
            ("no weather", () => Rewritten(Skip("decor_weather"))),
            ("no finish", () => Rewritten(Skip("decor_finish"))),
            ("no radiance", () => Rewritten(Skip("decor_radiance", "vec4(0.)"))),
            ("no bump", () => Rewritten(Skip("decor_bump", "n"))),
            ("no layers", () => Rewritten((@"const bool layer(\d)_enabled = true;", "const bool layer$1_enabled = false;"))),
            ("one tap", () => Rewritten((@"for \(int i = 0; i < 3; i\+\+\) \{(\s+vec2 vertex)", "for (int i = 0; i < 1; i++) {$1"))),
            ("no parallax", () => Rewritten((@"if \(dot\(parallax, parallax\) > 1e-10\)", "if (false)"))),
            ("no floor plan", () => Rewritten(Skip("decor_floor", "vec3(.3)"), Skip("decor_paving"))),
            ("no light curve", () => Rewritten((@"\nvoid light\(\) \{.*?\n\}", ""))),
            ("bare shader", () => Rewritten(Skip("decor_noise", ".5"), Skip("decor_weather"), Skip("decor_finish"), Skip("decor_radiance", "vec4(0.)"),
                Skip("decor_bump", "n"), (@"for \(int i = 0; i < 3; i\+\+\) \{(\s+vec2 vertex)", "for (int i = 0; i < 1; i++) {$1"),
                (@"const bool layer(\d)_enabled = true;", "const bool layer$1_enabled = false;"))),
            ("no aniso", () => Rewritten(("filter_linear_mipmap_anisotropic", "filter_linear_mipmap"))),
            ("no ambient", () => Rewritten((@"render_mode cull_(\w+), depth_draw_opaque[^;]*;", "render_mode cull_$1, depth_draw_opaque, ambient_light_disabled;"))),
            ("no specular", () => Rewritten((@"render_mode cull_(\w+), depth_draw_opaque[^;]*;", "render_mode cull_$1, depth_draw_opaque, specular_disabled;"))),
            ("matt", () => Rewritten((@"render_mode cull_(\w+), depth_draw_opaque[^;]*;", "render_mode cull_$1, depth_draw_opaque, ambient_light_disabled, specular_disabled;"))),
            ("unshaded", () => Rewritten((@"render_mode cull_(\w+), depth_draw_opaque[^;]*;", "render_mode cull_$1, depth_draw_opaque, unshaded;"), (@"EMISSION = glow \+ diag_emission;", "ALBEDO = glow + diag_emission;"))),
            ("empty body", () => Rewritten((@"\nvoid fragment\(\) \{.*?\n\}", "\nvoid fragment() {\n ALBEDO = vec3(.3);\n}"))),
            ("empty unshaded", () => Rewritten((@"\nvoid fragment\(\) \{.*?\n\}", "\nvoid fragment() {\n ALBEDO = vec3(.3);\n}"), (@"render_mode cull_(\w+), depth_draw_opaque[^;]*;", "render_mode cull_$1, depth_draw_opaque, unshaded;"))),
            ("empty, no vertex", () => Rewritten((@"\nvoid fragment\(\) \{.*?\n\}", "\nvoid fragment() {\n ALBEDO = vec3(.3);\n}"), (@"\nvoid vertex\(\) \{.*?\n\}", ""), (@"render_mode cull_(\w+), depth_draw_opaque[^;]*;", "render_mode cull_$1, depth_draw_opaque, unshaded;"))),
            .. Combined(),
            ("again", () => null),
            ("nothing", () => { var a = Hide(shapes); var b = Hide(lights); return () => { a(); b(); }; }),
        ];
        var rid = viewport.GetViewportRid();
        // "parts=all,no_ssr" measures only those.
        // "join=no_glow+no_sun" takes several of them away together.
        var joined = OS.GetCmdlineUserArgs().Where(a => a.StartsWith("join=")).SelectMany(a => a["join=".Length..].Replace('_', ' ').Split(','))
            .Select(j => (j, (Func<Action?>)(() =>
            {
                var undo = j.Split('+').Select(one => parts.First(p => p.Name == one).Off()).Reverse().ToArray();
                return () => { foreach (var back in undo) back?.Invoke(); };
            })));
        var only = OS.GetCmdlineUserArgs().FirstOrDefault(a => a.StartsWith("parts="))?["parts=".Length..].Replace('_', ' ').Split(',');
        foreach (var (part, off) in parts.Concat(joined).ToArray())
        {
            if (only is not null && !only.Contains(part) && !part.Contains('+')) continue;
            var on = off();
            const int settle = 12, frames = 150;
            var gpu = new double[frames];
            var cpu = new double[frames];
            var each = new double[frames];
            long last = 0;
            for (int i = -settle; i < frames; i++)
            {
                if (stir)
                    foreach (var lamp in lamps)
                        lamp.Position += new Vector3(0, i % 2 == 0 ? .01f : -.01f, 0);
                await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
                long now = System.Diagnostics.Stopwatch.GetTimestamp(); // capture-audit: standalone decor review cost profiler only
                if (i >= 0)
                {
                    gpu[i] = RenderingServer.ViewportGetMeasuredRenderTimeGpu(rid);
                    cpu[i] = RenderingServer.ViewportGetMeasuredRenderTimeCpu(rid);
                    each[i] = System.Diagnostics.Stopwatch.GetElapsedTime(last, now).TotalMilliseconds; // capture-audit: standalone decor review cost profiler only
                }
                last = now;
            }
            Array.Sort(gpu);
            Array.Sort(cpu);
            Array.Sort(each);
            GD.Print(FormattableString.Invariant($"[Cost] {name} | {part,-16} frame={each[frames / 2],6:F2} gpu={gpu[frames / 2],6:F2} cpuMedian={cpu[frames / 2],5:F2} {Load(rid)}"));
            // The engine's own pass timer (--gpu-profile) reports once a second.
            if (OS.GetCmdlineUserArgs().Contains("passes"))
            {
                GD.Print($"[Hold] {name}/{part.Replace(' ', '_')}");
                await ToSignal(GetTree().CreateTimer(2.3), SceneTreeTimer.SignalName.Timeout);
                GD.Print("[Hold] end");
            }
            if (OS.GetCmdlineUserArgs().Contains("pictures"))
            {
                using Image frame = viewport.GetTexture().GetImage();
                frame.SavePng(System.IO.Path.Combine(_output, $"{name}-{part.Replace(' ', '_').Replace(",", "")}.png"));
            }
            on?.Invoke();
        }
    }
}
#endif
