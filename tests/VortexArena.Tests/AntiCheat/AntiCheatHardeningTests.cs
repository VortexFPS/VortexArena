using System.Numerics;
using VortexArena.Common.Config;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests.FairPlay;

public sealed class AntiCheatHardeningTests
{
    private static Player NewHumanPlayer(int id = 1) => new()
    {
        PlayerId = id,
        NetName = $"Player{id}",
        IsBot = false,
        Flags = EntFlags.Client,
    };

    [Fact]
    public void Mean_IgnoresNonFiniteSamplesAndNeverPoisonsToNaN()
    {
        var m = new Mean(5);
        m.Accumulate(2.0, 1.0);
        m.Accumulate(double.NaN, 1.0);
        m.Accumulate(double.PositiveInfinity, 1.0);
        m.Accumulate(4.0, double.NaN);
        m.Accumulate(4.0, -1.0);

        double val = m.Evaluate();
        Assert.True(double.IsFinite(val));
        Assert.Equal(2.0, val, 6);
    }

    [Fact]
    public void SanitizeAndTrackInput_CatchesNaNDeltaTimeAndInvalidAngles_PreservesHonestInput()
    {
        var ac = new VortexArena.Server.AntiCheat();
        var p = NewHumanPlayer();
        ac.Init(p, 0f);

        // Honest 72 Hz input stays unchanged and clean.
        Vector3 honestAngles = new(12.5f, -45.25f, 0f);
        float fwd = 1f, side = -0.5f, up = 0f, dt = 1f / 72f;
        var ok = ac.SanitizeAndTrackInput(p, ref honestAngles, ref fwd, ref side, ref up, ref dt,
            clientTime: 0.014f, minDt: 0.002f, maxDt: 0.05f, enforceClockBudget: true);

        Assert.False(ok.HadInvalidFields);
        Assert.False(ok.ClockBudgetExceeded);
        Assert.Equal(12.5f, honestAngles.X, 4);
        Assert.Equal(-45.25f, honestAngles.Y, 4);
        Assert.Equal(1f / 72f, dt, 6);

        // Malicious NaN DeltaTime & NaN ViewAngles must NEVER pass through unclamped.
        Vector3 badAngles = new(float.NaN, float.PositiveInfinity, 200f);
        float bf = float.NaN, bs = 5f, bu = -3f, bdt = float.NaN;
        var bad = ac.SanitizeAndTrackInput(p, ref badAngles, ref bf, ref bs, ref bu, ref bdt,
            clientTime: 0.028f, minDt: 0.002f, maxDt: 0.05f, enforceClockBudget: true);

        Assert.True(bad.HadInvalidFields);
        Assert.True(float.IsFinite(badAngles.X) && float.IsFinite(badAngles.Y) && float.IsFinite(badAngles.Z));
        Assert.True(float.IsFinite(bdt) && bdt >= 0.002f && bdt <= 0.05f);
        Assert.InRange(bf, -1f, 1f);
        Assert.InRange(bs, -1f, 1f);
        Assert.InRange(bu, -1f, 1f);
        Assert.Equal(1, ac.EvaluateDeterministicViolations(p).InvalidInputCount);
    }

    [Fact]
    public void SlidingClockBudget_AllowsNormal72Hz_FlagsAndClampsSustainedSpeedhack()
    {
        var ac = new VortexArena.Server.AntiCheat();
        var clean = NewHumanPlayer(1);
        var speed = NewHumanPlayer(2);
        ac.Init(clean, 0f);
        ac.Init(speed, 0f);

        const float tickDt = 1f / 72f;
        for (int i = 1; i <= 360; i++) // 5 seconds
        {
            float now = i * tickDt;
            Vector3 a1 = new(0f, 30f, 0f);
            float f1 = 1f, s1 = 0f, u1 = 0f, dt1 = tickDt;
            var r1 = ac.SanitizeAndTrackInput(clean, ref a1, ref f1, ref s1, ref u1, ref dt1, now, 0.002f, 0.05f, enforceClockBudget: true);
            Assert.False(r1.ClockBudgetExceeded);

            // Simulated speedhack feeding 1.5x simulated time per server tick.
            Vector3 a2 = new(0f, 30f, 0f);
            float f2 = 1f, s2 = 0f, u2 = 0f, dt2 = tickDt * 1.5f;
            ac.SanitizeAndTrackInput(speed, ref a2, ref f2, ref s2, ref u2, ref dt2, now, 0.002f, 0.05f, enforceClockBudget: true);
        }

        var cleanSummary = ac.EvaluateDeterministicViolations(clean);
        var speedSummary = ac.EvaluateDeterministicViolations(speed);
        Assert.Equal(0, cleanSummary.ClockBudgetExceededCount);
        Assert.False(cleanSummary.ShouldFlag);
        Assert.True(speedSummary.ClockBudgetExceededCount >= 24);
        Assert.True(speedSummary.ShouldFlag);
    }

    [Fact]
    public void FixAngleSuppression_ScalesWithLivePingProvider()
    {
        var ac = new VortexArena.Server.AntiCheat();
        var p = NewHumanPlayer();
        ac.PingProvider = _ => 150f; // 150 ms ping
        ac.Init(p, 10f);
        ac.FixAngle(p, serverTime: 10f, pingMs: ac.PingProvider(p));

        // 0.15s + 0.2s = 0.35s suppression window -> suppressed at 10.30s, expired at 10.40s.
        Assert.True(ac.IsFixAngleSuppressed(p, 10.30f));
        Assert.False(ac.IsFixAngleSuppressed(p, 10.40f));
    }

    [Fact]
    public void WelcomeBriefing_IncludesFairPlayDisclosureOnlyWhenTelemetryEnabled()
    {
        var world = new GameWorld(new CollisionWorld());
        world.Boot();

        world.Services.Cvars.Set("sv_anticheat_telemetry", "0");
        string offDetails = world.BuildJoinWelcomeDetails();
        Assert.DoesNotContain("Fair-play notice", offDetails);

        world.Services.Cvars.Set("sv_anticheat_telemetry", "1");
        string onDetails = world.BuildJoinWelcomeDetails();
        Assert.Contains("Fair-play notice", onDetails);
        Assert.Contains("anonymized gameplay telemetry", onDetails);
    }
}
