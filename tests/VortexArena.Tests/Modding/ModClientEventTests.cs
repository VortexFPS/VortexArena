using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using VortexArena.Modding;
using Wasmtime;
using Xunit;

namespace VortexArena.Tests.Modding;

/// <summary>
/// Keys and typed text (<c>mod_event</c> ids -1 and -2). A mod that could read the keyboard whenever it liked
/// would be a key logger, so most of this is about what must NOT arrive: anything without the capture, any
/// reserved key, anything over a frame's share, and anything a server made up.
/// </summary>
public class ModClientEventTests
{
    private const int A = 'a';
    private const int Down = (int)ModKeyFlags.Pressed, Repeat = (int)(ModKeyFlags.Pressed | ModKeyFlags.Repeat), Up = 0;

    private static byte[] Key(int code, int flags) => BitConverter.GetBytes(code).Concat(BitConverter.GetBytes(flags)).ToArray();

    // ---- the sandbox -------------------------------------------------------------------------------

    /// <summary>Records what mod_event was given, as (id, payload).</summary>
    private sealed class Host : IModHost
    {
        public readonly List<(int Id, byte[] Payload)> Events = new();
        public readonly List<int> Captures = new();

        public void Log(ModLogLevel level, string message) { }
        public int EntityCount => 0;
        public double Time => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency; // a real clock, for the slow guest
        public int ReadState(ModStateKind kind, int index, Span<byte> destination) => -1;
        public bool TryGetCvar(string name, out string value) { value = ""; return false; }
        public int ResolveAsset(ModAssetKind kind, string path) => 0;
        public float MeasureText(int fontId, float size, string text) => 0;
        public bool SendToServer(ReadOnlySpan<byte> payload) { Events.Add((BitConverter.ToInt32(payload), payload[4..].ToArray())); return true; }
        public void SetInputCapture(int flags) => Captures.Add(flags);
        public void DrawRect(float x, float y, float w, float h, uint rgba) { }
        public void DrawPic(int id, float x, float y, float w, float h, uint rgba) { }
        public void DrawText(int font, float x, float y, float size, uint rgba, ReadOnlySpan<byte> utf8) { }
        public void SetClip(float x, float y, float w, float h) { }
        public void ResetClip() { }
        public void PlaySound(int id, int channel, float volume, float pitch) { }
    }

    private const string Alloc = """(func (export "mod_alloc") (param i32) (result i32) (i32.const 2052))""";
    private const string Report = """
        (i32.store (i32.const 2048) (local.get $id))
        (drop (call $send (i32.const 2048) (i32.add (local.get $len) (i32.const 4))))
        """;

    private static string OnEvent(string body) => $"""(func (export "mod_event") (param $id i32) (param $ptr i32) (param $len i32) (local $until f64) {body})""";

    /// <summary>A guest that captures <paramref name="capture"/> when it starts and reports every event it is given.</summary>
    private static WasmModSandbox Start(Host host, int capture, string? handlers = null, int budgetMs = 100, string frame = "")
    {
        WasmModSandbox sandbox = WasmModSandbox.Load("test", Module.ConvertText($"""
            (module
            (import "vortex_1" "send_to_server" (func $send (param i32 i32) (result i32)))
            (import "vortex_1" "input_capture" (func $capture (param i32)))
            (import "vortex_1" "time_now" (func $now (result f64)))
            (memory (export "memory") 1)
            (func (export "mod_init") (call $capture (i32.const {capture})))
            (func (export "mod_frame") (param f32) {frame})
            {handlers ?? Alloc + OnEvent(Report)})
            """), host, ModLimits.Default with { FrameBudgetMs = budgetMs, InitBudgetMs = 500 });
        Assert.True(sandbox.Init(), sandbox.DisabledReason);
        return sandbox;
    }

    [Theory]
    [InlineData((int)ModInputCapture.GameplayKeys)]
    [InlineData((int)ModInputCapture.TextInput)]
    [InlineData((int)ModInputCapture.All)]
    public void KeysAndText_ReachAModThatHoldsTheKeyboard(int capture)
    {
        if (!WasmModSandbox.IsAvailable) return;
        Host host = new();
        using WasmModSandbox sandbox = Start(host, capture);

        Assert.True(sandbox.DeliverClientEvent(ModAbi.ClientEventKey, Key(A, Down)));
        Assert.True(sandbox.DeliverClientEvent(ModAbi.ClientEventText, "aé€😀"u8));
        Assert.True(sandbox.DeliverClientEvent(ModAbi.ClientEventKey, Key(A, Repeat)));
        Assert.True(sandbox.DeliverClientEvent(ModAbi.ClientEventKey, Key((int)ModKeyCode.Up, Up)));

        // Byte for byte as ABI.md documents it.
        Assert.Equal(new[] { -1, -2, -1, -1 }, host.Events.Select(e => e.Id));
        Assert.Equal(new byte[] { 0x61, 0, 0, 0, 1, 0, 0, 0 }, host.Events[0].Payload);
        Assert.Equal("aé€😀", Encoding.UTF8.GetString(host.Events[1].Payload));
        Assert.Equal(new byte[] { 0x61, 0, 0, 0, 3, 0, 0, 0 }, host.Events[2].Payload);
        Assert.Equal(new byte[] { 0x52, 0, 0, 0x40, 0, 0, 0, 0 }, host.Events[3].Payload);
    }

    [Theory]
    [InlineData(0)]
    [InlineData((int)ModInputCapture.MouseCursor)]
    public void WithoutTheKeyboard_NothingArrives(int capture)
    {
        if (!WasmModSandbox.IsAvailable) return;
        Host host = new();
        using WasmModSandbox sandbox = Start(host, capture);
        Assert.False(sandbox.DeliverClientEvent(ModAbi.ClientEventKey, Key(A, Down)));
        Assert.False(sandbox.DeliverClientEvent(ModAbi.ClientEventText, "a"u8));
        Assert.Empty(host.Events);
        Assert.Equal(ModSandboxState.Running, sandbox.State);
    }

    [Fact]
    public void GivingTheKeyboardUp_StopsTheEventsAtOnce()
    {
        if (!WasmModSandbox.IsAvailable) return;
        Host host = new();
        using WasmModSandbox sandbox = Start(host, 1, Alloc + OnEvent(Report + "(call $capture (i32.const 0))"));
        Assert.True(sandbox.DeliverClientEvent(ModAbi.ClientEventKey, Key(A, Down)));
        Assert.False(sandbox.DeliverClientEvent(ModAbi.ClientEventKey, Key('b', Down)));
        Assert.Single(host.Events);
        Assert.Equal(new[] { 1, 0 }, host.Captures);
    }

    [Fact]
    public void DroppingAndReclaimingTheKeyboardInsideAlloc_DoesNotRevealText()
    {
        if (!WasmModSandbox.IsAvailable) return;
        Host host = new();
        using WasmModSandbox sandbox = Start(host, 1, """
            (func (export "mod_alloc") (param i32) (result i32)
              (call $capture (i32.const 0))
              (call $capture (i32.const 1))
              (i32.const 2052))
            """ + OnEvent(Report));
        Assert.False(sandbox.DeliverClientEvent(ModAbi.ClientEventText, "a"u8));
        Assert.Empty(host.Events);
        Assert.True(sandbox.Event(1, "a"u8));
    }

    [Fact]
    public void TheServersPath_CannotCarryAClientEvent_AndTheClientsPathNothingElse()
    {
        if (!WasmModSandbox.IsAvailable) return;
        Host host = new();
        using WasmModSandbox sandbox = Start(host, (int)ModInputCapture.All);
        foreach (int id in new[] { -1, -2, -3, -4, int.MinValue }) Assert.False(sandbox.Event(id, Key(A, Down)));
        foreach (int id in new[] { 0, 1, 7, -4, int.MinValue }) Assert.False(sandbox.DeliverClientEvent(id, Key(A, Down)));
        // -3 (ClientEventReplayTrigger) requires a 16-byte ModReplayTriggerEvent payload, rejecting 8-byte key payloads.
        Assert.False(sandbox.DeliverClientEvent(ModAbi.ClientEventReplayTrigger, Key(A, Down)));
        Assert.Empty(host.Events);
        Assert.True(sandbox.DeliverClientEvent(ModAbi.ClientEventReplayTrigger, new byte[16]));
        Assert.Single(host.Events);
        Assert.Equal(ModAbi.ClientEventReplayTrigger, host.Events[0].Id);
        Assert.True(sandbox.Event(0, "x"u8));
    }

    [Fact]
    public void ReservedKeysAndMalformedPayloads_AreRefusedEvenWhenTheHostSendsThem()
    {
        if (!WasmModSandbox.IsAvailable) return;
        Host host = new();
        using WasmModSandbox sandbox = Start(host, (int)ModInputCapture.All);

        // Escape, console key, upper case, F1, F12, Print Screen, Alt, Meta (left and right), nothing, junk.
        int[] codes = { 27, '`', '~', 'A', 0x4000003A, 0x40000045, 0x40000046, 0x400000E2, 0x400000E3, 0x400000E6, 0x400000E7, 0, 1, 128, 233, -1, int.MaxValue };
        foreach (int code in codes) Assert.False(sandbox.DeliverClientEvent(ModAbi.ClientEventKey, Key(code, Down)), $"key {code:X}");
        foreach (int flags in new[] { 2, 4, 5, -1 }) Assert.False(sandbox.DeliverClientEvent(ModAbi.ClientEventKey, Key(A, flags)), $"flags {flags}");
        foreach (int length in new[] { 0, 4, 7, 9, 16 }) Assert.False(sandbox.DeliverClientEvent(ModAbi.ClientEventKey, new byte[length]));

        string[] texts = { "", "\0", "\n", "\t", "\b", "\u001b", "\u007f", "a\u0085", "\u200b", "\u202e", "\ue000", "\u2028", new('x', ModAbi.MaxClientTextBytes + 1) };
        foreach (string text in texts) Assert.False(sandbox.DeliverClientEvent(ModAbi.ClientEventText, Encoding.UTF8.GetBytes(text)), Regex.Escape(text));
        Assert.False(sandbox.DeliverClientEvent(ModAbi.ClientEventText, new byte[] { (byte)'a', 0xC3 })); // cut in the middle of a character
        Assert.Empty(host.Events);

        Assert.True(sandbox.DeliverClientEvent(ModAbi.ClientEventText, Encoding.UTF8.GetBytes(new string('x', ModAbi.MaxClientTextBytes))));
        Assert.Equal(ModSandboxState.Running, sandbox.State);
    }

    [Fact]
    public void ABurst_IsCutToAFramesShare_AndTheNextFrameStartsAfresh()
    {
        if (!WasmModSandbox.IsAvailable) return;
        Host host = new();
        using WasmModSandbox sandbox = Start(host, 1, budgetMs: 2000); // so that only the count can be what stops it
        for (int frame = 1; frame <= 2; frame++)
        {
            int delivered = 0;
            for (int i = 0; i < 100; i++)
                if (i % 2 == 0 ? sandbox.DeliverClientEvent(ModAbi.ClientEventKey, Key(A, Down)) : sandbox.DeliverClientEvent(ModAbi.ClientEventText, "a"u8)) delivered++;
            Assert.Equal(ModAbi.MaxClientEventsPerFrame, delivered);
            Assert.Equal(frame * ModAbi.MaxClientEventsPerFrame, host.Events.Count);
            Assert.True(sandbox.Frame(0f), sandbox.DisabledReason);
        }
    }

    [Fact]
    public void KeyboardDelivery_AllocatesNothingInSteadyState()
    {
        if (!WasmModSandbox.IsAvailable) return;
        using WasmModSandbox sandbox = Start(new Host(), 1, Alloc + OnEvent(""), budgetMs: 2000);
        ModKeyboardFeed feed = new();
        ModKeyboardFeed.Sink sink = sandbox.DeliverClientEvent;
        void Type()
        {
            feed.KeyDown(KeyA, 'é', false);
            feed.KeyUp(KeyA);
            feed.Deliver(sink);
        }
        Type();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 8; i++) Type();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        Assert.Equal(ModSandboxState.Running, sandbox.State);
    }

    [Fact]
    public void ASlowHandler_CostsAFrameOneBudgetInAll_NotOnePerEvent()
    {
        if (!WasmModSandbox.IsAvailable) return;
        Host host = new();
        // Each event takes 80 ms of a 200 ms budget: there is no room for another after two.
        using WasmModSandbox sandbox = Start(host, 1, Alloc + OnEvent("""
            (local.set $until (f64.add (call $now) (f64.const 0.08)))
            (loop $wait (br_if $wait (f64.lt (call $now) (local.get $until))))
            """), budgetMs: 200);
        int delivered = Enumerable.Range(0, 32).Count(_ => sandbox.DeliverClientEvent(ModAbi.ClientEventKey, Key(A, Down)));
        Assert.InRange(delivered, 1, 2);
        Assert.Equal(ModSandboxState.Running, sandbox.State);
        Assert.True(sandbox.Frame(0f), sandbox.DisabledReason);
        Assert.True(sandbox.DeliverClientEvent(ModAbi.ClientEventKey, Key(A, Up)));
    }

    [Fact]
    public void AModWithoutTheExports_IsNotTold_AndRunsOn()
    {
        if (!WasmModSandbox.IsAvailable) return;
        foreach (string handlers in new[] { "", Alloc, OnEvent(Report) })
        {
            Host host = new();
            using WasmModSandbox sandbox = Start(host, 1, handlers);
            Assert.False(sandbox.DeliverClientEvent(ModAbi.ClientEventKey, Key(A, Down)));
            Assert.Empty(host.Events);
            Assert.True(sandbox.Frame(0f), sandbox.DisabledReason);
        }
    }

    [Fact]
    public void FrameTimeout_ReleasesInputEvenBeforeTheSandboxIsDisposed()
    {
        if (!WasmModSandbox.IsAvailable) return;
        Host host = new();
        const int capture = (int)ModInputCapture.All;
        using WasmModSandbox sandbox = Start(host, capture, budgetMs: ModLimits.Default.FrameBudgetMs,
            frame: "(loop $busy (br $busy))");

        Assert.False(sandbox.Frame(1f / 60f));
        Assert.Contains("mod_frame: exceeded its time budget", sandbox.DisabledReason);
        Assert.Equal(ModSandboxState.Disabled, sandbox.State);
        Assert.Equal(new[] { capture, 0 }, host.Captures);
        Assert.False(sandbox.DeliverClientEvent(ModAbi.ClientEventKey, Key(A, Down)));
        Assert.False(sandbox.Frame(1f / 60f));
        Assert.Empty(host.Events);
    }

    [Fact]
    public void AModThatFaultsOnAKey_IsDisabledAndLosesTheKeyboard()
    {
        if (!WasmModSandbox.IsAvailable) return;
        Host host = new();
        using WasmModSandbox sandbox = Start(host, 1, Alloc + OnEvent("(unreachable)"));
        Assert.False(sandbox.DeliverClientEvent(ModAbi.ClientEventKey, Key(A, Down)));
        Assert.Equal(ModSandboxState.Disabled, sandbox.State);
        Assert.Equal(new[] { 1, 0 }, host.Captures);
        Assert.False(sandbox.DeliverClientEvent(ModAbi.ClientEventKey, Key(A, Up)));
    }

    // ---- through a session with a server on the other end ------------------------------------------

    /// <summary>Logs the payload of every event; captures the keyboard in its first frame when told to.</summary>
    private static byte[] SessionMod(int capture) => Module.ConvertText($"""
        (module
        (import "vortex_1" "log" (func $log (param i32 i32 i32)))
        (import "vortex_1" "input_capture" (func $capture (param i32)))
        (memory (export "memory") 1)
        (func (export "mod_init") (call $capture (i32.const {capture})))
        (func (export "mod_frame") (param f32))
        (func (export "mod_alloc") (param i32) (result i32) (i32.const 2048))
        (func (export "mod_event") (param i32 i32 i32) (call $log (i32.const 0) (local.get 1) (local.get 2))))
        """);

    private sealed class Rig : IDisposable
    {
        private readonly ModTempDir _dir = new();
        public readonly ModClientSessionTests.RecordingHost Host = new();
        public readonly ModClientSession Session;
        public readonly ModOfferPeer Peer;
        private double _now;

        public Rig(byte[] module)
        {
            Peer = new ModOfferPeer(ModOffer.FromMemory(ModOfferFixture.Description(false, new[] { ModCapabilities.Net }), ("client.wasm", module)), 0);
            Session = new ModClientSession(ModOfferFixture.Options() with { LimitCeiling = ModLimits.Default with { FrameBudgetMs = 100 } },
                new ModCache(_dir.Sub("cache")), new ModConsentStore(), Host);
        }

        public void Join()
        {
            Pump();
            Assert.False(Session.DeliverClientEvent(ModAbi.ClientEventKey, Key(A, Down))); // not while the player is being asked
            Session.ResolveConsent(ModConsentDecision.AllowOnce);
            Pump();
            Assert.Equal(ModClientState.Active, Session.Offer.State);
        }

        public void Pump()
        {
            for (int round = 0; round < 10_000; round++)
            {
                bool moved = false;
                while (Peer.TryDequeueOutbound(_now, out byte[] frame)) { Session.HandleFrame(frame, _now); moved = true; }
                Session.Update(_now);
                while (Session.TryDequeueOutbound(out byte[] frame)) { Peer.HandleFrame(frame, _now); moved = true; }
                Peer.Update(_now);
                if (moved) continue;
                if (Peer.State != ModPeerState.Sending) return;
                _now += 0.05;
            }
            throw new InvalidOperationException("the exchange did not settle");
        }

        public bool Frame() => Session.Frame(0.016f, _now += 0.016);
        public void FromServer(byte[] frame) => Session.HandleFrame(frame, _now);
        public void Dispose() { Session.Dispose(); Peer.Dispose(); _dir.Dispose(); }
    }

    [Fact]
    public void ASession_PassesOnTheClientsEvents_AndStillRefusesTheServersForgeries()
    {
        if (!WasmModSandbox.IsAvailable) return;
        using Rig rig = new(SessionMod((int)ModInputCapture.GameplayKeys));
        rig.Join();

        Assert.True(rig.Session.DeliverClientEvent(ModAbi.ClientEventKey, Key(A, Down)));
        Assert.True(rig.Session.DeliverClientEvent(ModAbi.ClientEventText, "typed"u8));
        Assert.Equal(new[] { "a\0\0\0\u0001\0\0\0", "typed" }, rig.Host.Logs);

        // An honest server half cannot send one, and a forged frame is dropped although the mod has the keyboard.
        Assert.False(rig.Peer.TrySendToClient(ModAbi.ClientEventKey, Key(A, Down)));
        Assert.False(rig.Peer.TrySendToClient(ModAbi.ClientEventText, "forged"u8));
        int ignored = rig.Session.Offer.IgnoredFrames;
        rig.FromServer(ModWire.ToClient(1, ModAbi.ClientEventText, "forged"u8));
        rig.FromServer(ModWire.ToClient(1, ModAbi.ClientEventKey, Key(A, Down)));
        rig.FromServer(ModWire.ToClient(1, 5, "honest"u8));   // the same frame with an ordinary id does arrive
        Assert.Equal(ignored + 2, rig.Session.Offer.IgnoredFrames);
        Assert.True(rig.Frame());
        Assert.Equal(new[] { "a\0\0\0\u0001\0\0\0", "typed", "honest" }, rig.Host.Logs);
    }

    [Fact]
    public void ASession_DropsTheEventsOfAModThatCapturedNothing_AndThoseOverTheLimit()
    {
        if (!WasmModSandbox.IsAvailable) return;
        using (Rig rig = new(SessionMod(0)))
        {
            rig.Join();
            Assert.False(rig.Session.DeliverClientEvent(ModAbi.ClientEventKey, Key(A, Down)));
            Assert.False(rig.Session.DeliverClientEvent(ModAbi.ClientEventText, "a"u8));
            Assert.Empty(rig.Host.Logs);
        }
        using (Rig rig = new(SessionMod((int)ModInputCapture.TextInput)))
        {
            rig.Join();
            Assert.Equal(ModAbi.MaxClientEventsPerFrame, Enumerable.Range(0, 100).Count(_ => rig.Session.DeliverClientEvent(ModAbi.ClientEventText, "a"u8)));
            Assert.True(rig.Frame());
            Assert.True(rig.Session.DeliverClientEvent(ModAbi.ClientEventText, "b"u8));
            rig.Session.LevelChanged();
            Assert.False(rig.Session.DeliverClientEvent(ModAbi.ClientEventText, "c"u8));
        }
    }

    // ---- the feed: from key presses to events ------------------------------------------------------

    private sealed class FeedRig
    {
        public readonly ModKeyboardFeed Feed = new();
        public readonly List<string> Got = new();
        public bool Accept = true;
        public Action? During;

        public string[] Deliver(params ModKeyCode[] physicallyDown)
        {
            Got.Clear();
            Feed.Reconcile(physicallyDown.Contains);
            Feed.Deliver((id, payload) =>
            {
                if (!Accept) return false;
                Got.Add(id == ModAbi.ClientEventText ? $"'{Encoding.UTF8.GetString(payload)}'"
                    : (ModKeyCode)BitConverter.ToInt32(payload) + ((ModKeyFlags)BitConverter.ToInt32(payload[4..]) switch
                    {
                        ModKeyFlags.Pressed => " down", ModKeyFlags.None => " up", _ => " repeat",
                    }));
                During?.Invoke();
                return true;
            });
            return Got.ToArray();
        }
    }

    private static readonly ModKeyCode KeyA = (ModKeyCode)'a';
    private static readonly string AName = KeyA.ToString();

    [Fact]
    public void Feed_KeepsTheOrder_AndPutsTextAfterItsKey()
    {
        FeedRig rig = new();
        rig.Feed.KeyDown(ModKeyCode.Shift, 0, false);
        rig.Feed.KeyDown(KeyA, 'A', false);
        rig.Feed.KeyDown(KeyA, 'A', true);
        rig.Feed.KeyUp(KeyA);
        rig.Feed.KeyDown(ModKeyCode.Enter, '\r', false);
        rig.Feed.KeyDown(ModKeyCode.None, 'é', false);         // a key without a code still types
        Assert.True(rig.Feed.HasPending);
        Assert.Equal(new[] { "Shift down", $"{AName} down", "'A'", $"{AName} repeat", "'A'", $"{AName} up", "Enter down", "'é'" },
            rig.Deliver(ModKeyCode.Shift, ModKeyCode.Enter));
        Assert.False(rig.Feed.HasPending);
    }

    [Fact]
    public void Feed_SaysNothingAboutKeysPressedBeforeTheModHadTheKeyboard()
    {
        FeedRig rig = new();
        rig.Feed.KeyDown(KeyA, 'a', true);                     // still held from before
        rig.Feed.KeyDown(ModKeyCode.None, 'é', true);
        rig.Feed.KeyUp(KeyA);
        Assert.Empty(rig.Deliver());
    }

    [Fact]
    public void Feed_HasNoWayToReportAReservedKey()
    {
        FeedRig rig = new();
        foreach (int code in new[] { 27, '`', '~', 0x4000003A, 0x400000E2, 0x400000E3 })
        {
            rig.Feed.KeyDown((ModKeyCode)code, 'x', false);
            rig.Feed.KeyUp((ModKeyCode)code);
        }
        Assert.False(rig.Feed.HasPending);
    }

    [Fact]
    public void Feed_ReleasesAKeyWhoseReleaseWasLostBehindTheConsole()
    {
        FeedRig rig = new();
        rig.Feed.KeyDown(KeyA, 'a', false);
        Assert.Equal(new[] { $"{AName} down", "'a'" }, rig.Deliver(KeyA));
        rig.Feed.KeyDown((ModKeyCode)'b', 'b', false);         // pressed, and then the console opens before the frame
        rig.Feed.Suspend();
        Assert.Equal(new[] { $"{AName} up" }, rig.Deliver());  // back: 'a' was let go meanwhile, and 'b' is never told
        Assert.Empty(rig.Deliver());
    }

    [Fact]
    public void Feed_DiscardsRepeatsAcrossFocusLossEvenWhenTheKeyIsStillDown()
    {
        FeedRig rig = new();
        rig.Feed.KeyDown(KeyA, 'a', false);
        rig.Deliver(KeyA);
        rig.Feed.Suspend();
        rig.Feed.KeyDown(KeyA, 'a', true);
        Assert.Equal(new[] { $"{AName} up" }, rig.Deliver(KeyA));
        rig.Feed.KeyDown(KeyA, 'a', false);
        Assert.Equal(new[] { $"{AName} down", "'a'" }, rig.Deliver(KeyA));
    }

    [Fact]
    public void Feed_RetriesADroppedRelease_ButNotADroppedPress()
    {
        FeedRig rig = new() { Accept = false };
        rig.Feed.KeyDown(KeyA, 'a', false);
        rig.Deliver(KeyA);
        rig.Accept = true;
        rig.Feed.KeyDown(KeyA, 'a', true);
        Assert.Empty(rig.Deliver(KeyA));                       // the press was dropped, so its repeats and text are too

        rig.Feed.KeyUp(KeyA);
        rig.Feed.KeyDown(KeyA, 'a', false);
        Assert.Equal(2, rig.Deliver(KeyA).Length);
        rig.Accept = false;
        rig.Feed.KeyUp(KeyA);
        rig.Deliver();
        rig.Accept = true;
        Assert.Equal(new[] { $"{AName} up" }, rig.Deliver());
    }

    [Fact]
    public void Feed_HoldsNoMoreThanAFramesShare_AndStillReleasesEverything()
    {
        FeedRig rig = new();
        for (char c = 'a'; c <= 'z'; c++) rig.Feed.KeyDown((ModKeyCode)c, c, false);
        string[] first = rig.Deliver(Enumerable.Range('a', 26).Select(c => (ModKeyCode)c).ToArray());
        Assert.Equal(ModAbi.MaxClientEventsPerFrame, first.Length);
        int pressed = first.Count(e => e.EndsWith(" down", StringComparison.Ordinal));
        Assert.Equal(pressed, rig.Deliver().Count(e => e.EndsWith(" up", StringComparison.Ordinal)));
        Assert.Empty(rig.Deliver());
    }

    [Fact]
    public void Feed_StopsWhenTheModGivesTheKeyboardUpHalfwayThrough()
    {
        FeedRig rig = new();
        rig.During = rig.Feed.Reset;
        rig.Feed.KeyDown(KeyA, 'a', false);
        rig.Feed.KeyDown((ModKeyCode)'b', 'b', false);
        Assert.Equal(new[] { $"{AName} down" }, rig.Deliver(KeyA));
        rig.During = null;
        Assert.Empty(rig.Deliver());                           // and it does not think that 'a' is still down
    }

    // ---- the three copies of the key table ---------------------------------------------------------

    [Fact]
    public void TheGuestLibrary_HasTheSameNumbers()
    {
        string source = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "modding-sdk", "csharp", "Vortex.Modding", "Devices.cs"));
        Assert.Equal(Enum.GetValues<ModKeyCode>().ToDictionary(v => v.ToString(), v => (int)v), Members("enum ModKeyCode"));
        Assert.Equal(new Dictionary<string, int>
        {
            ["Key"] = ModAbi.ClientEventKey,
            ["Text"] = ModAbi.ClientEventText,
            ["ReplayTrigger"] = ModAbi.ClientEventReplayTrigger,
        }, Members("static class ModClientEvent"));
        Assert.Contains("TextInput = 1 << 2", source);
        Assert.Equal(1 << 2, (int)ModInputCapture.TextInput);
        Assert.Equal((1, 2), ((int)ModKeyFlags.Pressed, (int)ModKeyFlags.Repeat));

        Dictionary<string, int> Members(string declaration)
        {
            int start = source.IndexOf(declaration, StringComparison.Ordinal);
            Assert.True(start >= 0, declaration);
            string body = source[start..source.IndexOf("\n}", start, StringComparison.Ordinal)];
            return Regex.Matches(body, @"(\w+) = (0x[0-9A-Fa-f]+|-?\d+)[,;]").ToDictionary(m => m.Groups[1].Value, m =>
                m.Groups[2].Value.StartsWith("0x", StringComparison.Ordinal) ? int.Parse(m.Groups[2].Value.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                    : int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
        }
    }
}
