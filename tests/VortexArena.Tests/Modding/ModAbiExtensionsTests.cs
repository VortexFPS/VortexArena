using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using VortexArena.Modding;
using Wasmtime;
using Xunit;

namespace VortexArena.Tests.Modding;

/// <summary>
/// What vortex_1 gained after its first release: dynamic textures, sub-pictures and lines, the input and
/// HUD records, files from the mod's own packs, input capture and streamed sound. Two promises are tested
/// throughout: a guest cannot reach past its own memory or its limits, and whatever it made the host hold
/// is handed back however it stops.
/// </summary>
public class ModAbiExtensionsTests
{
    // ---- hosts -------------------------------------------------------------------------------------

    /// <summary>A host written before the additions: it implements none of the new members.</summary>
    private class OldHost : IModHost
    {
        public readonly List<byte[]> Sent = new();
        public readonly List<string> Calls = new();

        public void Log(ModLogLevel level, string message) { }
        public int EntityCount => 0;
        public double Time => 0;
        public virtual int ReadState(ModStateKind kind, int index, Span<byte> destination) => -1;
        public bool TryGetCvar(string name, out string value) { value = ""; return false; }
        public int ResolveAsset(ModAssetKind kind, string path) => 0;
        public float MeasureText(int fontId, float size, string text) => 0;
        public bool SendToServer(ReadOnlySpan<byte> payload) { Sent.Add(payload.ToArray()); return true; }
        public void DrawRect(float x, float y, float w, float h, uint rgba) => Calls.Add("rect");
        public void DrawPic(int id, float x, float y, float w, float h, uint rgba) { }
        public void DrawText(int font, float x, float y, float size, uint rgba, ReadOnlySpan<byte> utf8) { }
        public void SetClip(float x, float y, float w, float h) { }
        public void ResetClip() { }
        public void PlaySound(int id, int channel, float volume, float pitch) { }
    }

    private sealed class NewHost : OldHost, IModHost
    {
        public readonly Dictionary<string, byte[]> Files = new();
        public readonly List<byte[]> Textures = new(), Pcm = new();
        public int LargestDestination = -1, DataAnswer = int.MinValue;
        public bool HasSound = true;
        private int _nextTexture = 40;

        public override int ReadState(ModStateKind kind, int index, Span<byte> destination) => kind switch
        {
            ModStateKind.Input => Copy(SampleInput, destination),
            ModStateKind.HudExtra => Copy(SampleHud, destination),
            _ => -1,
        };

        int IModHost.CreateDynamicTexture(int width, int height) { Calls.Add($"create {width}x{height}"); return ++_nextTexture; }
        bool IModHost.UpdateDynamicTexture(int texId, ReadOnlySpan<byte> rgba8) { Calls.Add($"update {texId} {rgba8.Length}"); Textures.Add(rgba8.ToArray()); return true; }
        void IModHost.DestroyDynamicTexture(int texId) => Calls.Add($"destroy {texId}");
        void IModHost.BindViewmodelScreenTexture(int texId, int surfaceSlot) => Calls.Add($"bind {texId} {surfaceSlot}");
        void IModHost.SetInputCapture(int flags) => Calls.Add($"capture {flags}");

        int IModHost.ReadModData(string path, Span<byte> destination)
        {
            LargestDestination = Math.Max(LargestDestination, destination.Length);
            if (DataAnswer != int.MinValue) return DataAnswer;
            return Files.TryGetValue(path, out byte[]? bytes) ? CopyBytes(bytes, destination) : -1;
        }

        int IModHost.ListModData(string prefix, Span<byte> destination)
        {
            LargestDestination = Math.Max(LargestDestination, destination.Length);
            string list = string.Join('\n', Files.Keys.Where(p => p.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal));
            return CopyBytes(Encoding.UTF8.GetBytes(list), destination);
        }

        bool IModHost.PushAudioPcm(int channel, int sampleRate, ReadOnlySpan<byte> pcm16)
        {
            if (!HasSound) return false;
            Calls.Add($"pcm {channel} {sampleRate} {pcm16.Length}");
            Pcm.Add(pcm16.ToArray());
            return true;
        }

        void IModCommandSink.DrawDynamicTex(int texId, float x, float y, float w, float h, uint rgba) => Calls.Add($"dyntex {texId} {x} {y} {w} {h} {rgba:X8}");

        private static int CopyBytes(byte[] bytes, Span<byte> destination)
        {
            bytes.AsSpan(0, Math.Min(bytes.Length, destination.Length)).CopyTo(destination);
            return bytes.Length;
        }

        private static int Copy<T>(T record, Span<byte> destination) where T : unmanaged
        {
            ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref record, 1));
            int n = Math.Min(bytes.Length, destination.Length);
            bytes[..n].CopyTo(destination);
            return n;
        }
    }

    private static readonly ModInputState SampleInput = new()
    {
        Buttons = (int)(ModInputButtons.Up | ModInputButtons.Action1), JustPressed = (int)ModInputButtons.Up, JustReleased = (int)ModInputButtons.Shop,
        MouseX = 400.5f, MouseY = 300.25f, MouseButtons = (int)ModMouseButtons.Right, MouseWheelDelta = -1f, CaptureFlags = 3,
    };

    private static readonly ModHudExtraState SampleHud = new()
    {
        ActiveWeaponId = 1, ActiveWeaponFlags = 2, AmmoShells = 3, AmmoNails = 4, AmmoRockets = 5, AmmoCells = 6, ItemsMask = 7, PowerupsMask = 8, KeysMask = 9,
        QuadTime = 10, InvulnTime = 11, InvisTime = 12, SuitTime = 13, Frags = 14, Score = 15, AliveState = 16, SpectatingEntityIndex = 17,
        DamageFlash = 0.5f, UnderwaterFraction = 0.25f,
    };

    // ---- guests ------------------------------------------------------------------------------------

    private static readonly ModLimits FastLimits = ModLimits.Default with { FrameBudgetMs = 100, InitBudgetMs = 500, MaxMemoryBytes = 4 * ModAbi.PageSize };

    internal const string Imports = """
        (import "vortex_1" "texture_create" (func $create (param i32 i32) (result i32)))
        (import "vortex_1" "texture_update" (func $update (param i32 i32 i32) (result i32)))
        (import "vortex_1" "texture_destroy" (func $destroy (param i32)))
        (import "vortex_1" "viewmodel_screen_bind" (func $bind (param i32 i32)))
        (import "vortex_1" "data_read" (func $read (param i32 i32 i32 i32) (result i32)))
        (import "vortex_1" "data_list" (func $list (param i32 i32 i32 i32) (result i32)))
        (import "vortex_1" "input_capture" (func $capture (param i32)))
        (import "vortex_1" "audio_pcm_push" (func $pcm (param i32 i32 i32 i32) (result i32)))
        (import "vortex_1" "state_read" (func $state (param i32 i32 i32 i32) (result i32)))
        (import "vortex_1" "commands" (func $commands (param i32 i32)))
        (import "vortex_1" "send_to_server" (func $send (param i32 i32) (result i32)))
        """;

    /// <summary>
    /// A guest with every new import, one page of memory (65,536 bytes), and $answer, which appends an i32
    /// to a list at 60000. The list goes to the "server" at the end of each frame.
    /// </summary>
    private static WasmModSandbox Load(IModHost host, string frame, string extra = "", ModLimits? limits = null, int pages = 1) =>
        WasmModSandbox.Load("test", Module.ConvertText($$"""
            (module
            {{Imports}}
            (memory (export "memory") {{pages}})
            (global $n (mut i32) (i32.const 0))
            (func $answer (param i32)
              (i32.store (i32.add (i32.const 60000) (i32.mul (global.get $n) (i32.const 4))) (local.get 0))
              (global.set $n (i32.add (global.get $n) (i32.const 1))))
            {{extra}}
            (func (export "mod_frame") (param f32) (local $i i32) (local $t i32)
              (global.set $n (i32.const 0))
              {{frame}}
              (drop (call $send (i32.const 60000) (i32.mul (global.get $n) (i32.const 4))))))
            """), host, limits ?? FastLimits);

    private static int[] RunFrame(OldHost host, string frame, string extra = "", ModLimits? limits = null, int pages = 1)
    {
        using WasmModSandbox sandbox = Load(host, frame, extra, limits, pages);
        Assert.True(sandbox.Init(), sandbox.DisabledReason);
        Assert.True(sandbox.Frame(0f), sandbox.DisabledReason);
        return Answers(host);
    }

    private static int[] Answers(OldHost host) => MemoryMarshal.Cast<byte, int>(host.Sent[^1]).ToArray();

    // ---- record layout -----------------------------------------------------------------------------

    [Fact]
    public void TheNewRecordsHaveTheDocumentedLayout()
    {
        Assert.Equal(32, Unsafe.SizeOf<ModInputState>());
        Assert.Equal(76, Unsafe.SizeOf<ModHudExtraState>());
        Assert.Equal(12, (int)Marshal.OffsetOf<ModInputState>(nameof(ModInputState.MouseX)));
        Assert.Equal(28, (int)Marshal.OffsetOf<ModInputState>(nameof(ModInputState.CaptureFlags)));
        Assert.Equal(36, (int)Marshal.OffsetOf<ModHudExtraState>(nameof(ModHudExtraState.QuadTime)));
        Assert.Equal(52, (int)Marshal.OffsetOf<ModHudExtraState>(nameof(ModHudExtraState.Frags)));
        Assert.Equal(72, (int)Marshal.OffsetOf<ModHudExtraState>(nameof(ModHudExtraState.UnderwaterFraction)));

        Assert.Equal((5, 6), ((int)ModStateKind.Input, (int)ModStateKind.HudExtra));
        Assert.Equal(1 << 4, (int)ModInputButtons.Action1);
        Assert.Equal(1 << 12, (int)ModInputButtons.Menu);
        Assert.Equal(1 << 20, (int)ModInputButtons.SecondaryFire);
    }

    // ---- the command buffer ------------------------------------------------------------------------

    private sealed class Sink : IModCommandSink
    {
        public readonly List<string> Calls = new();
        public void DrawRect(float x, float y, float w, float h, uint rgba) => Check(x, y, w, h);
        public void DrawPic(int id, float x, float y, float w, float h, uint rgba) => Check(x, y, w, h);
        public void DrawText(int font, float x, float y, float size, uint rgba, ReadOnlySpan<byte> utf8) => Check(x, y, size);
        public void SetClip(float x, float y, float w, float h) => Check(x, y, w, h);
        public void ResetClip() { }
        public void PlaySound(int id, int channel, float volume, float pitch) => Check(volume, pitch);
        public void DrawDynamicTex(int texId, float x, float y, float w, float h, uint rgba)
        { Check(x, y, w, h); Calls.Add($"dyntex {texId} {x} {y} {w} {h} {rgba:X8}"); }
        public void DrawSubPic(int id, float x, float y, float w, float h, float u0, float v0, float u1, float v1, uint rgba)
        { Check(x, y, w, h, u0, v0, u1, v1); Calls.Add($"subpic {id} {x} {y} {w} {h} {u0} {v0} {u1} {v1} {rgba:X8}"); }
        public void DrawLine(float x0, float y0, float x1, float y1, float thickness, uint rgba)
        { Check(x0, y0, x1, y1, thickness); Calls.Add($"line {x0} {y0} {x1} {y1} {thickness} {rgba:X8}"); }

        private static void Check(params float[] values) => Assert.All(values, v => Assert.True(float.IsFinite(v)));
    }

    private static byte[] Written(Action<ModCommandWriter> write)
    {
        ModCommandWriter writer = new();
        write(writer);
        return writer.Written.ToArray();
    }

    private static readonly (string Name, byte[] Bytes, int Floats)[] Commands =
    {
        ("dyntex", Written(w => w.DrawDynamicTex(3, 1, 2, 128, 128, 0x11223344)), 4),
        ("subpic", Written(w => w.DrawSubPic(4, 1, 2, 30, 40, 0, 0.5f, 0.25f, 1, 0x55667788)), 8),
        ("line", Written(w => w.DrawLine(1, 2, 3, 4, 1.5f, 0x99AABBCC)), 5),
    };

    [Fact]
    public void NewCommands_DecodeWithTheirArgumentsInOrder()
    {
        Sink sink = new();
        byte[] all = Commands.SelectMany(c => c.Bytes).ToArray();
        Assert.Equal(3, ModCommandDecoder.Decode(all, sink));
        Assert.Equal(new[]
        {
            "dyntex 3 1 2 128 128 11223344",
            "subpic 4 1 2 30 40 0 0.5 0.25 1 55667788",
            "line 1 2 3 4 1.5 99AABBCC",
        }, sink.Calls);
    }

    [Fact]
    public void NewCommands_HaveTheDocumentedOpcodesAndSizes()
    {
        (int, int)[] headers = Commands.Select(c => ((int)BitConverter.ToUInt16(c.Bytes, 0), (int)BitConverter.ToUInt16(c.Bytes, 2))).ToArray();
        Assert.Equal(new[] { (7, 28), (8, 44), (9, 28) }, headers);
        Assert.All(Commands, c => Assert.Equal(c.Bytes.Length, BitConverter.ToUInt16(c.Bytes, 2)));
    }

    [Fact]
    public void NewCommands_OfAnyOtherSizeAreRefused()
    {
        foreach ((string name, byte[] bytes, _) in Commands)
        {
            for (int size = 0; size <= 64; size++)
            {
                if (size == bytes.Length) continue;
                byte[] wrong = new byte[Math.Max(size, 4)];
                bytes.AsSpan(0, Math.Min(bytes.Length, wrong.Length)).CopyTo(wrong);
                BitConverter.TryWriteBytes(wrong.AsSpan(2), (ushort)size);
                Sink sink = new();
                Assert.True(ModCommandDecoder.Decode(wrong, sink) < 0, $"{name} accepted a size of {size}");
                Assert.Empty(sink.Calls);
            }

            // The right size in the header, but a buffer that ends before the record does.
            for (int cut = 1; cut < bytes.Length; cut++)
                Assert.True(ModCommandDecoder.Decode(bytes.AsSpan(0, cut), new Sink()) < 0, $"{name} accepted when cut to {cut} bytes");
        }
    }

    [Fact]
    public void NewCommands_WithANonFiniteNumberInAnyPlaceAreRefused()
    {
        foreach ((string name, byte[] bytes, int floats) in Commands)
        {
            int first = name == "line" ? 4 : 8;
            for (int i = 0; i < floats; i++)
            {
                foreach (float bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
                {
                    byte[] copy = (byte[])bytes.Clone();
                    BitConverter.TryWriteBytes(copy.AsSpan(first + i * 4), bad);
                    Sink sink = new();
                    Assert.True(ModCommandDecoder.Decode(copy, sink) < 0, $"{name}: float {i} = {bad}");
                    Assert.Empty(sink.Calls);
                }
            }
        }
    }

    [Fact]
    public void Decoder_SurvivesRandomDamageToTheNewCommands()
    {
        Random random = new(20261224);
        byte[] valid = Commands.SelectMany(c => c.Bytes).ToArray();
        int accepted = 0;
        for (int round = 0; round < 50_000; round++)
        {
            byte[] bytes = (byte[])valid.Clone();
            for (int flips = random.Next(1, 6); flips > 0; flips--) bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
            // The sink asserts that no non-finite number ever gets through.
            if (ModCommandDecoder.Decode(bytes.AsSpan(0, random.Next(bytes.Length + 1)), new Sink()) > 0) accepted++;
        }
        Assert.True(accepted > 0, "every damaged buffer was refused, so the fuzz never reached the drawing code");
    }

    [Fact]
    public void ASinkFromBeforeTheNewCommands_IgnoresThem()
    {
        OldHost host = new();
        byte[] all = Commands.SelectMany(c => c.Bytes).ToArray();
        Assert.Equal(3, ModCommandDecoder.Decode(all, host));
        Assert.Empty(host.Calls);
    }

    // ---- compatibility -----------------------------------------------------------------------------

    [Fact]
    public void AHostFromBeforeTheAdditions_RefusesEverythingAndTheModKeepsRunning()
    {
        if (!WasmModSandbox.IsAvailable) return;
        int[] answers = RunFrame(new OldHost(), """
            (call $answer (call $create (i32.const 8) (i32.const 8)))
            (call $answer (call $update (i32.const 1) (i32.const 0) (i32.const 256)))
            (call $destroy (i32.const 1))
            (call $bind (i32.const 1) (i32.const 0))
            (call $answer (call $read (i32.const 0) (i32.const 0) (i32.const 0) (i32.const 0)))
            (call $answer (call $list (i32.const 0) (i32.const 0) (i32.const 0) (i32.const 0)))
            (call $capture (i32.const 3))
            (call $answer (call $pcm (i32.const 0) (i32.const 22050) (i32.const 0) (i32.const 64)))
            (call $answer (call $state (i32.const 5) (i32.const 0) (i32.const 0) (i32.const 32)))
            (call $answer (call $state (i32.const 6) (i32.const 0) (i32.const 0) (i32.const 76)))
            """);
        Assert.Equal(new[] { 0, 0, -1, -1, 0, -1, -1 }, answers);
    }

    [Theory]
    [InlineData("texture_create", "(param i32) (result i32)")]
    [InlineData("texture_update", "(param i32 i32) (result i32)")]
    [InlineData("texture_destroy", "(param i32) (result i32)")]
    [InlineData("viewmodel_screen_bind", "(param i32)")]
    [InlineData("data_read", "(param i32 i32 i32 i64) (result i32)")]
    [InlineData("data_list", "(param i32 i32 i32 i32)")]
    [InlineData("input_capture", "(param f32)")]
    [InlineData("audio_pcm_push", "(param i32 f32 i32 i32) (result i32)")]
    public void ANewImportWithTheWrongSignature_IsRefusedAtLoad(string name, string signature)
    {
        if (!WasmModSandbox.IsAvailable) return;
        byte[] wasm = Module.ConvertText($"""
            (module (import "vortex_1" "{name}" (func {signature}))
            (memory (export "memory") 1) (func (export "mod_frame") (param f32)))
            """);
        ModLoadException refusal = Assert.Throws<ModLoadException>(() => WasmModSandbox.Load("test", wasm, new NewHost(), FastLimits));
        Assert.Contains(name, refusal.Message);
    }

    // ---- textures ----------------------------------------------------------------------------------

    [Fact]
    public void ATexture_IsCreatedPaintedDrawnBoundAndDestroyed()
    {
        if (!WasmModSandbox.IsAvailable) return;
        NewHost host = new();
        RunFrame(host, """
            (local.set $t (call $create (i32.const 2) (i32.const 1)))
            (call $answer (call $update (local.get $t) (i32.const 0) (i32.const 8)))
            (i32.store (i32.const 104) (local.get $t))
            (call $commands (i32.const 100) (i32.const 28))
            (call $bind (local.get $t) (i32.const 7))
            (call $destroy (local.get $t))
            """, """
            (data (i32.const 0) "\01\02\03\04\05\06\07\08")
            (data (i32.const 100) "\07\00\1c\00\00\00\00\00\00\00\80\3f\00\00\00\40\00\00\80\3f\00\00\00\40\ff\ff\ff\ff")
            """);
        Assert.Equal(new[] { 1 }, Answers(host));
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, host.Textures.Single());
        // Destroying the texture on show takes it off the weapon first.
        Assert.Equal(new[] { "create 2x1", "update 41 8", "dyntex 41 1 2 1 2 FFFFFFFF", "bind 41 7", "bind 0 0", "destroy 41" }, host.Calls);
    }

    [Fact]
    public void TextureCreate_RefusesBadSizesWithoutAskingTheHost()
    {
        if (!WasmModSandbox.IsAvailable) return;
        NewHost host = new();
        (int W, int H)[] sizes = { (0, 8), (8, 0), (-1, 8), (8, int.MinValue), (513, 8), (8, 513), (int.MaxValue, int.MaxValue), (65536, 65536), (512, 512) };
        int[] answers = RunFrame(host, string.Concat(sizes.Select(s => $"(call $answer (call $create (i32.const {s.W}) (i32.const {s.H})))")));
        Assert.All(answers[..^1], a => Assert.Equal(0, a));
        Assert.Equal(41, answers[^1]);
        Assert.Equal("create 512x512", host.Calls[0]);
    }

    [Fact]
    public void TextureCreate_StopsAtSixteenHeldAndResumesOnceOneIsFreed()
    {
        if (!WasmModSandbox.IsAvailable) return;
        NewHost host = new();
        using WasmModSandbox sandbox = Load(host, """
            (loop $again
              (call $answer (call $create (i32.const 4) (i32.const 4)))
              (br_if $again (i32.lt_s (local.tee $i (i32.add (local.get $i) (i32.const 1))) (i32.const 18))))
            (call $destroy (i32.const 41))
            """);
        Assert.True(sandbox.Init());
        Assert.True(sandbox.Frame(0f), sandbox.DisabledReason);
        Assert.Equal(Enumerable.Range(41, 16).Concat(new[] { 0, 0 }), Answers(host));

        // The next frame has exactly the one freed place.
        Assert.True(sandbox.Frame(0f), sandbox.DisabledReason);
        Assert.Equal(new[] { 57 }.Concat(Enumerable.Repeat(0, 17)), Answers(host));
    }

    [Fact]
    public void TextureCreate_CannotBeUsedToChurnTheGraphicsMemory()
    {
        if (!WasmModSandbox.IsAvailable) return;
        NewHost host = new();
        RunFrame(host, """
            (loop $again
              (call $destroy (call $create (i32.const 4) (i32.const 4)))
              (br_if $again (i32.lt_s (local.tee $i (i32.add (local.get $i) (i32.const 1))) (i32.const 100))))
            """);
        Assert.Equal(FastLimits.MaxTextureCreatesPerCall, host.Calls.Count(c => c.StartsWith("create", StringComparison.Ordinal)));
    }

    [Fact]
    public void TextureUpdate_WantsAnIdTheGuestHoldsAndExactlyItsSize()
    {
        if (!WasmModSandbox.IsAvailable) return;
        NewHost host = new();
        int[] answers = RunFrame(host, """
            (local.set $t (call $create (i32.const 4) (i32.const 4)))
            (call $answer (call $update (local.get $t) (i32.const 0) (i32.const 64)))
            (call $answer (call $update (local.get $t) (i32.const 0) (i32.const 63)))
            (call $answer (call $update (local.get $t) (i32.const 0) (i32.const 65)))
            (call $answer (call $update (local.get $t) (i32.const 0) (i32.const 0)))
            (call $answer (call $update (i32.const 1) (i32.const 0) (i32.const 64)))
            (call $destroy (local.get $t))
            (call $answer (call $update (local.get $t) (i32.const 0) (i32.const 64)))
            (call $destroy (local.get $t))
            (call $destroy (i32.const 999))
            """);
        Assert.Equal(new[] { 1, 0, 0, 0, 0, 0 }, answers);
        Assert.Equal(new[] { "create 4x4", "update 41 64", "destroy 41" }, host.Calls);
    }

    [Fact]
    public void ViewmodelBind_IgnoresUnknownTexturesAndSlots()
    {
        if (!WasmModSandbox.IsAvailable) return;
        NewHost host = new();
        RunFrame(host, """
            (local.set $t (call $create (i32.const 4) (i32.const 4)))
            (call $bind (i32.const 0) (i32.const 0))
            (call $bind (i32.const 5) (i32.const 0))
            (call $bind (local.get $t) (i32.const -1))
            (call $bind (local.get $t) (i32.const 8))
            (call $bind (local.get $t) (i32.const 2))
            (call $bind (i32.const 0) (i32.const 99))
            """);
        Assert.Equal(new[] { "create 4x4", "bind 41 2", "bind 0 0", "destroy 41" }, host.Calls);
    }

    // ---- files -------------------------------------------------------------------------------------

    private const string Paths = """(data (i32.const 0) "carts/a.p8") (data (i32.const 32) "carts/") (data (i32.const 48) "nothing")""";

    private static NewHost HostWithFiles()
    {
        NewHost host = new();
        host.Files["carts/a.p8"] = Encoding.ASCII.GetBytes("abcdefghij");
        host.Files["carts/b.p8"] = Encoding.ASCII.GetBytes("b");
        host.Files["gfx/x.tga"] = Array.Empty<byte>();
        return host;
    }

    [Fact]
    public void DataRead_ReturnsTheFullLengthAndCopiesOnlyWhatFits()
    {
        if (!WasmModSandbox.IsAvailable) return;
        NewHost host = HostWithFiles();
        int[] answers = RunFrame(host, """
            (call $answer (call $read (i32.const 0) (i32.const 10) (i32.const 0) (i32.const 0)))
            (call $answer (call $read (i32.const 0) (i32.const 10) (i32.const 1000) (i32.const 4)))
            (call $answer (i32.load (i32.const 1000)))
            (call $answer (i32.load (i32.const 1004)))
            (call $answer (call $read (i32.const 0) (i32.const 10) (i32.const 1000) (i32.const 100)))
            (call $answer (i32.load (i32.const 1006)))
            (call $answer (call $read (i32.const 48) (i32.const 7) (i32.const 1000) (i32.const 100)))
            """, Paths);
        Assert.Equal(new[] { 10, 10, BitConverter.ToInt32("abcd"u8), 0, 10, BitConverter.ToInt32("ghij"u8), -1 }, answers);
    }

    [Fact]
    public void DataList_FiltersByPrefixAndTruncates()
    {
        if (!WasmModSandbox.IsAvailable) return;
        NewHost host = HostWithFiles();
        int[] answers = RunFrame(host, """
            (call $answer (call $list (i32.const 32) (i32.const 6) (i32.const 1000) (i32.const 1000)))
            (call $answer (i32.load8_u (i32.const 1010)))
            (call $answer (call $list (i32.const 32) (i32.const 6) (i32.const 3000) (i32.const 4)))
            (call $answer (i32.load (i32.const 3000)))
            (call $answer (i32.load (i32.const 3004)))
            (call $answer (call $list (i32.const 48) (i32.const 7) (i32.const 1000) (i32.const 1000)))
            (call $answer (call $list (i32.const 0) (i32.const 0) (i32.const 0) (i32.const 0)))
            """, Paths);
        Assert.Equal(new[] { 21, '\n', 21, BitConverter.ToInt32("cart"u8), 0, 0, 31 }, answers);
    }

    [Fact]
    public void DataRead_CopiesNoMoreThanTheLimitHoweverMuchRoomTheGuestOffers()
    {
        if (!WasmModSandbox.IsAvailable) return;
        NewHost host = HostWithFiles();
        ModLimits limits = FastLimits with { MaxDataReadBytes = 5 };
        int[] answers = RunFrame(host, """
            (call $answer (call $read (i32.const 0) (i32.const 10) (i32.const 1000) (i32.const 30000)))
            (call $answer (i32.load8_u (i32.const 1004)))
            (call $answer (i32.load8_u (i32.const 1005)))
            (call $answer (call $list (i32.const 32) (i32.const 6) (i32.const 1000) (i32.const 30000)))
            """, Paths, limits);
        Assert.Equal(new[] { 10, 'e', 0, 21 }, answers);
        Assert.Equal(5, host.LargestDestination);
    }

    [Fact]
    public void DataRead_NeverPassesOnAnOddNegativeAnswer()
    {
        if (!WasmModSandbox.IsAvailable) return;
        NewHost host = new() { DataAnswer = -500 };
        Assert.Equal(new[] { -1 }, RunFrame(host, "(call $answer (call $read (i32.const 0) (i32.const 10) (i32.const 0) (i32.const 0)))", Paths));
    }

    // ---- input and the HUD record ------------------------------------------------------------------

    [Fact]
    public void StateRead_GivesInputAndHudExtra_AndHonoursAShortBuffer()
    {
        if (!WasmModSandbox.IsAvailable) return;
        NewHost host = new();
        int[] answers = RunFrame(host, """
            (call $answer (call $state (i32.const 5) (i32.const 0) (i32.const 1000) (i32.const 64)))
            (call $answer (call $state (i32.const 6) (i32.const 0) (i32.const 2000) (i32.const 128)))
            (call $answer (call $state (i32.const 5) (i32.const 0) (i32.const 3000) (i32.const 12)))
            (call $answer (i32.load (i32.const 3012)))
            (drop (call $send (i32.const 1000) (i32.const 32)))
            (drop (call $send (i32.const 2000) (i32.const 76)))
            """);
        Assert.Equal(new[] { 32, 76, 12, 0 }, answers);
        Assert.Equal(SampleInput, MemoryMarshal.Read<ModInputState>(host.Sent[0]));
        Assert.Equal(SampleHud, MemoryMarshal.Read<ModHudExtraState>(host.Sent[1]));
        // In the order ABI.md gives, field by field.
        Assert.Equal(Enumerable.Range(1, 9), MemoryMarshal.Cast<byte, int>(host.Sent[1])[..9].ToArray());
        Assert.Equal(new[] { 10f, 11f, 12f, 13f }, MemoryMarshal.Cast<byte, float>(host.Sent[1])[9..13].ToArray());
        Assert.Equal(Enumerable.Range(14, 4), MemoryMarshal.Cast<byte, int>(host.Sent[1])[13..17].ToArray());
    }

    [Fact]
    public void InputCapture_PassesOnOnlyTheKnownBits()
    {
        if (!WasmModSandbox.IsAvailable) return;
        NewHost host = new();
        RunFrame(host, """
            (call $capture (i32.const 1))
            (call $capture (i32.const -1))
            (call $capture (i32.const 4))
            """);
        Assert.Equal(new[] { "capture 1", "capture 3", "capture 0" }, host.Calls); // already 0, so nothing on the way out
    }

    // ---- sound -------------------------------------------------------------------------------------

    [Fact]
    public void PcmPush_ChecksEveryArgument()
    {
        if (!WasmModSandbox.IsAvailable) return;
        NewHost host = new();
        (int Channel, int Rate, int Length)[] pushes =
        {
            (-1, 22050, 64), (4, 22050, 64), (0, 7999, 64), (0, 48001, 64), (0, -1, 64), (0, 22050, 0), (0, 22050, 63), (0, 22050, 32770),
            (0, 8000, 2), (3, 48000, 32768),
        };
        int[] answers = RunFrame(host, string.Concat(pushes.Select(p =>
            $"(call $answer (call $pcm (i32.const {p.Channel}) (i32.const {p.Rate}) (i32.const 0) (i32.const {p.Length})))")),
            """(data (i32.const 0) "\34\12")""");
        Assert.Equal(new[] { 0, 0, 0, 0, 0, 0, 0, 0, 1, 1 }, answers);
        Assert.Equal(new[] { "pcm 0 8000 2", "pcm 3 48000 32768" }, host.Calls);
        Assert.Equal(new byte[] { 0x34, 0x12 }, host.Pcm[0]);
    }

    [Fact]
    public void PcmPush_IsLimitedPerCallAndStartsAfreshInTheNext()
    {
        if (!WasmModSandbox.IsAvailable) return;
        NewHost host = new();
        using WasmModSandbox sandbox = Load(host, """
            (loop $again
              (call $answer (call $pcm (i32.const 0) (i32.const 22050) (i32.const 0) (i32.const 64)))
              (br_if $again (i32.lt_s (local.tee $i (i32.add (local.get $i) (i32.const 1))) (i32.const 12))))
            """);
        Assert.True(sandbox.Init());
        for (int frame = 0; frame < 2; frame++)
        {
            Assert.True(sandbox.Frame(0f), sandbox.DisabledReason);
            Assert.Equal(FastLimits.MaxPcmPushesPerCall, Answers(host).Sum());
        }
    }

    [Fact]
    public void PcmPush_WithoutTheSoundCapability_ReturnsZeroAndTheModRunsOn()
    {
        if (!WasmModSandbox.IsAvailable) return;
        NewHost host = new() { HasSound = false };
        Assert.Equal(new[] { 0 }, RunFrame(host, "(call $answer (call $pcm (i32.const 0) (i32.const 22050) (i32.const 0) (i32.const 64)))"));
        Assert.Empty(host.Pcm);
    }

    // ---- hostile pointers --------------------------------------------------------------------------

    [Theory]
    [InlineData("(drop (call $update (i32.const 41) (i32.const 65530) (i32.const 64)))")]
    [InlineData("(drop (call $update (i32.const 41) (i32.const -64) (i32.const 64)))")]
    [InlineData("(drop (call $update (i32.const 41) (i32.const 0) (i32.const -1)))")]
    [InlineData("(drop (call $update (i32.const 41) (i32.const 2147483647) (i32.const 2147483647)))")]
    [InlineData("(drop (call $read (i32.const 65530) (i32.const 10) (i32.const 0) (i32.const 0)))")]
    [InlineData("(drop (call $read (i32.const 0) (i32.const 4097) (i32.const 0) (i32.const 0)))")]
    [InlineData("(drop (call $read (i32.const 0) (i32.const 10) (i32.const 65530) (i32.const 10)))")]
    [InlineData("(drop (call $read (i32.const 0) (i32.const 10) (i32.const 0) (i32.const 2147483647)))")]
    [InlineData("(drop (call $read (i32.const 0) (i32.const 10) (i32.const 0) (i32.const -1)))")]
    [InlineData("(drop (call $list (i32.const -1) (i32.const 1) (i32.const 0) (i32.const 0)))")]
    [InlineData("(drop (call $list (i32.const 0) (i32.const 6) (i32.const 65535) (i32.const 2)))")]
    [InlineData("(drop (call $list (i32.const 0) (i32.const 6) (i32.const 0) (i32.const -2147483648)))")]
    [InlineData("(drop (call $pcm (i32.const 0) (i32.const 22050) (i32.const 65530) (i32.const 64)))")]
    [InlineData("(drop (call $pcm (i32.const 0) (i32.const 22050) (i32.const 0) (i32.const -2)))")]
    [InlineData("(drop (call $state (i32.const 5) (i32.const 0) (i32.const 65530) (i32.const 32)))")]
    [InlineData("(drop (call $state (i32.const 6) (i32.const 0) (i32.const 0) (i32.const -1)))")]
    public void APointerOutsideGuestMemory_DisablesTheModAndNeverReachesTheHost(string call)
    {
        if (!WasmModSandbox.IsAvailable) return;
        NewHost host = HostWithFiles();
        using WasmModSandbox sandbox = Load(host, "(drop (call $create (i32.const 4) (i32.const 4)))" + call, Paths);
        Assert.True(sandbox.Init());
        Assert.False(sandbox.Frame(0f));
        Assert.Equal(ModSandboxState.Disabled, sandbox.State);
        Assert.NotNull(sandbox.DisabledReason);
        Assert.Equal(new[] { "create 4x4", "destroy 41" }, host.Calls);
        Assert.Equal(-1, host.LargestDestination);
    }

    // ---- giving it all back ------------------------------------------------------------------------

    private const string TakeEverything = """
        (call $capture (i32.const 3))
        (local.set $t (call $create (i32.const 4) (i32.const 4)))
        (drop (call $create (i32.const 8) (i32.const 8)))
        (call $bind (local.get $t) (i32.const 1))
        """;

    private static readonly string[] Taken = { "capture 3", "create 4x4", "create 8x8", "bind 41 1" };
    private static readonly string[] GivenBack = { "capture 0", "bind 0 0", "destroy 41", "destroy 42" };

    [Fact]
    public void AModThatFaults_LosesInputCaptureScreenAndTextures()
    {
        if (!WasmModSandbox.IsAvailable) return;
        NewHost host = new();
        WasmModSandbox sandbox = Load(host, TakeEverything + "(unreachable)");
        Assert.True(sandbox.Init());
        Assert.False(sandbox.Frame(0f));
        Assert.Equal(Taken.Concat(GivenBack), host.Calls);

        sandbox.Dispose(); // and only once
        Assert.Equal(Taken.Length + GivenBack.Length, host.Calls.Count);
    }

    [Fact]
    public void AModThatHangs_LosesInputCapture()
    {
        if (!WasmModSandbox.IsAvailable) return;
        NewHost host = new();
        using WasmModSandbox sandbox = Load(host, "(call $capture (i32.const 3)) (loop $forever (br $forever))");
        Assert.True(sandbox.Init());
        Assert.False(sandbox.Frame(0f));
        Assert.Equal(new[] { "capture 3", "capture 0" }, host.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AModThatIsUnloaded_LosesInputCaptureScreenAndTextures(bool shutdownFirst)
    {
        if (!WasmModSandbox.IsAvailable) return;
        NewHost host = new();
        WasmModSandbox sandbox = Load(host, TakeEverything);
        Assert.True(sandbox.Init());
        Assert.True(sandbox.Frame(0f), sandbox.DisabledReason);
        if (shutdownFirst) sandbox.Shutdown();
        sandbox.Dispose();
        Assert.Equal(Taken.Concat(GivenBack), host.Calls);
    }

    [Fact]
    public void AModThatFailsToStart_LosesInputCaptureToo()
    {
        if (!WasmModSandbox.IsAvailable) return;
        NewHost host = new();
        using WasmModSandbox sandbox = Load(host, "", """(func (export "mod_init") (call $capture (i32.const 1)) (unreachable))""");
        Assert.False(sandbox.Init());
        Assert.Equal(new[] { "capture 1", "capture 0" }, host.Calls);
    }

    // ---- limits ------------------------------------------------------------------------------------

    [Fact]
    public void AServerCannotRaiseTheNewLimits()
    {
        ModLimits greedy = ModLimits.Default with
        {
            MaxDynamicTextures = 1000, MaxDynamicTextureDim = 8192, MaxDynamicTextureBytes = int.MaxValue, MaxTextureCreatesPerCall = 1000,
            MaxDataReadBytes = int.MaxValue, MaxPcmPushBytes = int.MaxValue, MaxPcmPushesPerCall = 1000,
        };
        Assert.Equal(ModLimits.Default, greedy.ClampTo(ModLimits.Default));
    }
}
