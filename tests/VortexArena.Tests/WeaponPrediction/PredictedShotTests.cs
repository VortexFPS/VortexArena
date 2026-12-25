using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Engine.Simulation;
using VortexArena.Net;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests.WeaponPrediction;

/// <summary>
/// What a predicted shot shows. The client draws and plays its shots at once and leaves out the server's copies,
/// so both must produce the same effects and sounds for the same command (planning/specs/predicted-weapons.md,
/// sections 4.4 and 8).
/// </summary>
[Collection("GlobalState")]
public sealed class PredictedShotTests : IDisposable
{
    private readonly record struct Shown(uint Seq, long Key, string Name, Vector3 At, Vector3 To, int Count);

    /// <summary>Everything one side showed for the shooter's shots, by the command it came from.</summary>
    private sealed class Record(Entity shooter) : IEffectSink, ISoundService
    {
        public readonly List<Shown> Items = new();

        public void Emit(in EffectRequest request)
        {
            if (!ReferenceEquals(WeaponShot.Actor, shooter) || (request.Count == 0 && !request.IsTrail))
                return;
            Items.Add(new Shown(WeaponShot.Seq, PredictedShotLedger.EffectKey(request.Effect, request.EffectName),
                request.EffectName, request.Origin, request.Velocity, request.Count));
        }

        public void Emit(FireballBlastEffect effect) { }
        public void Emit(AttachedDamageHit hit) { }

        public void Heard(SoundEvent sound)
        {
            if (sound.Source is null)
                PlayAt(sound.Origin, sound.Channel, sound.Sample);
            else if (!sound.Stop)
                Play(sound.Source, sound.Channel, sound.Sample, loop: sound.Loop);
        }

        public void Play(Entity e, SoundChannel channel, string sample, float volume = 1f, float attenuation = 1f,
            bool loop = false, float pitch = 1f)
        {
            // The rare ricochet is rolled by each side on its own: one more or less does no harm.
            if (!loop && ReferenceEquals(e, shooter) && ReferenceEquals(WeaponShot.Actor, shooter) && !sample.Contains("/ric"))
                Items.Add(new Shown(WeaponShot.Seq, PredictedShotLedger.SoundKey((int)channel, true), sample, default, default, 0));
        }

        public void PlayAt(Vector3 point, SoundChannel channel, string sample, float volume = 1f, float attenuation = 1f)
        {
            // The beam's fly-by is for the people it passes, not for the shooter.
            if (ReferenceEquals(WeaponShot.Actor, shooter) && !sample.Contains("nexwhoosh"))
                Items.Add(new Shown(WeaponShot.Seq, PredictedShotLedger.SoundKey((int)channel, false), "impact sound", point, default, 0));
        }

        public void Stop(Entity e, SoundChannel channel) { }
    }

    private readonly ITestOutputHelper _out;
    private readonly IEffectSink _savedSink = EffectEmitter.Sink;

    public PredictedShotTests(ITestOutputHelper output) => _out = output;

    public void Dispose() => EffectEmitter.Sink = _savedSink;

    private static (Record Server, Record Client) Watch(PredictedWeaponsRig rig)
    {
        var server = new Record(rig.Shooter);
        var client = new Record(rig.Client.Player);
        EffectEmitter.Sink = server;
        ((SoundService)rig.World.Services.Sound).Broadcast += server.Heard;
        rig.Client.Context.Effects = client;
        rig.Client.Services.SoundOutput = client;
        return (server, client);
    }

    public static IEnumerable<object[]> CoreWeapons() => WeaponPredictorTests.CoreWeapons();

    [Theory]
    [MemberData(nameof(CoreWeapons))]
    public void A_Shot_Looks_And_Sounds_The_Same_On_Both_Sides(string weapon)
    {
        foreach (InputButtons fire in new[] { InputButtons.Attack, InputButtons.Attack2 })
        {
            // Close enough to the wall at x = 2000 for the shorter shots to reach it.
            var rig = new PredictedWeaponsRig { Latency = 0.05, Jitter = 0.002 };
            rig.World.Services.Entities.SetOrigin(rig.Shooter, new Vector3(1700f, 0f, 25f));
            rig.Arm(weapon);
            var (server, client) = Watch(rig);

            rig.Run(1.5, fire);
            rig.Run(1.0);

            _out.WriteLine($"{weapon} {fire}: {client.Items.Count} things shown, kinds: "
                + string.Join(", ", client.Items.Select(i => i.Name).Distinct()));
            AssertSame(server.Items, client.Items);
        }
    }

    private static void AssertSame(List<Shown> server, List<Shown> client)
    {
        Assert.Equal(server.Select(s => (s.Seq, s.Name, s.Count)), client.Select(s => (s.Seq, s.Name, s.Count)));
        foreach ((Shown a, Shown b) in server.Zip(client))
        {
            Assert.True(Vector3.Distance(a.At, b.At) < 0.1f, $"{a} on the server, {b} on the client");
            Assert.True(Vector3.Distance(a.To, b.To) < 0.1f, $"{a} on the server, {b} on the client");
        }
    }

    [Fact]
    public void Spread_Kept_Secret_Changes_Where_Shots_Land_And_Nothing_Else()
    {
        var rig = new PredictedWeaponsRig(cvars => cvars.Set("sv_predict_spread", "0")) { Latency = 0.05 };
        rig.World.Services.Entities.SetOrigin(rig.Shooter, new Vector3(1500f, 0f, 25f));
        rig.Arm("machinegun");
        Assert.Equal(0u, rig.Shooter.WeaponSpreadKey);
        var (server, client) = Watch(rig);
        int corrections = rig.Client.Corrections;

        rig.Run(2.0, InputButtons.Attack);
        rig.Run(0.5);

        Assert.NotEmpty(client.Items);
        Assert.Equal(server.Items.Count(i => i.Name.Contains("muzzleflash")), client.Items.Count(i => i.Name.Contains("muzzleflash")));
        Assert.Contains(server.Items.Zip(client.Items), p => Vector3.Distance(p.First.To, p.Second.To) > 0.5f);
        Assert.Equal(corrections, rig.Client.Corrections);
    }

    [Theory]
    [InlineData("vortex", false)]
    [InlineData("vortex", true)]
    [InlineData("vaporizer", false)]
    [InlineData("machinegun", false)]
    [InlineData("machinegun", true)]
    [InlineData("shotgun", false)]
    [InlineData("shotgun", true)]
    public void Shots_Meet_The_Other_Players_On_Both_Sides(string weapon, bool corpse)
    {
        // Nobody may die or be pushed away here: the client's picture of them is a snapshot old.
        var rig = new PredictedWeaponsRig { Latency = 0.03 };
        rig.Arm(weapon);
        Player other = rig.AddOther("other", new Vector3(400f, 6f, 25f));
        rig.Run(0.5);
        other.TakeDamage = DamageMode.No;
        if (corpse)
        {
            // Lying in the way at the shooter's eye height.
            other.DeadState = DeadFlag.Dead;
            other.IsCorpse = true;
            other.Solid = Solid.Corpse;
            rig.World.Services.Entities.SetSize(other, other.Mins, PlayerBody.CorpseMaxs(other.Mins, other.Maxs));
            other.MoveType = MoveType.None;
            rig.World.Services.Entities.SetOrigin(other, new Vector3(400f, 6f, 25f));
        }
        Vector3 eye = rig.Shooter.Origin + rig.Shooter.ViewOfs;
        rig.ShowToClient(other);
        Entity standIn = rig.Others.Of(2)!;
        Assert.Equal(other.Mins, standIn.Mins);
        Assert.Equal(other.Maxs, standIn.Maxs);
        Assert.Equal(other.Solid, standIn.Solid);

        // Look down far enough to meet the middle of whatever is there.
        var toOther = other.Origin + (other.Mins + other.Maxs) * 0.5f - eye;
        rig.Pitch = -MathF.Atan2(toOther.Z, toOther.X) * 180f / MathF.PI;
        var (server, client) = Watch(rig);
        rig.Run(0.6, InputButtons.Attack);
        rig.Run(0.3);

        _out.WriteLine(string.Join("\n", client.Items.Take(12)));
        Assert.NotEmpty(client.Items);
        AssertSame(server.Items, client.Items);
    }

    [Fact]
    public void Melee_Swings_The_Same_On_Both_Sides()
    {
        var rig = new PredictedWeaponsRig { Latency = 0.03 };
        rig.World.Services.Entities.SetOrigin(rig.Shooter, new Vector3(1950f, 0f, 25f));
        rig.Arm("shotgun");
        var (server, client) = Watch(rig);

        rig.Run(2.5, InputButtons.Attack2);
        rig.Run(0.8);

        _out.WriteLine(string.Join("\n", client.Items.Take(12)));
        Assert.NotEmpty(client.Items);
        AssertSame(server.Items, client.Items);
    }

    /// <summary>Commands are run again whenever the server disagrees. Nothing may be seen or heard twice for it.</summary>
    [Fact]
    public void Corrections_Show_Nothing_Again()
    {
        var rig = new PredictedWeaponsRig { Latency = 0.06, Loss = 0.08 };
        rig.Arm("machinegun", "vortex");
        var late = new List<uint>();
        var sink = new NewestOnly(rig, late);
        rig.Client.Context.Effects = sink;

        for (int i = 0; i < 12; i++)
            rig.Run(0.3, i % 3 != 2 ? InputButtons.Attack : 0, i % 4 == 0 ? 10 : 0);

        Assert.True(rig.Client.Corrections > 0);
        Assert.True(sink.Count > 0);
        Assert.Empty(late);
    }

    private sealed class NewestOnly(PredictedWeaponsRig rig, List<uint> late) : IEffectSink
    {
        public int Count;
        public void Emit(in EffectRequest request)
        {
            Count++;
            if (WeaponShot.Seq != rig.Inputs.NextSeq - 1)
                late.Add(WeaponShot.Seq);
        }
        public void Emit(FireballBlastEffect effect) { }
        public void Emit(AttachedDamageHit hit) { }
    }

    [Theory]
    [MemberData(nameof(CoreWeapons))]
    public void The_Servers_Copies_Of_Predicted_Shots_Are_Left_Out(string weapon)
    {
        var rig = new PredictedWeaponsRig { Latency = 0.05, Jitter = 0.002 };
        rig.World.Services.Entities.SetOrigin(rig.Shooter, new Vector3(1700f, 0f, 25f));
        rig.Arm(weapon);
        var (server, _) = Watch(rig);
        var output = new PredictedShotOutput(rig.Client.Shots, rig.Client.Player);
        rig.Client.Context.Effects = output;
        rig.Client.Services.SoundOutput = output;

        int heard = 0;
        for (int i = 0; i < 60; i++)
        {
            rig.Run(0.05, i % 12 < 8 ? InputButtons.Attack : 0);
            for (; heard < server.Items.Count; heard++)
                Assert.True(rig.Client.Shots.Covers(server.Items[heard].Seq, server.Items[heard].Key), $"{server.Items[heard]}");
        }
        Assert.True(heard > 0);
        Assert.False(output.IsEmpty);
    }

    [Fact]
    public void Shots_Fired_While_Not_Predicting_Come_From_The_Server()
    {
        var rig = new PredictedWeaponsRig { Latency = 0.05 };
        rig.Arm("machinegun");
        var (server, client) = Watch(rig);
        rig.Client.Enabled = false;

        rig.Run(1.0, InputButtons.Attack);

        Assert.Empty(client.Items);
        Assert.NotEmpty(server.Items);
        Assert.All(server.Items, i => Assert.False(rig.Client.Shots.Covers(i.Seq, i.Key)));
        Assert.True(rig.Client.ServerNamesShots);
    }
}
