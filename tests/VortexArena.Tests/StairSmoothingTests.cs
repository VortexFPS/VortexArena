using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Services;
using VortexArena.Net;
using Xunit;
using Xunit.Abstractions;
using Keys = VortexArena.Tests.StairCourse.Keys;
using Frame = VortexArena.Tests.StairCourse.Frame;

namespace VortexArena.Tests;

/// <summary>
/// The smoothing of stairs, over courses that the real movement code runs. Lag is how far the drawn height is above
/// the true one; speed is how fast the drawn height changes.
/// </summary>
[Collection("GlobalState")]
public class StairSmoothingTests(ITestOutputHelper output)
{
    private readonly record struct Shot(float Time, float X, float TrueZ, float Z, float Speed, bool OnGround)
    {
        public float Lag => Z - TrueZ;
    }

    private const float Run = 360f; // sv_maxspeed

    private static StairProbe ProbeOf(StairCourse course, float stepHeight = 31f)
    {
        var world = new AnalyticTraceService(course.World);
        return new((from, mins, maxs, to) => world.Trace(from, mins, maxs, to, MoveFilter.NoMonsters, null))
            { StepHeight = stepHeight };
    }

    // As the own view is drawn: every frame, with the floor known from the prediction.
    private static List<Shot> Film(StairCourse course, List<Frame> run, bool look = true)
    {
        var s = new StairSmoother { Probe = look ? ProbeOf(course) : null };
        var film = new List<Shot>();
        for (int i = 0; i < run.Count; i++)
        {
            Frame f = run[i];
            float dt = i == 0 ? 0f : f.Time - run[i - 1].Time;
            Add(film, f, f.Origin.Z + s.Advance(new(f.Origin, f.Velocity, dt, f.OnGround) { GroundNormal = f.Normal }), dt);
        }
        return film;
    }

    private static void Add(List<Shot> film, Frame f, float z, float dt)
        => film.Add(new(f.Time, f.Origin.X, f.Origin.Z, z, film.Count == 0 ? 0f : (z - film[^1].Z) / dt, f.OnGround));

    // As other players are drawn: smoothed on the ticks of the server, blended in between, the floor looked up.
    private static List<Shot> FilmRemote(StairCourse course, List<Frame> ticks, float fps)
    {
        var s = new StairSmoother { Probe = ProbeOf(course), ClockSlack = 1f / 72f };
        var buffer = new InterpolationBuffer();
        var film = new List<Shot>();
        int next = 0;
        for (float now = 0.06f; now < ticks[^1].Time - 0.05f; now += 1f / fps)
        {
            for (; next < ticks.Count && ticks[next].Time <= now + 0.02f; next++)
            {
                Frame f = ticks[next];
                float before = next > 0 ? ticks[next - 1].Time : f.Time - 1f / 72f;
                float offset = s.Advance(new(f.Origin, f.Velocity, f.Time - before, f.OnGround));
                buffer.Note(new Snapshot { Time = f.Time, Origin = f.Origin, StairOffset = offset }, false, before);
            }
            Snapshot p = buffer.Sample(now);
            Add(film, new(now, p.Origin, p.Velocity, ticks[next - 1].OnGround), p.Origin.Z + p.StairOffset, 1f / fps);
        }
        return film;
    }

    private void Print(string name, List<Shot> film) => output.WriteLine(
        $"{name}: speed {film.Min(f => f.Speed):0}..{film.Max(f => f.Speed):0} lag {film.Min(f => f.Lag):0.0}..{film.Max(f => f.Lag):0.0}");

    private static void AssertBetween(List<Shot> film, Func<Shot, float> value, float least, float most, string what)
    {
        foreach (Shot f in film)
            Assert.True(value(f) >= least && value(f) <= most,
                $"{what} {value(f):0.0} not in {least:0.0}..{most:0.0} at t={f.Time:0.000} x={f.X:0}");
    }

    // One even line between two places. Not the speed: the movement code loses a bit of way on every step.
    private static void AssertAngle(List<Shot> film, float slope, float first, float last)
    {
        for (int i = 1; i < film.Count; i++)
            if (film[i - 1].X > first && film[i].X < last)
                Assert.InRange((film[i].Z - film[i - 1].Z) / (film[i].X - film[i - 1].X), 0.8f * slope, 1.2f * slope);
    }

    public static IEnumerable<object[]> Flights()
    {
        foreach (float fps in new[] { 30f, 60f, 144f, 240f, 500f })
            foreach ((float rise, float tread, float speed) in new[]
                { (16f, 32f, Run), (8f, 16f, Run), (24f, 32f, Run), (16f, 32f, 150f), (16f, 32f, 600f),
                  (-16f, 32f, Run), (-8f, 16f, Run), (-16f, 32f, 150f) })
                yield return new object[] { fps, rise, tread, speed };
    }

    [Theory, MemberData(nameof(Flights))]
    public void A_flight_is_climbed_at_its_own_angle(float fps, float rise, float tread, float speed)
    {
        const int steps = 10;
        StairCourse c = StairCourse.Flight(rise, tread, steps);
        // The level speed is kept up, so that the flight has one angle.
        List<Shot> film = Film(c, c.Run(-60f, 0f, fps, (60f + tread * steps) / speed + 0.8f, _ => new(speed), speed));
        Print($"fps {fps} rise {rise} tread {tread} speed {speed}", film);

        // Never more than one step behind, at any speed, and never past it on the other side.
        float step = MathF.Abs(rise);
        if (rise > 0f) AssertBetween(film, f => f.Lag, -step - 0.5f, 0.5f, "lag");
        else if (fps > 30f) AssertBetween(film, f => f.Lag, -2f, step + 0.7f, "lag");

        if (rise > 0f) AssertAngle(film, rise / tread, 2.5f * tread, (steps - 1) * tread - 16f); // the front of the hull climbs
        // And at rest soon after them.
        Assert.InRange(film[^1].Lag, -0.05f, 0.05f);
    }

    [Theory]
    [InlineData(16f, 130f)]
    [InlineData(-16f, 130f)]
    [InlineData(24f, 165f)]
    [InlineData(8f, 90f)]
    public void A_single_step_is_eased(float rise, float fastest)
    {
        foreach (float fps in new[] { 30f, 60f, 144f, 500f })
        {
            StairCourse c = StairCourse.Flight(rise, 32f, 1);
            List<Shot> film = Film(c, c.Run(-60f, 0f, fps, 1f, _ => new(Run), Run));
            Print($"fps {fps} rise {rise}", film);
            float most = film.Where(f => f.OnGround).Max(f => MathF.Abs(f.Speed));
            if (rise > 0f) Assert.InRange(most, 1f, fastest); // off an edge one falls a little first
            float onto = film.First(f => MathF.Abs(f.TrueZ - film[0].TrueZ) > MathF.Abs(rise) - 0.5f).Time;
            AssertBetween(film.Where(f => f.Time > onto + 0.32f).ToList(), f => f.Lag, -0.05f, 0.05f, "lag at rest");
            AssertBetween(film, f => f.Z, film.Min(f => f.TrueZ) - 0.1f, film.Max(f => f.TrueZ) + 0.1f, "height");
        }
    }

    [Fact]
    public void The_path_is_the_same_at_every_frame_rate()
    {
        StairCourse c = StairCourse.Flight(16f, 32f, 8);
        List<Shot> exact = Film(c, c.Run(-60f, 0f, 500f, 1.2f, _ => new(Run), Run));
        var random = new Random(5);
        var others = new[]
        {
            c.Run(-60f, 0f, 60f, 1.2f, _ => new(Run), Run),
            c.Run(-60f, 0f, 144f, 1.2f, _ => new(Run), Run),
            c.Run(-60f, 0f, 0f, 1.2f, _ => new(Run), Run, _ => 0.003f + 0.017f * (float)random.NextDouble()),
        };
        foreach (List<Frame> run in others)
            foreach (Shot f in Film(c, run))
            {
                Shot near = exact.MinBy(e => MathF.Abs(e.X - f.X));
                // The step itself lands up to a frame later; the drawn line may differ by what is climbed in one.
                Assert.InRange(f.Z - near.Z, -4.5f, 4.5f);
            }
    }

    [Theory]
    [InlineData(0.25f)]
    [InlineData(0.5f)]
    [InlineData(0.9f)]
    [InlineData(-0.25f)]
    [InlineData(-0.5f)]
    public void A_ramp_is_followed_without_delay(float slope)
    {
        foreach (float fps in new[] { 60f, 144f, 240f })
        {
            StairCourse c = new StairCourse().Block(-2048f, 0f, 0f).Ramp(0f, 0f, 256f, 256f * slope).Block(256f, 4096f, 256f * slope);
            List<Shot> film = Film(c, c.Run(-60f, 0f, fps, 1.1f, _ => new(Run), Run));
            Print($"fps {fps} slope {slope}", film);
            AssertBetween(film, f => f.Lag, -2.5f, 2.5f, "lag");
        }
    }

    [Fact]
    public void A_jump_and_a_fall_are_shown_as_they_are()
    {
        foreach (float fps in new[] { 60f, 144f })
        {
            StairCourse flat = new StairCourse().Block(-2048f, 4096f, 0f);
            AssertBetween(Film(flat, flat.Run(-60f, 0f, fps, 1.5f, f => new(Run, 0f, f.Time is > 0.1f and < 0.2f), Run)),
                f => f.Lag, -0.6f, 0.6f, "lag of a jump");
            StairCourse ledge = new StairCourse().Block(-2048f, 100f, 0f).Block(100f, 4096f, -200f);
            AssertBetween(Film(ledge, ledge.Run(-60f, 0f, fps, 1.5f, _ => new(Run), Run)), f => f.Lag, -0.6f, 0.6f, "lag of a fall");
        }
    }

    [Fact]
    public void Whatever_a_player_does_on_stairs_stays_within_a_step()
    {
        StairCourse c = StairCourse.Flight(16f, 32f, 12);
        var acts = new (string Name, Func<Frame, Keys> Keys)[]
        {
            ("stop half way", f => new(f.Time < 0.5f ? Run : 0f)),
            ("turn round", f => new(f.Time < 0.5f ? Run : -Run)),
            ("slantwise", _ => new(Run * 0.6f, Run * 0.8f)),
            ("jump half way", f => new(Run, 0f, f.Time is > 0.4f and < 0.5f)),
            ("hop all the way", f => new(Run, 0f, f.Time % 0.1f < 0.05f)),
            ("crouch", _ => new(Run, 0f, false, true)),
            ("back and forth", f => new(f.Time % 0.3f < 0.2f ? Run : -Run)),
        };
        foreach ((string name, Func<Frame, Keys> keys) in acts)
            foreach (float fps in new[] { 60f, 144f, 240f })
            {
                List<Frame> run = c.Run(-60f, 0f, fps, 2.5f, keys, Run);
                List<Shot> film = Film(c, run);
                Print($"{name}, fps {fps}", film);
                AssertBetween(film, f => f.Lag, -20f, 20f, name + ": lag");
                // What the smoothing adds to the player's own motion is bounded: nothing pops.
                for (int i = 1; i < film.Count; i++)
                {
                    float added = MathF.Abs(film[i].Z - film[i - 1].Z - run[i].Velocity.Z * (run[i].Time - run[i - 1].Time));
                    float allowed = 420f * (run[i].Time - run[i - 1].Time) + 1.5f;
                    Assert.True(added <= allowed, $"{name}, fps {fps}: a jolt of {added:0.0} at t={film[i].Time:0.000}");
                }
            }
    }

    // The gravity and jump of the shipped vortex-physics.cfg, which decide where on a flight the hops land.
    private static List<Frame> Hop(StairCourse c, float fps, float seconds, float speed, Func<Frame, bool> jump)
    {
        var cvars = new VortexArena.Engine.Simulation.CvarService();
        cvars.Set("sv_gravity", "730");
        cvars.Set("sv_jumpvelocity", "248");
        return c.Run(-100f, 0f, fps, seconds, f => new(Run, 0f, jump(f)), speed, cvars: cvars);
    }

    // The sharpest change of the drawn speed, in units per second squared, over 1/30 s: shorter ones are not seen.
    private static float Sharpest(List<Shot> film)
    {
        float most = 0f;
        for (int i = 0, j = 0; i < film.Count; i++)
        {
            while (film[i].Time - film[j].Time > 1f / 30f) j++;
            if (film[i].Time - film[j].Time > 0.02f)
                most = MathF.Max(most, MathF.Abs(film[i].Speed - film[j].Speed) / (film[i].Time - film[j].Time));
        }
        return most;
    }

    public static IEnumerable<object[]> Hops()
    {
        foreach ((float rise, float tread) in new[] { (16f, 32f), (8f, 16f), (12f, 24f), (16f, 24f), (24f, 32f), (8f, 32f) })
            foreach (float speed in new[] { 360f, 500f, 700f })
                yield return new object[] { rise, tread, speed };
    }

    [Theory, MemberData(nameof(Hops))]
    public void Hopping_up_a_flight_is_an_even_climb(float rise, float tread, float speed)
    {
        const int steps = 40;
        StairCourse c = StairCourse.Flight(rise, tread, steps);
        var ways = new (string Name, Func<Frame, bool> Jump)[]
        {
            ("held", _ => true),
            ("tapped", f => f.Time % 0.11f < 0.06f), // now and then a moment late
        };
        foreach ((string name, Func<Frame, bool> jump) in ways)
            foreach (float fps in new[] { 60f, 144f, 240f, 500f })
            {
                List<Frame> run = Hop(c, fps, 3f, speed, jump);
                List<Shot> film = Film(c, run);
                // From the first hops on the flight to its top.
                List<Shot> climb = film.Where(f => f.X > 250f && f.X < tread * (steps - 1)).ToList();
                string what = $"{name} fps {fps} rise {rise} tread {tread} speed {speed}";
                Print($"{what} sharpest {Sharpest(climb):0}", climb);
                // A jump or a landing shown as it is comes to 7000 and more.
                // Short hops on a gentle flight can come down between two lifts, and that landing shows.
                bool gentle = rise / tread < 0.3f && speed < 500f && name == "tapped";
                if (!gentle) Assert.True(Sharpest(climb) < 4500f, $"{what}: the view jerks, {Sharpest(climb):0}");
                AssertBetween(climb, f => f.Lag, -24f, 18f, what + ": lag");
            }
    }

    [Fact]
    public void After_hopping_up_a_flight_the_view_settles()
    {
        StairCourse c = StairCourse.Flight(16f, 32f, 12);
        foreach (float fps in new[] { 60f, 144f, 240f, 500f })
        {
            List<Frame> run = Hop(c, fps, 3f, 500f, f => f.Origin.X < 12f * 32f);
            List<Shot> film = Film(c, run);
            Print($"fps {fps}", film);
            float landed = film.Last(f => !f.OnGround).Time;
            foreach (Shot f in film.Where(f => f.Time > landed + 0.5f))
                Assert.InRange(f.Lag, -0.05f, 0.05f);
            AssertBetween(film, f => f.Lag, -24f, 18f, $"fps {fps}: lag");
        }
    }

    [Fact]
    public void Jumping_onto_a_crate_is_no_flight()
    {
        StairCourse c = new StairCourse().Block(-2048f, 0f, 0f).Block(0f, 4096f, 40f);
        foreach (float fps in new[] { 60f, 144f, 240f })
        {
            List<Frame> run = Hop(c, fps, 2f, Run, f => f.Origin.X is > -70f and < -20f);
            Assert.True(run[^1].Origin.Z > 60f, "the player is not on the crate");
            var s = new StairSmoother { Probe = ProbeOf(c) };
            for (int i = 1; i < run.Count; i++)
            {
                s.Advance(new(run[i].Origin, run[i].Velocity, run[i].Time - run[i - 1].Time, run[i].OnGround) { GroundNormal = run[i].Normal });
                Assert.False(s.Hopping, $"fps {fps}: a hop at t={run[i].Time:0.000}");
            }
            Assert.InRange(s.Offset, -0.05f, 0.05f);
        }
    }

    [Fact]
    public void A_blast_while_hopping_up_a_flight_is_shown_as_it_is()
    {
        const float dt = 1f / 144f;
        StairCourse c = StairCourse.Flight(16f, 32f, 40);
        List<Frame> run = Hop(c, 144f, 1.2f, 500f, _ => true);
        var s = new StairSmoother { Probe = ProbeOf(c) };
        bool hopped = false;
        for (int i = 0; i < run.Count; i++)
        {
            s.Advance(new(run[i].Origin, run[i].Velocity, i == 0 ? 0f : dt, run[i].OnGround) { GroundNormal = run[i].Normal });
            hopped |= s.Hopping;
        }
        Assert.True(hopped);
        (Vector3 at, Vector3 velocity) = (run[^1].Origin, run[^1].Velocity with { Z = 900f });
        for (int i = 0; i < 72; i++)
        {
            at += velocity * dt;
            s.Advance(new(at, velocity, dt, false));
            Assert.False(s.Hopping);
            Assert.InRange(s.Offset, -46.6f, 46.6f);
        }
        Assert.InRange(s.Offset, -0.05f, 0.05f);
    }

    [Theory]
    [InlineData(16f, 32f)]
    [InlineData(8f, 16f)]
    [InlineData(12f, 24f)]
    public void Another_player_hops_up_a_flight_as_evenly(float rise, float tread)
    {
        StairCourse c = StairCourse.Flight(rise, tread, 40);
        List<Frame> ticks = Hop(c, 72f, 3f, 500f, _ => true);
        foreach (float fps in new[] { 60f, 144f, 240f })
        {
            List<Shot> climb = FilmRemote(c, ticks, fps).Where(f => f.X > 250f && f.X < tread * 39f).ToList();
            Print($"fps {fps} sharpest {Sharpest(climb):0}", climb);
            Assert.True(Sharpest(climb) < 4500f, $"fps {fps}: the body jerks, {Sharpest(climb):0}");
            AssertBetween(climb, f => f.Lag, -24f, 18f, $"fps {fps}: lag");
        }
    }

    [Theory]
    [InlineData(8f, 14f)]
    [InlineData(16f, 32f)]
    public void Turning_along_a_step_does_not_swing_past_it(float rise, float tread)
    {
        StairCourse c = StairCourse.Flight(rise, tread, 14);
        foreach (float fps in new[] { 60f, 144f, 240f })
            for (float turn = 0.25f; turn < 0.5f; turn += 0.02f)
            {
                List<Shot> film = Film(c, c.Run(-60f, 0f, fps, 1.2f, f => f.Time < turn ? new(Run) : new(0f, Run), Run));
                Print($"rise {rise} fps {fps} turn {turn:0.00}", film);
                AssertBetween(film, f => f.Lag, -rise * 1.5f, 1.2f, $"fps {fps}, turned at {turn:0.00}: lag");
            }
    }

    // Found on real maps: a lip on a step, stairs steeper than they are deep, and steps right before a slope.
    [Theory]
    [InlineData(24f, 8f, 8f)]
    [InlineData(24f, 2.5f, 8f)]
    [InlineData(8f, 2.5f, 24f)]
    [InlineData(16f, 8f, 16f)]
    [InlineData(16f, 11f, 16f, 11f, 16f, 11f, 16f)]
    [InlineData(13f, 11f, 5f, 2f, 3f)]
    [InlineData(24f, 20f, 8f, 20f, 24f, 20f, 8f)]
    public void Steps_close_together_do_not_throw_the_view(params float[] course) // rise, tread, rise, ...
    {
        foreach (float way in new[] { 1f, -1f })
            foreach (float speed in new[] { 150f, Run, 600f })
                foreach (float fps in new[] { 60f, 144f, 240f, 500f })
                {
                    var c = new StairCourse().Block(-2048f, 0f, 0f);
                    float x = 0f, z = 0f;
                    for (int i = 0; i < course.Length; i += 2)
                    {
                        float end = i + 1 < course.Length ? x + course[i + 1] : 4096f;
                        c.Block(x, end, z += way * course[i]);
                        x = end;
                    }
                    List<Frame> run = c.Run(-60f, 0f, fps, 1.2f, _ => new(speed), speed);
                    List<Shot> film = Film(c, run);
                    string name = $"{string.Join(' ', course)} way {way} speed {speed} fps {fps}";
                    Print(name, film);
                    AssertBetween(film, f => f.Lag, -46.6f, 46.6f, name + ": lag");
                    AssertBetween(film, f => f.Z, MathF.Min(0f, z) + film[0].TrueZ - 4f, MathF.Max(0f, z) + film[0].TrueZ + 4f, name + ": height");
                    for (int i = 1; i < film.Count; i++)
                    {
                        float dt = run[i].Time - run[i - 1].Time;
                        float added = MathF.Abs(film[i].Z - film[i - 1].Z - run[i].Velocity.Z * dt);
                        Assert.True(added <= 1.8f * MathF.Max(speed, Run) * dt + 1.5f, $"{name}: a jolt of {added:0.0} at t={film[i].Time:0.000}");
                    }
                    Assert.InRange(film[^1].Lag, -0.05f, 0.05f);
                }
    }

    [Fact]
    public void Random_ground_never_leaves_the_view_behind()
    {
        for (int seed = 0; seed < 60; seed++)
        {
            var random = new Random(seed);
            float Next(float least, float most) => least + (most - least) * (float)random.NextDouble();
            var c = new StairCourse().Block(-2048f, 0f, 0f);
            float x = 0f, z = 0f;
            while (x < 1500f)
            {
                float width = Next(12f, 96f);
                if (random.Next(5) == 0)
                {
                    float to = z + width * Next(-0.6f, 0.6f);
                    c.Ramp(x, z, x + width, to);
                    z = to;
                }
                else
                    c.Block(x, x + width, z += Next(-28f, 28f));
                x += width;
            }
            c.Block(x, 8192f, z);
            float fps = Next(40f, 300f), from = 0f;
            Keys held = new(Run);
            List<Frame> run = c.Run(-60f, 0f, fps, 5f, f =>
            {
                if (f.Time < from) return held;
                from = f.Time + Next(0.05f, 0.6f);
                return held = new(random.Next(4) == 0 ? -Run : Run, Next(-200f, 200f), random.Next(5) == 0, random.Next(8) == 0);
            }, Run, _ => Next(0.5f, 1.5f) / fps);
            List<Shot> film = Film(c, run);
            Assert.All(film, f => Assert.True(float.IsFinite(f.Z)));
            // The eye is 35 above the origin and the feet 24 below it: this far down, the view is still above the floor.
            AssertBetween(film, f => f.Lag, -46.6f, 46.6f, $"seed {seed}: lag");
            // Two high steps within the width of a hull put it over one step behind, but only for a moment.
            float since = 0f;
            foreach (Shot f in film)
            {
                if (MathF.Abs(f.Lag) <= 31f) since = f.Time;
                Assert.True(f.Time - since < 0.2f, $"seed {seed}: over a step behind since t={since:0.000}");
            }
        }
    }

    [Fact]
    public void A_lift_carries_the_view_without_delay()
    {
        // The player's height moves with the lift at 200 u/s, every frame or in the jerks of the server's ticks.
        foreach (bool jerks in new[] { false, true })
        {
            var s = new StairSmoother();
            for (int i = 0; i < 300; i++)
            {
                float t = i / 144f, rise = 200f * (jerks ? MathF.Floor(t * 72f) / 72f : t);
                float offset = s.Advance(new(new(0f, 0f, rise), default, 1f / 144f, true)
                    { GroundNormal = Vector3.UnitZ, OnMover = true, MoverRise = jerks ? 0f : 200f });
                Assert.InRange(offset, -0.6f, 0.6f);
            }
        }
    }

    [Fact]
    public void Another_player_on_a_lift_is_known_by_the_floor()
    {
        var lift = new Entity { Solid = Solid.Bsp };
        float height = 0f;
        var probe = new StairProbe((from, _, _, to) => new TraceResult
        {
            Fraction = 0.1f, EndPos = new(from.X, from.Y, height), PlaneNormal = Vector3.UnitZ, Ent = lift,
        });
        var s = new StairSmoother { Probe = probe, ClockSlack = 1f / 72f };
        for (int i = 0; i < 100; i++)
        {
            height = 250f * i / 72f;
            Assert.Equal(0f, s.Advance(new(new(0f, 0f, height), default, 1f / 72f, true)));
        }
    }

    [Fact]
    public void What_is_no_step_is_taken_at_once()
    {
        static StairSmoother OnStep(out Vector3 at)
        {
            var s = new StairSmoother();
            s.Advance(new(default, default, 0.01f, true) { GroundNormal = Vector3.UnitZ });
            at = new(2f, 0f, 16f);
            Assert.Equal(-16f, s.Advance(new(at, default, 0.01f, true) { GroundNormal = Vector3.UnitZ }), 3);
            return s;
        }

        StairSmoother s = OnStep(out Vector3 at);
        Assert.Equal(0f, s.Advance(new(at + new Vector3(0f, 0f, 20f), default, 0.01f, true) { GroundNormal = Vector3.UnitZ, Snap = true }));
        s = OnStep(out at); // higher than any step
        Assert.Equal(0f, s.Advance(new(at + new Vector3(0f, 0f, 60f), default, 0.01f, true) { GroundNormal = Vector3.UnitZ }));
        s = OnStep(out at); // far away
        Assert.Equal(0f, s.Advance(new(at + new Vector3(900f, 0f, 10f), default, 0.01f, true) { GroundNormal = Vector3.UnitZ }));
        s = OnStep(out at); // turned off
        s.EaseTime = 0f;
        Assert.Equal(0f, s.Advance(new(at, default, 0.01f, true) { GroundNormal = Vector3.UnitZ }));
        s = OnStep(out at); // no time passes: nothing moves
        Assert.Equal(-16f, s.Advance(new(at, default, 0f, true) { GroundNormal = Vector3.UnitZ }), 3);
    }

    [Fact]
    public void A_warpzone_does_not_break_the_glide()
    {
        var s = new StairSmoother();
        s.Advance(new(default, default, 0.01f, true) { GroundNormal = Vector3.UnitZ });
        float before = s.Advance(new(new(2f, 0f, 16f), default, 0.01f, true) { GroundNormal = Vector3.UnitZ });
        s.CrossWarp();
        float after = s.Advance(new(new(5000f, 0f, -900f), default, 0.01f, true) { GroundNormal = Vector3.UnitZ });
        Assert.InRange(after, before, before + 3f);
        for (int i = 1; i < 40; i++)
            after = s.Advance(new(new(5000f, 0f, -900f), default, 0.01f, true) { GroundNormal = Vector3.UnitZ });
        Assert.Equal(0f, after, 2);
    }

    [Fact]
    public void The_view_stays_under_a_ceiling()
    {
        var world = new StairCourse().Block(-500f, 500f, 0f).Block(-500f, 500f, 200f, 80f);
        StairProbe probe = ProbeOf(world);
        Assert.Equal(5f, probe.UnderCeiling(new(0f, 0f, 60f), 5f));
        Assert.Equal(16f, probe.UnderCeiling(new(0f, 0f, 60f), 20f), 1);
        Assert.Equal(20f, probe.UnderCeiling(new(0f, 0f, 30f), 20f));
        Assert.Equal(-20f, probe.UnderCeiling(new(0f, 0f, 60f), -20f));
    }

    [Theory]
    [InlineData(16f, 32f)]
    [InlineData(8f, 16f)]
    [InlineData(-16f, 32f)]
    [InlineData(24f, 32f)]
    public void Another_player_climbs_as_evenly(float rise, float tread)
    {
        StairCourse c = StairCourse.Flight(rise, tread, 10);
        List<Frame> ticks = c.Run(-60f, 0f, 72f, 1.9f, _ => new(Run), Run);
        foreach (float fps in new[] { 60f, 144f, 240f })
        {
            List<Shot> film = FilmRemote(c, ticks, fps);
            Print($"fps {fps} rise {rise}", film);
            float step = MathF.Abs(rise);
            if (rise > 0f) AssertBetween(film, f => f.Lag, -step - 0.5f, 0.5f, "lag");
            else AssertBetween(film, f => f.Lag, -2f, step + 1f, "lag");
            if (rise > 0f)
                AssertAngle(film, rise / tread, 2.5f * tread, 9f * tread - 16f);
            Assert.InRange(film[^1].Lag, -0.05f, 0.05f);
            // Nothing stalls or jerks sideways either.
            for (int i = 2; i < film.Count; i++)
                Assert.InRange((film[i].X - film[i - 1].X) * fps, 0.7f * Run, 1.3f * Run);
        }
    }

    [Fact]
    public void Another_player_on_a_ramp_or_in_the_air_has_no_delay()
    {
        StairCourse ramp = new StairCourse().Block(-2048f, 0f, 0f).Ramp(0f, 0f, 256f, 128f).Block(256f, 4096f, 128f);
        StairCourse ledge = new StairCourse().Block(-2048f, 100f, 0f).Block(100f, 4096f, -200f);
        StairCourse flat = new StairCourse().Block(-2048f, 4096f, 0f);
        AssertBetween(FilmRemote(ramp, ramp.Run(-60f, 0f, 72f, 1.2f, _ => new(Run), Run), 144f), f => f.Lag, -2f, 2f, "ramp");
        AssertBetween(FilmRemote(ledge, ledge.Run(-60f, 0f, 72f, 1.2f, _ => new(Run), Run), 144f), f => f.Lag, -1f, 1f, "ledge");
        AssertBetween(FilmRemote(flat, flat.Run(-60f, 0f, 72f, 1.2f, f => new(Run, 0f, f.Time is > 0.1f and < 0.2f), Run), 144f),
            f => f.Lag, -1f, 1f, "jump");
    }

    [Fact]
    public void A_step_does_not_stop_the_interpolation_but_a_teleport_does()
    {
        const float tick = 1f / 72f;
        static InterpolationBuffer Walk(Vector3 jump)
        {
            var b = new InterpolationBuffer();
            for (int i = 0; i < 6; i++)
                b.Note(new Snapshot { Time = i * tick, Origin = new Vector3(5f * i, 0f, 0f) + (i == 5 ? jump : default) }, false, (i - 1) * tick);
            return b;
        }
        // Half way through the last tick: between its ends, or at its end already.
        Assert.Equal(22.5f, Walk(new(0f, 0f, 24f)).Sample(4.5f * tick).Origin.X, 1);
        Assert.NotEqual(42.5f, Walk(new(40f, 0f, 0f)).Sample(4.5f * tick).Origin.X, 1);
        Assert.NotEqual(50f, Walk(new(0f, 0f, 100f)).Sample(4.5f * tick).Origin.Z, 1);
    }
}
