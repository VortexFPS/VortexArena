using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests.WeaponPrediction;

/// <summary>
/// The small parts that let the client and the server talk about the same shot: the command's name on the wire,
/// the list of what was already shown, and how far back the server looks for a shot
/// (planning/specs/predicted-weapons.md, sections 4.4 and 7).
/// </summary>
public class ShotIdentityTests
{
    private const long Flash = 1, Impact = 2;

    [Fact]
    public void Primary_Slot_Retains_The_Weapon_Clock_Owner()
    {
        var actor = new Entity { HasWeaponClock = true, WeaponClock = 8.5 };
        Assert.Same(actor, actor.WeaponState(new WeaponSlot(0)).Owner);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Ragdoll_And_Extended_Fields_Can_Change_And_Clear_Independently(int extension)
    {
        var empty = NetEntityState.Empty(42);
        var state = empty;
        state.Ragdoll = new byte[] { 42, 17 };
        if ((extension & 1) != 0)
            (state.Hat, state.Cape) = (6, 9);
        if ((extension & 2) != 0)
            state.Shot = new ProjectileShot(7, 40000, 3, 12.5f);

        var writer = new BitWriter();
        EntityStateCodec.WriteDelta(writer, empty, state);
        Assert.Equal(extension == 0 ? 0x40 : 0xc0, writer.WrittenSpan[3]);
        if (extension != 0)
            Assert.Equal(extension, writer.WrittenSpan[4]);
        EntityStateCodec.WriteDelta(writer, state, empty);
        writer.WriteByte(99);
        var reader = new BitReader(writer.WrittenSpan);
        var got = EntityStateCodec.ReadDelta(ref reader, empty);
        Assert.Equal(state.Ragdoll, got.Ragdoll);
        Assert.Equal((state.Hat, state.Cape, state.Shot), (got.Hat, got.Cape, got.Shot));
        var cleared = EntityStateCodec.ReadDelta(ref reader, got);
        Assert.Equal(EntityField.None, NetEntityState.Diff(empty, cleared));
        Assert.Equal(99, reader.ReadByte());
        Assert.False(reader.BadRead);
    }

    [Fact]
    public void Missing_Extension_Byte_Fails_The_Read()
    {
        var reader = new BitReader(new byte[] { 0, 0, 0, 0x80 });
        EntityStateCodec.ReadDelta(ref reader, NetEntityState.Empty(1));
        Assert.True(reader.BadRead);
    }

    // --- the ledger ---

    [Fact]
    public void Only_What_Was_Shown_For_A_Command_Is_Left_Out()
    {
        PredictedShotLedger ledger = Ledger(commands: 20);
        ledger.Showed(5, Flash);

        Assert.True(ledger.Covers(5, Flash));
        Assert.True(ledger.Covers(5, Flash)); // a shotgun's pellets each have an impact of the same kind
        Assert.False(ledger.Covers(5, Impact)); // the client saw no impact, so the server's is news
        Assert.False(ledger.Covers(0, Flash));
        Assert.False(ledger.Covers(4000, Flash)); // never issued
    }

    [Fact]
    public void A_Shot_The_Server_Fired_A_Few_Commands_Later_Is_Still_The_Same_Shot()
    {
        PredictedShotLedger ledger = Ledger(commands: 40);
        ledger.Showed(10, Flash);
        ledger.Showed(10, Impact);

        Assert.True(ledger.Covers(13, Flash));
        Assert.True(ledger.Covers(13, Impact));
        Assert.False(ledger.Covers(15, Flash)); // another shot: the client's was already matched
    }

    [Fact]
    public void A_Shot_The_Client_Did_Not_Fire_Is_Shown_Even_Next_To_Ones_It_Did()
    {
        // The server's clock was one shot ahead: it fires on 13, 20 and 27, the client only on 20 and 27.
        PredictedShotLedger ledger = Ledger(commands: 40);
        ledger.Showed(20, Flash);
        ledger.Showed(27, Flash);

        int shown = 0;
        foreach (uint seq in new uint[] { 13, 20, 27 })
            if (!ledger.Covers(seq, Flash)) shown++;
        Assert.Equal(1, shown);
    }

    [Fact]
    public void Shots_Too_Far_Apart_Are_Different_Shots()
    {
        PredictedShotLedger ledger = Ledger(commands: 40);
        ledger.Showed(10, Flash);
        Assert.False(ledger.Covers(10 + 16, Flash)); // 0.16 s later
    }

    [Fact]
    public void Two_Shots_Close_Together_Are_Told_Apart()
    {
        PredictedShotLedger ledger = Ledger(commands: 40);
        ledger.Showed(10, Flash);
        ledger.Showed(18, Flash);

        Assert.True(ledger.Covers(11, Flash));
        Assert.True(ledger.Covers(19, Flash));
        Assert.False(ledger.Covers(27, Flash));
    }

    private static PredictedShotLedger Ledger(uint commands)
    {
        var ledger = new PredictedShotLedger();
        for (uint seq = 1; seq <= commands; seq++)
            ledger.CommandRan(seq, seq * 0.01);
        return ledger;
    }

    // --- names on the wire ---

    [Theory]
    [InlineData(1u, 1u)]
    [InlineData(70000u, 70000u)]
    [InlineData(65535u, 65600u)]
    [InlineData(65536u, 65700u)]
    [InlineData(4294967290u, 4294967295u)]
    public void The_Command_Is_Found_Again_From_Its_Low_Bits(uint seq, uint newest)
    {
        int sent = ShotTag.For(seq);
        Assert.NotEqual(0, sent);
        Assert.Equal(seq, ShotTag.Resolve(ShotTag.FromWire(sent & 0xFFFF), newest));
        Assert.Equal(0u, ShotTag.Resolve(ShotTag.For(0), newest));

        int projectile = ShotTag.For(seq, WeaponShot.MaxProjectiles);
        Assert.Equal(seq, ShotTag.Resolve(projectile, newest));
        Assert.Equal((0, WeaponShot.MaxProjectiles), (ShotTag.IndexOf(sent), ShotTag.IndexOf(projectile)));
    }

    [Theory]
    [InlineData(1234u, 0, true)]
    [InlineData(65536u, 0, false)]
    [InlineData(0u, 0, false)]
    [InlineData(1234u, 1, false)]
    [InlineData(65536u, WeaponShot.MaxProjectiles, true)]
    public void An_Effect_Marker_Survives_The_Wire(uint seq, int index, bool ownFlash)
    {
        var w = new BitWriter();
        ShotTag.WriteEffectRecord(w, ShotTag.For(seq, index), ownFlash);
        Assert.Equal(ShotTag.EffectRecordSize, w.WrittenSpan.Length);

        var r = new BitReader(w.WrittenSpan);
        Assert.Equal(ShotTag.EffectRecordId, r.ReadUShort());
        int length = r.ReadUShort();
        var (tag, flash) = ShotTag.ReadEffectRecord(w.WrittenSpan.Slice(4, length));
        Assert.Equal(ShotTag.For(seq, index), tag);
        Assert.Equal(ownFlash, flash);
        Assert.Equal((0, false), ShotTag.ReadEffectRecord(w.WrittenSpan.Slice(4, 1)));
    }

    [Theory]
    [InlineData(0u, 0, 1f)]
    [InlineData(777u, 0, 1f)]
    [InlineData(777u, 0, 1.2f)]
    [InlineData(777u, 9, 1.2f)]
    public void A_Sound_Carries_Its_Command(uint seq, int index, float pitch)
    {
        var w = new BitWriter();
        new SoundWire { Sample = "weapons/uzi_fire.wav", Volume = 1f, Pitch = pitch, Shot = ShotTag.For(seq, index) }.Write(w);
        w.WriteByte(99);
        var r = new BitReader(w.WrittenSpan);
        SoundWire got = SoundWire.Read(ref r);
        Assert.Equal(ShotTag.For(seq, index), got.Shot);
        Assert.Equal(pitch, got.Pitch, 2);
        Assert.Equal(99, r.ReadByte());
    }

    [Fact]
    public void A_Projectile_Carries_Its_Shot_Once()
    {
        NetEntityState empty = NetEntityState.Empty(300);
        NetEntityState rocket = empty;
        rocket.Shot = new ProjectileShot(7, 40000, 3, 12.5f);

        var w = new BitWriter();
        Assert.Equal(EntityField.ProjectileShot, EntityStateCodec.WriteDelta(w, empty, rocket));
        var r = new BitReader(w.WrittenSpan);
        NetEntityState got = EntityStateCodec.ReadDelta(ref r, empty);
        Assert.False(r.BadRead);
        Assert.Equal(rocket.Shot, got.Shot);
        Assert.Equal(ShotTag.For(40000, 3), got.Shot.Tag);

        Assert.Equal(EntityField.None, EntityStateCodec.WriteDelta(new BitWriter(), rocket, rocket));
        Assert.Equal(0, empty.Shot.Tag);
    }

    [Theory]
    [InlineData(InputButtons.Attack, 12.5f)]
    [InlineData(InputButtons.Attack2 | InputButtons.Jump, 12.5f)]
    [InlineData(InputButtons.Jump, 0f)]
    public void The_View_Time_Travels_Only_While_Firing(InputButtons buttons, float expected)
    {
        var w = new BitWriter();
        new InputCommand { Seq = 9, Buttons = (int)buttons, DeltaTime = 0.01f, ViewTime = 12.5f }.Serialize(w);
        w.WriteByte(99);
        var r = new BitReader(w.WrittenSpan);
        Assert.Equal(expected, InputCommand.Deserialize(ref r).ViewTime);
        Assert.Equal(99, r.ReadByte());
    }

    // --- how far back the server looks ---

    private const float Now = 100f, RoundTrip = 0.08f, Interval = 1f / 64f, Automatic = -1f;

    /// <summary>What the server would use without the player's report.</summary>
    private const float Own = Now - RoundTrip;

    [Fact]
    public void An_Honest_Report_Is_Used()
    {
        var times = new ShotViewTimes();
        times.Record(1, received: Now, age: 0f, viewTime: Own - 0.01f);
        Assert.Equal(Own - 0.01f, Look(times, 1), 4);
        Assert.Equal(Own - 0.01f + Interval, Look(times, 1, recordShift: Interval), 4);
    }

    [Theory]
    [InlineData(-0.05f)]
    [InlineData(0.05f)]
    [InlineData(-5f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void A_Report_Too_Far_From_The_Servers_Measurement_Is_Refused(float off)
    {
        var times = new ShotViewTimes();
        times.Record(1, Now, 0f, Own + off);
        Assert.Equal(Own, Look(times, 1), 4);
    }

    [Fact]
    public void Zero_Ignores_The_Report_And_A_Number_Is_The_Limit()
    {
        var times = new ShotViewTimes();
        times.Record(1, Now, 0f, Own - 0.01f);
        Assert.Equal(Own, Look(times, 1, limit: 0f), 4);
        times.Record(2, Now, 0f, Own - 0.09f);
        Assert.Equal(Own - 0.09f, Look(times, 2, limit: 0.1f), 4);
        times.Record(3, Now, 0f, Own - 0.12f);
        Assert.Equal(Own, Look(times, 3, limit: 0.1f), 4);
    }

    [Fact]
    public void Jitter_Widens_The_Automatic_Limit_Only_So_Far()
    {
        var times = new ShotViewTimes();
        times.Record(1, Now, 0f, Own - 0.03f);
        Assert.Equal(Own, Look(times, 1), 4);
        Assert.Equal(Own - 0.03f, Look(times, 1, jitter: 0.02f), 4);
        times.Record(2, Now, 0f, Own - 0.1f);
        Assert.Equal(Own, Look(times, 2, jitter: 10f), 4);
    }

    [Fact]
    public void Nobody_Is_Rewound_Further_Than_The_Stock_Cap()
    {
        var times = new ShotViewTimes();
        times.Record(1, Now, 0f, Now - 0.6f);
        Assert.Equal(Now - LagCompensation.MaxDelay, Look(times, 1, roundTrip: 0.6f), 4);
        times.Record(2, Now, 0f, Now + 0.05f);
        Assert.Equal(Now, Look(times, 2, roundTrip: 0f, limit: 0.1f), 4);
    }

    [Fact]
    public void A_Shot_After_The_Button_Was_Let_Go_Uses_The_Last_Report()
    {
        var times = new ShotViewTimes();
        times.Record(1, Now, 0f, Own - 0.01f);
        Look(times, 1);
        times.Record(2, Now + 0.1f, 0f, 0f);
        Assert.Equal(Own + 0.1f - 0.01f, Look(times, 2, now: Now + 0.1f), 4);
        times.Record(3, Now + 5f, 0f, 0f);
        Assert.Equal(Own + 5f, Look(times, 3, now: Now + 5f), 4);
    }

    [Fact]
    public void A_Command_That_Waited_For_Its_Datagram_Is_Judged_From_When_It_Was_Made()
    {
        var times = new ShotViewTimes();
        times.Record(1, Now, age: 0.03f, viewTime: Own - 0.03f);
        Assert.Equal(Own - 0.03f, Look(times, 1), 4);
    }

    /// <summary>A Devastator rocket flies for up to 9 seconds.</summary>
    [Fact]
    public void An_Explosion_Long_After_The_Shot_Is_Still_The_Same_At_A_Thousand_Frames_Per_Second()
    {
        const long Fired = 1, Exploded = 2;
        var ledger = new PredictedShotLedger();
        uint seq = 1;
        for (; seq <= 9000; seq++)
        {
            ledger.CommandRan(seq, seq * 0.001);
            if (seq == 1 || seq % 100 == 0)
                ledger.Showed(seq, Fired); // the rocket, and then the Machinegun
        }
        ledger.Showed(1, Exploded);
        Assert.True(ledger.Covers(1, Exploded));
    }

    [Fact]
    public void The_Newest_Command_Is_As_Old_As_Its_Datagram_And_The_Rest_Older()
    {
        var times = new ShotViewTimes();
        times.Record([Made(1, 0.004f, Own - 0.01f), Made(2, 0.005f, Own - 0.005f), Made(3, 0.005f, Own)], Now, Interval);
        // With so small a limit the report must be what the server works out for the command.
        Assert.Equal(Own - 0.01f, Look(times, 1, limit: 0.0001f), 4);
        Assert.Equal(Own - 0.005f, Look(times, 2, limit: 0.0001f), 4);
        Assert.Equal(Own, Look(times, 3, limit: 0.0001f), 4);
    }

    /// <summary>A client may say what it likes about how much time its commands cover.</summary>
    [Fact]
    public void Claiming_More_Time_Than_Passed_Does_Not_Buy_A_Look_Into_The_Past()
    {
        var times = new ShotViewTimes();
        uint seq = 0;
        for (int i = 0; i < 20; i++)
        {
            float now = Now + i * Interval;
            var fresh = new List<InputCommand>();
            uint shot = seq + 1;
            for (int n = 0; n < 7; n++)
                fresh.Add(Made(++seq, 0.05f, now - RoundTrip - 0.3f + n * 0.05f));
            times.Record(fresh, now, Interval);
            if (i > 0)
                Assert.Equal(now - RoundTrip, Look(times, shot, now: now), 4);
        }
        // Holding back a datagram does not either.
        float late = Now + 5f;
        times.Record([Made(++seq, 0.05f, late - RoundTrip - 0.35f), .. Enumerable.Range(0, 7).Select(_ => Made(++seq, 0.05f, 0f))],
            late, Interval);
        Assert.Equal(late - RoundTrip, Look(times, seq - 7, now: late), 4);
    }

    private static InputCommand Made(uint seq, float dt, float viewTime)
        => new() { Seq = seq, DeltaTime = dt, ViewTime = viewTime };

    private static float Look(ShotViewTimes times, uint seq, float now = Now, float roundTrip = RoundTrip,
        float jitter = 0f, float recordShift = 0f, float limit = Automatic)
        => times.Resolve(seq, now, roundTrip, jitter, Interval, recordShift, limit);
}

/// <summary>The solid stand-ins for the other players in the client's own shooting world.</summary>
[Collection("GlobalState")]
public class RemotePlayerStandInTests
{
    private readonly RemotePlayerStandIns _others = new PredictedWeaponsRig().Others;

    [Fact]
    public void Everyone_Drawn_Is_There_And_Nobody_Else()
    {
        var player = new NetEntityState { Kind = NetEntityKind.Player, Colormap = 5 };
        _others.Begin();
        _others.Place(2, player, new Vector3(100f, 0f, 24f));
        _others.Place(3, player with { Flags = NetEntityFlags.Crouched }, new Vector3(200f, 0f, 24f));
        _others.Place(4, new NetEntityState { Kind = NetEntityKind.Body, Flags = NetEntityFlags.Dead }, new Vector3(300f, 0f, 24f));
        _others.Place(5, new NetEntityState { Kind = NetEntityKind.Body, Flags = NetEntityFlags.Dead, Alpha = NetEntityState.HiddenAlpha }, default);
        _others.Place(6, new NetEntityState { Kind = NetEntityKind.Nameplate }, default);
        _others.End();

        Entity standing = _others.Of(2)!, crouched = _others.Of(3)!, body = _others.Of(4)!;
        Assert.Equal((Solid.SlideBox, 45f, 5f), (standing.Solid, standing.Maxs.Z, standing.Team));
        Assert.Equal((Solid.SlideBox, 25f), (crouched.Solid, crouched.Maxs.Z));
        Assert.Equal((Solid.Corpse, 5f, true), (body.Solid, body.Maxs.Z, body.IsCorpse));
        Assert.Null(_others.Of(5));
        Assert.Null(_others.Of(6));
        Assert.Equal(3, _others.IdOf(crouched));
        Assert.Equal(0, _others.IdOf(null));

        _others.Begin();
        _others.Place(2, player, new Vector3(150f, 0f, 24f));
        _others.End();
        Assert.Same(standing, _others.Of(2));
        Assert.Equal(150f, standing.Origin.X);
        Assert.Null(_others.Of(3));
        Assert.True(crouched.IsFreed);
    }
}
