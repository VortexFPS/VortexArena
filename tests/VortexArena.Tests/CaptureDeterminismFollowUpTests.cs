using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using VortexArena.Common.Presentation;
using VortexArena.Engine.Particles;
using VortexArena.Net.Capture;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// [T65] The bit-identical capture review round (video-capture.md §11.7): the surface-shader clock rewrite, the
/// particle worker's private generator (a reseed never lands mid-run), and the rehearsal setting's plumbing.
/// </summary>
public sealed class CaptureDeterminismFollowUpTests
{
    // ---------------------------------------------------------------------------------------------
    //  CaptureShaderTime
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Shader_Time_Rewrite_Replaces_Every_Time_Token_And_Declares_The_Global_After_The_Header()
    {
        const string code = "// TIME in a comment before the header stays\n"
                            + "shader_type spatial;\nrender_mode unshaded, blend_add;\n\nuniform float LIFETIME_SCALE = 1.0;\n"
                            + "void fragment() {\n    vec2 uv = UV + vec2(0.1) * TIME;\n    float t = sin(TIME*2.0)+LIFETIME_SCALE;\n}\n";
        string rewritten = CaptureShaderTime.Rewrite(code);
        Assert.DoesNotContain("* TIME", rewritten);
        Assert.DoesNotContain("sin(TIME", rewritten);
        Assert.Contains("vec2(0.1) * va_capture_time", rewritten);
        Assert.Contains("sin(va_capture_time*2.0)", rewritten);
        Assert.Contains("LIFETIME_SCALE", rewritten); // a token containing TIME is not touched
        Assert.StartsWith("// TIME in a comment", rewritten);
        // The declaration follows render_mode (never between shader_type and render_mode), exactly once.
        int mode = rewritten.IndexOf("render_mode", StringComparison.Ordinal);
        int decl = rewritten.IndexOf(CaptureShaderTime.Declaration, StringComparison.Ordinal);
        Assert.True(decl > mode);
        Assert.Equal(decl, rewritten.LastIndexOf("global uniform float va_capture_time;", StringComparison.Ordinal)
                           - CaptureShaderTime.Declaration.IndexOf("global", StringComparison.Ordinal));
        Assert.True(decl < rewritten.IndexOf("void fragment", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("shader_type spatial;\nvoid fragment() { ALBEDO = vec3(1.0); }\n")] // no TIME: untouched
    [InlineData("void fragment() { ALBEDO = vec3(TIME); }\n")]                     // no header to anchor to
    public void Shader_Time_Rewrite_Leaves_Sources_It_Cannot_Or_Need_Not_Change(string code)
        => Assert.Same(code, CaptureShaderTime.Rewrite(code));

    [Fact]
    public void Shader_Time_Rewrite_Works_Without_A_Render_Mode_And_For_Particle_Shaders()
    {
        string spatial = CaptureShaderTime.Rewrite("shader_type spatial;\nvoid vertex() { VERTEX.y += TIME; }\n");
        Assert.Equal("shader_type spatial;\n" + CaptureShaderTime.Declaration + "\nvoid vertex() { VERTEX.y += va_capture_time; }\n", spatial);
        string particles = CaptureShaderTime.Rewrite("shader_type particles;\nvoid process() { VELOCITY.x = TIME; }\n");
        Assert.Contains("global uniform float va_capture_time;", particles);
        Assert.Contains("VELOCITY.x = va_capture_time;", particles);
    }

    [Fact]
    public void Shader_Time_Apply_Only_Rewrites_Under_Capture_And_Publish_Wraps_Like_Time()
    {
        const string code = "shader_type spatial;\nvoid fragment() { ALPHA = fract(TIME); }\n";
        lock (VisualRandomStaticGate.Lock) // the process-wide switch
        {
            try
            {
                PresentationDeterminism.Disable();
                CaptureShaderTime.MarkUniformRegistered();
                Assert.Same(code, CaptureShaderTime.Apply(code)); // live play: Godot's TIME, untouched
                PresentationDeterminism.Enable(() => 0);
                Assert.Contains(CaptureShaderTime.Uniform, CaptureShaderTime.Apply(code));
            }
            finally
            {
                PresentationDeterminism.Disable();
                CaptureShaderTime.ResetRegistrationForTests();
            }
        }
        Assert.Equal(0f, CaptureShaderTime.Publish(0));
        Assert.Equal(0f, CaptureShaderTime.Publish(double.NaN));
        Assert.Equal(1.5f, CaptureShaderTime.Publish(1.5));
        Assert.Equal(2f, CaptureShaderTime.Publish(CaptureShaderTime.RolloverSeconds + 2));
    }

    // ---------------------------------------------------------------------------------------------
    //  VisualParticleRng: the particle worker never sees a reseed mid-run
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Particle_Rng_Adopts_A_Reseed_Only_At_Sync()
    {
        var set = new VisualRandomSet(5);
        var rng = new VisualParticleRng(set);
        var reference = new VisualRng(VisualRandomSet.StreamSeed(5, (int)VisualStream.Particles));
        Assert.Equal(reference.NextRaw31(), rng.NextRaw());

        set.Reseed(99); // main thread, while (say) a worker run is in flight
        var stale = new VisualRng(VisualRandomSet.StreamSeed(5, (int)VisualStream.Particles));
        stale.NextRaw31();
        Assert.Equal(stale.NextRaw31(), rng.NextRaw()); // the run in flight keeps drawing its own sequence

        rng.Sync(); // the next sync point
        var fresh = new VisualRng(VisualRandomSet.StreamSeed(99, (int)VisualStream.Particles));
        Assert.Equal(fresh.NextRaw31(), rng.NextRaw());
        rng.Sync(); // nothing changed: no reseed, the sequence continues
        Assert.Equal(fresh.NextRaw31(), rng.NextRaw());

        set.Reseed(99); // the same seed again is still a reseed (a second seek to the same instant restarts it)
        rng.Sync();
        Assert.Equal(new VisualRng(VisualRandomSet.StreamSeed(99, (int)VisualStream.Particles)).NextRaw31(), rng.NextRaw());
        Assert.Equal(0, set.Get(VisualStream.Particles).Draws); // the shared stream itself is never drawn from
    }

    [Fact]
    public void Particle_Rng_Follows_A_Swapped_Process_Set()
    {
        lock (VisualRandomStaticGate.Lock)
        {
            VisualRandomSet saved = VisualRandom.Current;
            try
            {
                VisualRandom.Current = new VisualRandomSet(1);
                var rng = new VisualParticleRng();
                int a = rng.NextRaw();
                VisualRandom.Current = new VisualRandomSet(1);
                rng.Sync();
                Assert.Equal(a, rng.NextRaw()); // a new set with the same seed restarts the same sequence
            }
            finally
            {
                VisualRandom.Current = saved;
            }
        }
    }

    [Fact]
    public void A_Reseed_During_A_Worker_Run_Reaches_The_Particles_At_The_Next_Begin_Whatever_The_Timing()
    {
        // The threaded runner, a reseed issued while each run is on the worker, and a random stall on the worker:
        // the pools must be identical, byte for byte, across schedules (before the fix the reseed raced the worker's
        // draws on the shared stream).
        byte[] Pool(int? jitterSeed)
        {
            var set = new VisualRandomSet(3);
            var services = new ParticleTestServices(new ParticleAnalyticWorld(), new MutableClock(), collisions: false);
            var sim = new ParticleSim(new VisualParticleRng(set), 256, 4096) { Cvars = services.Cvars, Trace = services.Trace };
            using var runner = new ParticleSimRunner(sim) { Threaded = true };
            var jitter = jitterSeed is { } js ? new Random(js) : null;
            ParticleEmitterInfo[] blocks =
            {
                new()
                {
                    Type = ParticleType.Spark, Blend = ParticleBlend.Add, CountMultiplier = 1f, TimeMin = 0.5f, TimeMax = 2f,
                    AlphaMin = 200f, AlphaMax = 256f, AlphaFade = 60f, SizeMin = 1f, SizeMax = 2f, Gravity = 1f,
                    Color0 = 0xFF8020, Color1 = 0xFFFF80, Tex0 = 40, Tex1 = 44, StainTex0 = -1, StainTex1 = -1,
                    VelocityJitter = new Vector3(300f, 300f, 300f), OriginJitter = new Vector3(4f, 4f, 4f),
                },
            };
            void Spin()
            {
                if (jitter is null) return;
                int n;
                lock (jitter) n = jitter.Next(0, 50_000);
                Thread.SpinWait(n);
            }
            float t = 0;
            for (int frame = 0; frame < 120; frame++)
            {
                runner.Spawn(blocks, 8f, new Vector3(frame, 0, 50), new Vector3(frame, 0, 50), Vector3.Zero, Vector3.Zero);
                t += 1f / 60;
                runner.Begin(t, new ParticleSim.UpdateSettings(false, 800f, false), Spin);
                if (frame % 10 == 5)
                    set.Reseed((ulong)frame); // mid-run, from the main thread
            }
            runner.Join();
            return MemoryMarshal.AsBytes(sim.Pool.AsSpan(0, sim.HighWater)).ToArray();
        }
        byte[] calm = Pool(null);
        Assert.True(calm.Length > 0);
        foreach (int seed in new[] { 11, 12, 13, 14 })
            Assert.Equal(calm, Pool(seed));
    }

    // ---------------------------------------------------------------------------------------------
    //  The rehearsal: every render rehearses (T65 hardening; the opt-in's spellings still parse)
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Every_Render_Job_Rehearses_And_The_Old_Opt_In_Spellings_Still_Parse()
    {
        // The flag is accepted and changes nothing; no cvar is registered for it any more.
        CaptureCommandLine cl = CaptureCommandLine.Parse(
            new[] { "--playdemo", "m.xgd", "--capture", "out.avi", "--capture-rehearse" },
            new CaptureSettings(), d => "/demos/" + d, _ => null, Path.GetTempPath());
        Assert.Empty(cl.Errors);
        Assert.Single(cl.Jobs);
        Assert.DoesNotContain(CaptureCvars.All, c => c.Name == "capturevideo_rehearse");

        // A job file written for the opt-in still loads; "rehearse": false changes nothing, a non-boolean is an error.
        const string json = """{ "version": 1, "demo": "m.xgd", "defaults": { "rehearse": true }, "jobs": [ { "out": "a.avi" }, { "out": "b.avi", "rehearse": false } ] }""";
        Assert.True(CaptureJobFile.TryParse(json, "/b", new CaptureSettings(), d => "/demos/" + d, out var jobs, out var errors),
            string.Join("; ", errors));
        Assert.Equal(2, jobs.Count);
        Assert.DoesNotContain("rehearse", CaptureJobFile.Write(jobs));
        Assert.False(CaptureJobFile.TryParse("""{ "version": 1, "demo": "m.xgd", "jobs": [ { "out": "a.avi", "rehearse": 1 } ] }""",
            "/b", new CaptureSettings(), d => d, out _, out errors));
        Assert.Contains(errors, e => e.Contains("rehearse", StringComparison.Ordinal));

        // The render job always rehearses, whatever an older file said.
        var render = new CaptureRenderJob { Demo = "/d.xgd", Start = 1, End = 2, ResultPath = "/r.json" };
        Assert.True(render.Rehearse);
        string off = render.ToJson().Replace("\"rehearse\": true", "\"rehearse\": false", StringComparison.Ordinal);
        Assert.Contains("\"rehearse\": false", off);
        Assert.True(CaptureRenderJob.TryParse(off, out CaptureRenderJob parsed, out string? error), error);
        Assert.True(parsed.Rehearse);
        string absent = render.ToJson().Replace("\"rehearse\": true,", "", StringComparison.Ordinal);
        Assert.True(CaptureRenderJob.TryParse(absent, out parsed, out error), error);
        Assert.True(parsed.Rehearse);
    }
}
