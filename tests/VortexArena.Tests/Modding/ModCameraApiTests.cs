using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using VortexArena.Modding;
using Wasmtime;
using Xunit;

namespace VortexArena.Tests.Modding;

/// <summary>
/// [T75] The mod camera and local replay-control API (owner approval 2026-12-17; demo-replay-and-spectator.md §8).
/// These members widen what a stranger's code can reach, so each test is a hostile or careless module: the capability
/// missing, the wrong moment (playing, a relay, a shared replay, a capture), past its rate, NaN and absurd values, a bad
/// pointer, and what it holds when it stops. The policy under test is <see cref="ModPresentationControl"/>, wired
/// exactly as the game's ModLayer wires it: the host's IModHost members call it, a server mod reaches them only through
/// <see cref="ModClientSession"/>'s capability gate, and the session brackets each frame with it.
///
/// Modules are WebAssembly text; every test no-ops where the Wasmtime native library is absent.
/// </summary>
public class ModCameraApiTests
{
    // ---- the fake game ---------------------------------------------------------------------------------------

    private sealed class FakeBackend : IModPresentationBackend
    {
        public ModViewContext Context { get; set; } = ModViewContext.LocalReplay;
        public readonly List<string> Calls = new();
        public readonly HashSet<string> Directors = new() { "freefly", "follow", "campath", "mod" };
        public string? Director;
        public ModCameraPose? Pose;
        public float Blend;
        public bool Released;
        public double Time = 10, Duration = 120;
        public float Speed = 1;
        public bool Paused;
        public readonly List<(double Seconds, int Tag)> Triggers = new();
        public readonly List<(int Tag, double Seconds)> ToFire = new();
        public Vector3? BoundsMin = new(-1000, -2000, -500), BoundsMax = new(1000, 2000, 500);

        public bool HasDirector(string name) => Directors.Contains(name);
        public void RequestDirector(string name) { Calls.Add("director " + name); Director = name; Released = false; }
        public void SetPose(in ModCameraPose pose, float blendSeconds) { Calls.Add("pose"); Pose = pose; Blend = blendSeconds; Director = "mod"; Released = false; }
        public void ReleaseCamera() { Calls.Add("release"); Director = null; Released = true; }

        public bool TryReadCamera(out ModCameraState state)
        {
            state = new ModCameraState { OriginX = 1, OriginY = 2, OriginZ = 3, Yaw = 90, Fov = 100, FollowedId = 7, Director = 1, Flags = (int)ModCameraFlags.DirectorDriving };
            return true;
        }

        public bool TryGetWorldBounds(out Vector3 mins, out Vector3 maxs)
        {
            mins = BoundsMin ?? default;
            maxs = BoundsMax ?? default;
            return BoundsMin is not null;
        }

        public bool TryReadReplay(out ModReplayState state)
        {
            state = new ModReplayState { Time = Time, Duration = Duration, Speed = Speed, TickSeconds = 1f / 72, Flags = Paused ? 1 : 0, DiscontinuityGeneration = 3 };
            return true;
        }

        public bool Seek(double seconds) { Calls.Add($"seek {seconds}"); Time = seconds; return true; }
        public void SetSpeed(float speed) { Calls.Add($"speed {speed}"); Speed = speed; }
        public void SetPaused(bool paused) { Calls.Add($"pause {paused}"); Paused = paused; }
        public bool Step(int ticks) { Calls.Add($"step {ticks}"); return true; }
        public void AddTrigger(double seconds, int tag) { Calls.Add($"at {seconds} {tag}"); Triggers.Add((seconds, tag)); }
        public void ClearTriggers() { Calls.Add("at_clear"); Triggers.Clear(); }
        public int TriggerCount => Triggers.Count;
        public void PollTriggers(List<(int Tag, double Seconds)> fired) { fired.AddRange(ToFire); ToFire.Clear(); }
    }

    /// <summary>An <see cref="IModHost"/> that answers camera and replay calls the way ModLayer does: through one control.</summary>
    private sealed class PresentingHost : IModHost
    {
        public readonly List<string> Logs = new();
        public double Now;
        public readonly ModPresentationControl Control;
        public PresentingHost(FakeBackend backend) => Control = new ModPresentationControl(() => Now) { Backend = backend };

        public void Log(ModLogLevel level, string message) => Logs.Add(message);
        public int EntityCount => 0;
        public double Time => 0;
        public int ReadState(ModStateKind kind, int index, Span<byte> destination) => kind switch
        {
            ModStateKind.Camera => Control.ReadCamera(destination),
            ModStateKind.Replay => Control.ReadReplay(destination),
            _ => -1,
        };
        public bool TryGetCvar(string name, out string value) { value = ""; return false; }
        public int ResolveAsset(ModAssetKind kind, string path) => 0;
        public float MeasureText(int fontId, float size, string text) => 0;
        public bool SendToServer(ReadOnlySpan<byte> payload) => false;
        public void DrawRect(float x, float y, float w, float h, uint rgba) { }
        public void DrawPic(int id, float x, float y, float w, float h, uint rgba) { }
        public void DrawText(int font, float x, float y, float size, uint rgba, ReadOnlySpan<byte> utf8) { }
        public void SetClip(float x, float y, float w, float h) { }
        public void ResetClip() { }
        public void PlaySound(int id, int channel, float volume, float pitch) { }

        public int CameraRequestDirector(string name) => Control.RequestDirector(name);
        public int CameraSetPose(in ModCameraPose pose, int blendMs) => Control.SetPose(pose, blendMs);
        public int CameraRelease() => Control.Release();
        public int ReplaySeek(double seconds) => Control.Seek(seconds);
        public int ReplaySetSpeed(float speed) => Control.SetSpeed(speed);
        public int ReplaySetPaused(bool paused) => Control.SetPaused(paused);
        public int ReplayStep(int ticks) => Control.Step(ticks);
        public int ReplayAt(double seconds, int tag) => Control.At(seconds, tag);
        public int ReplayAtClear() => Control.AtClear();
    }

    // ---- the hostile modules ---------------------------------------------------------------------------------

    private static byte[] Wat(string body) => Module.ConvertText($"(module {body})");

    /// <summary>
    /// A probe: every new import, a $report that logs a result as one character ('0' + n), names in memory (0 "follow",
    /// 16 "freefly", 32 "nosuch", 48 "mod", 64 "FOLLOW"), and <paramref name="frame"/> as the body of mod_frame.
    /// </summary>
    private static string Probe(string frame, string extra = "") => $$"""
        (import "vortex_1" "log" (func $log (param i32 i32 i32)))
        (import "vortex_1" "state_read" (func $state (param i32 i32 i32 i32) (result i32)))
        (import "vortex_1" "camera_request_director" (func $req (param i32 i32) (result i32)))
        (import "vortex_1" "camera_set_pose" (func $pose (param i32 i32) (result i32)))
        (import "vortex_1" "camera_release" (func $release (result i32)))
        (import "vortex_1" "demo_seek" (func $seek (param f64) (result i32)))
        (import "vortex_1" "demo_speed" (func $speed (param f32) (result i32)))
        (import "vortex_1" "demo_pause" (func $pause (param i32) (result i32)))
        (import "vortex_1" "demo_step" (func $step (param i32) (result i32)))
        (import "vortex_1" "demo_at" (func $at (param f64 i32) (result i32)))
        (import "vortex_1" "demo_at_clear" (func $atclear (result i32)))
        (memory (export "memory") 1)
        (data (i32.const 0) "follow")
        (data (i32.const 16) "freefly")
        (data (i32.const 32) "nosuch")
        (data (i32.const 48) "mod")
        (data (i32.const 64) "FOLLOW")
        (func $report (param i32)
          (i32.store8 (i32.const 1000) (i32.add (i32.const 48) (local.get 0)))
          (call $log (i32.const 0) (i32.const 1000) (i32.const 1)))
        (func $setpose (param f32 f32 f32 f32 f32 f32 f32)
          (f32.store (i32.const 256) (local.get 0)) (f32.store (i32.const 260) (local.get 1)) (f32.store (i32.const 264) (local.get 2))
          (f32.store (i32.const 268) (local.get 3)) (f32.store (i32.const 272) (local.get 4)) (f32.store (i32.const 276) (local.get 5))
          (f32.store (i32.const 280) (local.get 6)))
        (func (export "mod_frame") (param f32) {{frame}})
        {{extra}}
        """;

    private const string RequestFollow = "(call $report (call $req (i32.const 0) (i32.const 6)))";

    private static WasmModSandbox Run(string module, PresentingHost host)
    {
        WasmModSandbox sandbox = WasmModSandbox.Load("probe", Wat(module), host, FastLimits);
        Assert.True(sandbox.Init(), sandbox.DisabledReason);
        return sandbox;
    }

    /// <summary>One frame the way ModLayer runs a developer-loaded mod: gate, events, frame, flush.</summary>
    private static bool Frame(WasmModSandbox sandbox, PresentingHost host, double dt = 0.016)
    {
        host.Now += dt;
        host.Control.BeginFrame();
        while (host.Control.TryDequeueEvent(out int id, out byte[] payload)) sandbox.DeliverClientEvent(id, payload);
        bool ran = sandbox.Frame((float)dt);
        if (ran) host.Control.EndFrame();
        return ran;
    }

    private static readonly ModLimits FastLimits = ModLimits.Default with { FrameBudgetMs = 50, InitBudgetMs = 500, MaxMemoryBytes = 4 * ModAbi.PageSize };

    private static string Results(PresentingHost host) => string.Concat(host.Logs);

    // ---- capability ------------------------------------------------------------------------------------------

    private sealed class SessionRig : IDisposable
    {
        public readonly ModTempDir Dir = new();
        public readonly FakeBackend Backend = new();
        public readonly PresentingHost Host;
        public readonly ModClientSession Session;
        public readonly ModOfferPeer Peer;
        public double Now;

        public SessionRig(byte[] module, params string[] capabilities)
        {
            Host = new PresentingHost(Backend);
            ModOffer offer = ModOffer.FromMemory(ModOfferFixture.Description(false, capabilities), ("client.wasm", module));
            Session = new ModClientSession(ModOfferFixture.Options() with { LimitCeiling = FastLimits },
                new ModCache(Dir.Sub("cache")), new ModConsentStore(), Host)
            {
                Presentation = Host.Control,
            };
            Peer = new ModOfferPeer(offer, 0);
            Pump();
            Session.ResolveConsent(ModConsentDecision.AllowOnce);
            Pump();
        }

        public void Pump()
        {
            for (int round = 0; round < 10_000; round++)
            {
                bool moved = false;
                while (Peer.TryDequeueOutbound(Now, out byte[] frame)) { Session.HandleFrame(frame, Now); moved = true; }
                Session.Update(Now);
                while (Session.TryDequeueOutbound(out byte[] frame)) { Peer.HandleFrame(frame, Now); moved = true; }
                Peer.Update(Now);
                if (moved) continue;
                if (Peer.State != ModPeerState.Sending) return;
                Now += 0.05;
            }
            throw new InvalidOperationException("the exchange did not settle");
        }

        public bool Frame()
        {
            Assert.Equal(ModSandboxState.Running, Session.Sandbox!.State);
            Now += 0.016;
            Host.Now = Now;
            Session.Update(Now);
            bool ran = Session.Frame(0.016f, Now);
            Pump();
            return ran;
        }

        public void Dispose() { Session.Dispose(); Peer.Dispose(); Dir.Dispose(); }
    }

    private const string EverythingOnce = """
        (call $report (call $req (i32.const 0) (i32.const 6)))
        (call $report (call $seek (f64.const 5)))
        (call $report (call $at (f64.const 30) (i32.const 1)))
        (call $report (i32.gt_s (call $state (i32.const 7) (i32.const 0) (i32.const 512) (i32.const 40)) (i32.const 0)))
        (call $report (i32.gt_s (call $state (i32.const 8) (i32.const 0) (i32.const 512) (i32.const 32)) (i32.const 0)))
        """;

    [Fact]
    public void WithoutTheCapabilities_EveryCallIsRefused_AndTheGameIsUntouched()
    {
        if (!WasmModSandbox.IsAvailable) return;
        using SessionRig rig = new(Wat(Probe(EverythingOnce)), ModCapabilities.Net, ModCapabilities.Sound);
        Assert.True(rig.Frame());
        // 0 = refused for the three calls, and neither record could be read.
        Assert.Equal("00000", Results(rig.Host));
        Assert.Empty(rig.Backend.Calls);
        Assert.Equal(ModSandboxState.Running, rig.Session.Sandbox!.State); // refusal never disables
    }

    [Fact]
    public void CameraWithoutReplayControl_GetsTheCamera_ButNotThePlayhead()
    {
        if (!WasmModSandbox.IsAvailable) return;
        using SessionRig rig = new(Wat(Probe(EverythingOnce)), ModCapabilities.Camera);
        Assert.True(rig.Frame());
        Assert.Equal("10010", Results(rig.Host)); // director yes, seek/at no, camera record yes, replay record no
        Assert.Equal(new[] { "director follow" }, rig.Backend.Calls);
    }

    [Fact]
    public void BothCapabilities_InALocalReplay_Work_AndTheModIsReleasedWhenItStops()
    {
        if (!WasmModSandbox.IsAvailable) return;
        using SessionRig rig = new(Wat(Probe(EverythingOnce)), ModCapabilities.Camera, ModCapabilities.ReplayControl);
        Assert.True(rig.Frame());
        Assert.Equal("11111", Results(rig.Host));
        Assert.Contains("director follow", rig.Backend.Calls);
        Assert.Contains("seek 5", rig.Backend.Calls);
        Assert.Contains("at 30 1", rig.Backend.Calls);
        Assert.True(rig.Host.Control.CameraHeld);

        // A level change stops the mod: the camera goes back and its triggers are dropped.
        rig.Session.LevelChanged();
        Assert.True(rig.Backend.Released);
        Assert.Empty(rig.Backend.Triggers);
        Assert.False(rig.Host.Control.CameraHeld);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StartupFault_ReleasesTheDirectorAndTriggers_BeforeTheSessionEnds(bool duringInstantiation)
    {
        if (!WasmModSandbox.IsAvailable) return;
        const string body = RequestFollow + " (drop (call $at (f64.const 30) (i32.const 1))) unreachable";
        string init = duringInstantiation ? $"(func $init {body}) (start $init)" : $"(func (export \"mod_init\") {body})";
        using SessionRig rig = new(Wat(Probe("", init)), ModCapabilities.Camera, ModCapabilities.ReplayControl);

        Assert.Equal(ModDeclineReason.LoadFailed, rig.Peer.DeclineReason);
        Assert.Null(rig.Session.LoadedPlan);
        Assert.Null(rig.Session.Sandbox);
        Assert.Contains("director follow", rig.Backend.Calls);
        Assert.Contains("at 30 1", rig.Backend.Calls);
        Assert.True(rig.Backend.Released);
        Assert.Null(rig.Backend.Director);
        Assert.False(rig.Host.Control.CameraHeld);
        Assert.Empty(rig.Backend.Triggers);
    }

    [Fact]
    public void AModThatFaults_StillGivesTheCameraBack()
    {
        if (!WasmModSandbox.IsAvailable) return;
        // Frame 1 takes the camera; frame 2 aborts.
        string module = Probe("""
            (if (i32.eqz (i32.load (i32.const 2000)))
              (then (i32.store (i32.const 2000) (i32.const 1)) (drop (call $req (i32.const 0) (i32.const 6))))
              (else unreachable))
            """);
        using SessionRig rig = new(Wat(module), ModCapabilities.Camera);
        Assert.True(rig.Frame());
        Assert.True(rig.Host.Control.CameraHeld);
        Assert.False(rig.Frame());
        Assert.True(rig.Backend.Released);
        Assert.False(rig.Host.Control.CameraHeld);
    }

    // ---- the gate --------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(ModViewContext.None, "00")]
    [InlineData(ModViewContext.Playing, "00")]
    [InlineData(ModViewContext.CaptureRender, "00")]
    [InlineData(ModViewContext.Spectating, "10")]
    [InlineData(ModViewContext.RelayViewer, "10")]
    [InlineData(ModViewContext.SharedReplay, "10")]
    [InlineData(ModViewContext.LocalReplay, "11")]
    public void TheGate_CameraOnlyWhereNotPlaying_TimeOnlyInALocalReplay(ModViewContext context, string expected)
    {
        if (!WasmModSandbox.IsAvailable) return;
        FakeBackend backend = new() { Context = context };
        PresentingHost host = new(backend);
        using WasmModSandbox sandbox = Run(Probe(RequestFollow + "(call $report (call $speed (f32.const 0.5)))"), host);
        Assert.True(Frame(sandbox, host));
        Assert.Equal(expected, Results(host));
        if (expected[1] == '0')
            Assert.DoesNotContain(backend.Calls, c => c.StartsWith("speed", StringComparison.Ordinal));
    }

    // [T75 review] The classification NetGame actually uses (ModViewContextRules.Classify over the facts it gathers),
    // not just the gate table: a relay viewer, a replay someone else is watching, a capture and a live player must never
    // come out as LocalReplay.
    public static IEnumerable<object[]> ViewerFacts()
    {
        var replayAlone = new ModViewFacts { HasCameraHost = true, HostsReplay = true, ConnectedPeers = 1, ClientReady = true, Observing = true };
        yield return new object[] { "replay, alone", replayAlone, ModViewContext.LocalReplay };
        yield return new object[] { "replay, no server yet", replayAlone with { ConnectedPeers = 0 }, ModViewContext.LocalReplay };
        yield return new object[] { "replay, a remote viewer", replayAlone with { ConnectedPeers = 2 }, ModViewContext.SharedReplay };
        yield return new object[] { "replay, through a relay", replayAlone with { RelayViewer = true }, ModViewContext.RelayViewer };
        yield return new object[] { "replay, capture render", replayAlone with { CaptureActive = true }, ModViewContext.CaptureRender };
        var live = new ModViewFacts { HasCameraHost = true, ClientReady = true, ConnectedPeers = 3 };
        yield return new object[] { "live, playing", live, ModViewContext.Playing };
        yield return new object[] { "live, observing", live with { Observing = true }, ModViewContext.Spectating };
        yield return new object[] { "relay viewer, observing", live with { Observing = true, RelayViewer = true }, ModViewContext.RelayViewer };
        yield return new object[] { "relay viewer before the flag (a live observer)", live with { Observing = true, ConnectedPeers = 0 }, ModViewContext.Spectating };
        // [T80 F2] The fact as NetGame derives it from the accept's replay flag (ModViewContextRules.IsRelayViewer).
        var remote = new ModViewFacts { HasCameraHost = true, ClientReady = true, Observing = true };
        yield return new object[] { "relay viewer, from the handshake flag",
            remote with { RelayViewer = ModViewContextRules.IsRelayViewer(serverAnnouncedReplay: true, hostsReplay: false, observing: true) }, ModViewContext.RelayViewer };
        yield return new object[] { "a server that claims a replay to a PLAYING client (hostile flag)",
            remote with { Observing = false, RelayViewer = ModViewContextRules.IsRelayViewer(true, false, observing: false) }, ModViewContext.Playing };
        yield return new object[] { "live server, no flag",
            remote with { RelayViewer = ModViewContextRules.IsRelayViewer(false, false, true) }, ModViewContext.Spectating };
        yield return new object[] { "local replay, its own server announces too",
            replayAlone with { RelayViewer = ModViewContextRules.IsRelayViewer(true, hostsReplay: true, observing: true) }, ModViewContext.LocalReplay };
        yield return new object[] { "live, --observe camera", live with { Observing = true, ToolCamera = true }, ModViewContext.None };
        yield return new object[] { "live, not ready", live with { ClientReady = false, Observing = true }, ModViewContext.None };
        // [T75 x T80 F2] The relay fact must not open the gate over a tool camera or before the camera is ready.
        yield return new object[] { "relay viewer, --observe camera",
            remote with { ToolCamera = true, RelayViewer = ModViewContextRules.IsRelayViewer(true, false, true) }, ModViewContext.None };
        yield return new object[] { "relay viewer, not ready",
            remote with { ClientReady = false, RelayViewer = ModViewContextRules.IsRelayViewer(true, false, true) }, ModViewContext.None };
        yield return new object[] { "no camera host", replayAlone with { HasCameraHost = false }, ModViewContext.None };
    }

    [Theory]
    [MemberData(nameof(ViewerFacts))]
    public void TheViewerClassification_GivesTimeControlOnlyToALocalReplayWithNobodyElseWatching(string what, ModViewFacts facts, ModViewContext expected)
    {
        ModViewContext context = ModViewContextRules.Classify(facts);
        Assert.True(expected == context, $"{what}: {context}, expected {expected}");

        // And through the control, as a hostile mod would drive it: no seek/speed/pause/step/at unless LocalReplay.
        FakeBackend backend = new() { Context = context };
        double now = 0;
        ModPresentationControl control = new(() => now) { Backend = backend };
        int granted = control.Seek(5) + control.SetSpeed(2) + control.SetPaused(true) + control.Step(1) + control.At(3, 1);
        if (expected == ModViewContext.LocalReplay)
            Assert.Equal(5, granted);
        else
        {
            Assert.Equal(0, granted);
            Assert.DoesNotContain(backend.Calls, c => c.StartsWith("seek") || c.StartsWith("speed") || c.StartsWith("pause")
                                                      || c.StartsWith("step") || c.StartsWith("at "));
        }
    }

    [Fact]
    public void ARelayViewerFromTheHandshakeFlag_MayMoveTheCamera_ButNotTheSharedTimeline() // [T75 x T80 F2]
    {
        ModViewContext context = ModViewContextRules.Classify(new ModViewFacts
        {
            HasCameraHost = true, ClientReady = true, Observing = true, ConnectedPeers = 0,
            RelayViewer = ModViewContextRules.IsRelayViewer(serverAnnouncedReplay: true, hostsReplay: false, observing: true),
        });
        Assert.Equal(ModViewContext.RelayViewer, context);
        Assert.True(ModPresentationControl.CameraAllowedIn(context));
        Assert.False(ModPresentationControl.ReplayAllowedIn(context));
    }

    [Fact]
    public void WhenThePlayerStartsPlaying_TheModLosesTheCamera_AndItsTriggers()
    {
        if (!WasmModSandbox.IsAvailable) return;
        FakeBackend backend = new() { Context = ModViewContext.LocalReplay };
        PresentingHost host = new(backend);
        using WasmModSandbox sandbox = Run(Probe("""
            (if (i32.eqz (i32.load (i32.const 2000)))
              (then (i32.store (i32.const 2000) (i32.const 1))
                    (drop (call $req (i32.const 0) (i32.const 6)))
                    (drop (call $at (f64.const 50) (i32.const 3)))))
            """), host);
        Assert.True(Frame(sandbox, host));
        Assert.True(host.Control.CameraHeld);
        Assert.Single(backend.Triggers);

        backend.Context = ModViewContext.Playing;
        Assert.True(Frame(sandbox, host));
        Assert.True(backend.Released);
        Assert.False(host.Control.CameraHeld);
        Assert.Empty(backend.Triggers);
        Assert.Equal(0, host.Control.TriggerCount);
    }

    [Fact]
    public void ASessionEnding_ReleasesThroughTheOldBackend()
    {
        FakeBackend backend = new();
        ModPresentationControl control = new(() => 0) { Backend = backend };
        Assert.Equal(1, control.RequestDirector("follow"));
        Assert.Equal(1, control.At(5, 1));
        control.Backend = null; // NetGame teardown: UnwireModState
        Assert.True(backend.Released);
        Assert.Empty(backend.Triggers);
        Assert.Equal(0, control.RequestDirector("follow"));
    }

    // ---- names -----------------------------------------------------------------------------------------------

    [Fact]
    public void DirectorNames_AreCheckedAndTheHostOwnedModDirectorCannotBeRequested()
    {
        FakeBackend backend = new();
        double now = 0;
        ModPresentationControl control = new(() => now += 10) { Backend = backend }; // rate is not under test here
        Assert.Equal(0, control.RequestDirector("nosuch"));
        Assert.Equal(0, control.RequestDirector("mod"));                    // set a pose instead
        Assert.Equal(0, control.RequestDirector(""));
        Assert.Equal(0, control.RequestDirector(new string('a', 200)));
        Assert.Equal(1, control.RequestDirector(" FOLLOW "));                // trimmed and lower-cased
        Assert.Equal("follow", backend.Director);
        Assert.Equal(new[] { "director follow" }, backend.Calls);
    }

    // ---- rates -----------------------------------------------------------------------------------------------

    [Fact]
    public void DirectorRequests_AreLimitedToTwoASecond_BurstFour()
    {
        if (!WasmModSandbox.IsAvailable) return;
        FakeBackend backend = new() { Context = ModViewContext.Spectating };
        PresentingHost host = new(backend);
        string ten = string.Concat(Enumerable.Repeat(RequestFollow, 10));
        using WasmModSandbox sandbox = Run(Probe(ten), host);
        Assert.True(Frame(sandbox, host, dt: 0));
        Assert.Equal("1111000000", Results(host));
        host.Logs.Clear();
        Assert.True(Frame(sandbox, host, dt: 0.5)); // one token back
        Assert.Equal("1000000000", Results(host));
        Assert.Equal(ModSandboxState.Running, sandbox.State);
    }

    [Fact]
    public void SeeksAndSteps_ShareABucket_SpeedAndPauseHaveTheirOwn_TriggersAreCapped()
    {
        FakeBackend backend = new();
        double now = 0;
        ModPresentationControl control = new(() => now) { Backend = backend };
        int jumps = 0;
        for (int i = 0; i < 20; i++)
            jumps += i % 2 == 0 ? control.Seek(i) : control.Step(1);
        Assert.Equal((int)ModPresentationControl.JumpBurst, jumps);

        int rateChanges = 0;
        for (int i = 0; i < 30; i++)
            rateChanges += i % 2 == 0 ? control.SetSpeed(0.5f) : control.SetPaused(true);
        Assert.Equal((int)ModPresentationControl.RateChangeBurst, rateChanges);

        int triggers = 0;
        for (int i = 0; i < 200; i++)
        {
            now += 1; // plenty of rate: the cap is what stops it
            triggers += control.At(i, i);
        }
        Assert.Equal(ModPresentationControl.MaxTriggers, triggers);
        Assert.Equal(ModPresentationControl.MaxTriggers, control.AtClear());
        Assert.Equal(0, control.TriggerCount);
        Assert.Equal(1, control.At(1, 1));
    }

    [Fact]
    public void TheTriggerCap_FollowsWhatTheBackendHolds_WhenItsTimelineIsReplaced()
    {
        // [T75 review] The backend drops the mod's schedule when the local timeline changes; the cap and mod_status
        // must see that, not a count the control kept on its own.
        FakeBackend backend = new();
        double now = 0;
        ModPresentationControl control = new(() => now) { Backend = backend };
        for (int i = 0; i < ModPresentationControl.MaxTriggers; i++)
        {
            now += 1;
            Assert.Equal(1, control.At(i, i));
        }
        now += 1;
        Assert.Equal(0, control.At(1, 1));
        backend.Triggers.Clear(); // what NetGame's backend does on a new timeline, without the mod asking
        Assert.Equal(0, control.TriggerCount);
        now += 1;
        Assert.Equal(1, control.At(2, 2));
        Assert.Equal(1, control.TriggerCount);
    }

    [Fact]
    public void SetPose_LastCallInAFrameWins_AndCostsTheHostOnePose()
    {
        if (!WasmModSandbox.IsAvailable) return;
        FakeBackend backend = new() { Context = ModViewContext.LocalReplay };
        PresentingHost host = new(backend);
        var body = new StringBuilder();
        for (int i = 0; i < 500; i++)
            body.Append($"(call $setpose (f32.const {i}) (f32.const 0) (f32.const 0) (f32.const 0) (f32.const 0) (f32.const 0) (f32.const 0)) (drop (call $pose (i32.const 256) (i32.const 0)))");
        using WasmModSandbox sandbox = Run(Probe(body.ToString()), host);
        Assert.True(Frame(sandbox, host));
        Assert.Equal(new[] { "pose" }, backend.Calls);
        Assert.Equal(499f, backend.Pose!.Value.OriginX);
        Assert.Equal(0f, backend.Blend); // blend 0 = cut
    }

    // ---- values ----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(float.NaN, 0, 0, 0, 0)]
    [InlineData(0, float.PositiveInfinity, 0, 0, 0)]
    [InlineData(0, 0, float.NegativeInfinity, 0, 0)]
    [InlineData(0, 0, 0, float.NaN, 0)]
    [InlineData(0, 0, 0, 0, float.NaN)]
    public void NonFinitePoses_AreRefused_NotDisabled(float x, float y, float z, float pitch, float fov)
    {
        if (!WasmModSandbox.IsAvailable) return;
        FakeBackend backend = new();
        PresentingHost host = new(backend);
        string F(float v) => float.IsNaN(v) ? "nan" : float.IsPositiveInfinity(v) ? "inf" : float.IsNegativeInfinity(v) ? "-inf" : v.ToString(System.Globalization.CultureInfo.InvariantCulture);
        using WasmModSandbox sandbox = Run(Probe(
            $"(call $setpose (f32.const {F(x)}) (f32.const {F(y)}) (f32.const {F(z)}) (f32.const {F(pitch)}) (f32.const 0) (f32.const 0) (f32.const {F(fov)})) (call $report (call $pose (i32.const 256) (i32.const 0)))"),
            host);
        Assert.True(Frame(sandbox, host));
        Assert.Equal("0", Results(host));
        Assert.Empty(backend.Calls);
        Assert.Equal(ModSandboxState.Running, sandbox.State);
    }

    [Fact]
    public void HugePoses_AreClampedToTheMapAndSaneAngles()
    {
        FakeBackend backend = new();
        ModPresentationControl control = new(() => 0) { Backend = backend };
        var pose = new ModCameraPose { OriginX = 1e30f, OriginY = -1e30f, OriginZ = 3e9f, Pitch = 1e9f, Yaw = 721f, Roll = -1e20f, Fov = 1e6f };
        Assert.Equal(1, control.SetPose(pose, int.MaxValue));
        control.EndFrame();
        ModCameraPose p = backend.Pose!.Value;
        Assert.Equal((1000f, -2000f, 500f), (p.OriginX, p.OriginY, p.OriginZ));
        Assert.InRange(p.Pitch, -90f, 90f);
        Assert.Equal(1f, p.Yaw, 3);
        Assert.InRange(p.Roll, -180f, 180f);
        Assert.Equal(ModPresentationControl.MaxFov, p.Fov);
        Assert.Equal(ModPresentationControl.MaxBlendMs / 1000f, backend.Blend);

        Assert.Equal(1, control.SetPose(new ModCameraPose { Fov = 1f }, -50));
        control.EndFrame();
        Assert.Equal(ModPresentationControl.MinFov, backend.Pose!.Value.Fov);
        Assert.Equal(0f, backend.Blend);
        Assert.Equal(1, control.SetPose(new ModCameraPose { Fov = 0f }, 0));
        control.EndFrame();
        Assert.Equal(0f, backend.Pose!.Value.Fov); // 0 = the viewer's own

        // Without known bounds the Quake range applies; with nonsense bounds too.
        backend.BoundsMin = new Vector3(float.NaN);
        Assert.Equal(1, control.SetPose(new ModCameraPose { OriginX = 1e30f }, 0));
        control.EndFrame();
        Assert.Equal(ModPresentationControl.FallbackWorldExtent, backend.Pose!.Value.OriginX);
    }

    [Fact]
    public void TimeValues_NaNIsRefused_HugeIsClamped()
    {
        FakeBackend backend = new();
        double now = 0;
        ModPresentationControl control = new(() => now += 10) { Backend = backend }; // every call a fresh bucket
        Assert.Equal(0, control.Seek(double.NaN));
        Assert.Equal(0, control.Seek(double.PositiveInfinity));
        Assert.Equal(1, control.Seek(1e300));
        Assert.Contains("seek 120", backend.Calls);                   // clamped to the demo
        Assert.Equal(1, control.Seek(-5));
        Assert.Contains("seek 0", backend.Calls);
        Assert.Equal(0, control.SetSpeed(float.NaN));
        Assert.Equal(0, control.SetSpeed(float.NegativeInfinity));
        Assert.Equal(1, control.SetSpeed(1e9f));
        Assert.Equal(1, control.SetSpeed(-1e9f));
        Assert.Contains("speed 4", backend.Calls);
        Assert.Contains("speed -4", backend.Calls);
        Assert.Equal(1, control.Step(int.MaxValue));
        Assert.Equal(1, control.Step(int.MinValue));
        Assert.Contains($"step {ModPresentationControl.MaxStepTicks}", backend.Calls);
        Assert.Contains($"step {-ModPresentationControl.MaxStepTicks}", backend.Calls);
        Assert.Equal(0, control.At(double.NaN, 1));
        Assert.Equal(0, control.At(-1, 1));
        Assert.Equal(0, control.At(1e300, 1));
        Assert.Equal(0, control.At(1, -1));
        Assert.DoesNotContain(backend.Calls, c => c.StartsWith("at ", StringComparison.Ordinal));
    }

    [Fact]
    public void ABadPosePointer_IsAnAbiViolation_LikeEveryOtherPointer()
    {
        if (!WasmModSandbox.IsAvailable) return;
        FakeBackend backend = new();
        PresentingHost host = new(backend);
        using WasmModSandbox sandbox = Run(Probe("(drop (call $pose (i32.const 65530) (i32.const 0)))"), host);
        Assert.False(Frame(sandbox, host));
        Assert.Equal(ModSandboxState.Disabled, sandbox.State);
        Assert.Contains("ABI violation", sandbox.DisabledReason);
        Assert.Empty(backend.Calls);
    }

    [Fact]
    public void AModDeclaringTheWrongSignature_IsRefusedAtLoad()
    {
        if (!WasmModSandbox.IsAvailable) return;
        byte[] module = Wat("""
            (import "vortex_1" "demo_seek" (func (param f32) (result i32)))
            (memory (export "memory") 1) (func (export "mod_frame") (param f32))
            """);
        ModLoadException e = Assert.Throws<ModLoadException>(() => WasmModSandbox.Load("x", module, new PresentingHost(new FakeBackend()), FastLimits));
        Assert.Contains("demo_seek", e.Message);
    }

    // ---- reads and events ------------------------------------------------------------------------------------

    [Fact]
    public void TheCameraRecord_CarriesTheControlFlags()
    {
        FakeBackend backend = new() { Context = ModViewContext.Spectating };
        ModPresentationControl control = new(() => 0) { Backend = backend };
        Span<byte> buffer = stackalloc byte[64];
        Assert.Equal(Marshal.SizeOf<ModCameraState>(), control.ReadCamera(buffer));
        ModCameraState state = MemoryMarshal.Read<ModCameraState>(buffer);
        Assert.Equal(ModCameraFlags.DirectorDriving | ModCameraFlags.Controllable, (ModCameraFlags)state.Flags);
        Assert.Equal(7, state.FollowedId);

        Assert.Equal(1, control.RequestDirector("freefly"));
        control.ReadCamera(buffer);
        Assert.True(((ModCameraFlags)MemoryMarshal.Read<ModCameraState>(buffer).Flags).HasFlag(ModCameraFlags.ModControlled));

        backend.Context = ModViewContext.Playing;
        control.ReadCamera(buffer);
        Assert.False(((ModCameraFlags)MemoryMarshal.Read<ModCameraState>(buffer).Flags).HasFlag(ModCameraFlags.Controllable));
        Assert.Equal(-1, control.ReadReplay(buffer)); // no timeline outside a local replay
    }

    [Fact]
    public void ReplayTriggers_ArriveAsClientEvents()
    {
        if (!WasmModSandbox.IsAvailable) return;
        FakeBackend backend = new();
        PresentingHost host = new(backend);
        // mod_event logs "<id><tag>" as two characters: '0' - id (so -3 reads as '3') and '0' + tag.
        using WasmModSandbox sandbox = Run(Probe(
            "(if (i32.eqz (i32.load (i32.const 2000))) (then (i32.store (i32.const 2000) (i32.const 1)) (drop (call $at (f64.const 12.5) (i32.const 7)))))",
            """
            (func (export "mod_alloc") (param i32) (result i32) (i32.const 4096))
            (func (export "mod_event") (param i32 i32 i32)
              (i32.store8 (i32.const 1100) (i32.sub (i32.const 48) (local.get 0)))
              (i32.store8 (i32.const 1101) (i32.add (i32.const 48) (i32.load (local.get 1))))
              (call $log (i32.const 0) (i32.const 1100) (i32.const 2))
              (if (i32.ne (local.get 2) (i32.const 16)) (then unreachable))
              (if (f64.ne (f64.load (i32.add (local.get 1) (i32.const 8))) (f64.const 12.5)) (then unreachable)))
            """), host);
        Assert.True(Frame(sandbox, host));
        Assert.Single(backend.Triggers);
        backend.ToFire.Add((7, 12.5));
        Assert.True(Frame(sandbox, host));
        Assert.Equal("37", Results(host));
        Assert.Equal(ModSandboxState.Running, sandbox.State);
    }

    [Fact]
    public void ManifestKnowsTheNewCapabilities()
    {
        Assert.True(ModCapabilities.IsKnown("camera"));
        Assert.True(ModCapabilities.IsKnown("replay_control"));
        Assert.False(ModCapabilities.IsKnown("replay"));
    }

    [Fact]
    public void TheRecordsHaveTheSizesTheAbiDocuments()
    {
        Assert.Equal(40, Marshal.SizeOf<ModCameraState>());
        Assert.Equal(28, Marshal.SizeOf<ModCameraPose>());
        Assert.Equal(32, Marshal.SizeOf<ModReplayState>());
        Assert.Equal(16, Marshal.SizeOf<ModReplayTriggerEvent>());
    }

    [Fact]
    public void QueuedReplayTriggers_AreClearedWhenReplayPermissionIsLostOrBackendChanges()
    {
        FakeBackend backend1 = new() { Context = ModViewContext.LocalReplay };
        ModPresentationControl control = new(() => 0) { Backend = backend1 };
        Assert.Equal(1, control.At(5.0, 1));
        backend1.ToFire.Add((1, 5.0));
        control.BeginFrame();

        // Losing replay permission (e.g. another viewer joins -> SharedReplay) must drop already-queued trigger events.
        backend1.Context = ModViewContext.SharedReplay;
        control.BeginFrame();
        Assert.False(control.TryDequeueEvent(out _, out _));

        // Switching to a new backend must also clear queued trigger events from the previous session.
        backend1.Context = ModViewContext.LocalReplay;
        Assert.Equal(1, control.At(6.0, 2));
        backend1.ToFire.Add((2, 6.0));
        control.BeginFrame();
        control.Backend = new FakeBackend { Context = ModViewContext.LocalReplay };
        Assert.False(control.TryDequeueEvent(out _, out _));
    }

    [Fact]
    public void PoseSetDuringServerOrKeyboardEvent_SurvivesToEndFrame()
    {
        if (!WasmModSandbox.IsAvailable) return;
        // mod_event writes a camera pose (origin.x = 42 + eventId, fov = 90) and calls camera_set_pose; mod_frame does nothing.
        byte[] wasm = Wat("""
            (import "vortex_1" "camera_set_pose" (func $pose (param i32 i32) (result i32)))
            (import "vortex_1" "input_capture" (func $capture (param i32)))
            (memory (export "memory") 1)
            (func (export "mod_init")
              (call $capture (i32.const 1)))
            (func (export "mod_alloc") (param i32) (result i32) (i32.const 4096))
            (func (export "mod_event") (param i32 i32 i32)
              (f32.store (i32.const 512) (f32.add (f32.const 42) (f32.convert_i32_s (local.get 0))))
              (f32.store (i32.const 536) (f32.const 90))
              (drop (call $pose (i32.const 512) (i32.const 0))))
            (func (export "mod_frame") (param f32))
            """);
        using SessionRig rig = new(wasm, ModCapabilities.Net, ModCapabilities.Camera);
        // 1. Server event: Session.Frame must call Presentation.BeginFrame() BEFORE Offer.TryDequeueEvent.
        Assert.True(rig.Peer.TrySendToClient(5, "hi"u8));
        rig.Pump();
        Assert.True(rig.Frame());
        Assert.NotNull(rig.Backend.Pose);
        Assert.Equal(47f, rig.Backend.Pose!.Value.OriginX);

        // 2. Keyboard client event delivered after BeginPresentationFrame() before Session.Frame().
        rig.Backend.Pose = null;
        rig.Now += 0.016;
        rig.Host.Now = rig.Now;
        rig.Session.Update(rig.Now);
        rig.Session.BeginPresentationFrame();
        byte[] keyPayload = new byte[8];
        BitConverter.TryWriteBytes(keyPayload.AsSpan(0, 4), (int)'a');
        BitConverter.TryWriteBytes(keyPayload.AsSpan(4, 4), 1);
        Assert.True(rig.Session.DeliverClientEvent(ModAbi.ClientEventKey, keyPayload));
        Assert.True(rig.Session.Frame(0.016f, rig.Now));
        Assert.NotNull(rig.Backend.Pose);
        Assert.Equal(41f, rig.Backend.Pose!.Value.OriginX); // 42 + (-1)
    }
}
