using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Wasmtime;

namespace VortexArena.Modding;

public enum ModSandboxState
{
    /// <summary>Instantiated; <see cref="WasmModSandbox.Init"/> has not run yet.</summary>
    Loaded,
    Running,
    /// <summary>Trapped, overran a budget or broke the ABI. Every further call is a no-op.</summary>
    Disabled,
}

/// <summary>The module was refused before any of its code ran. The message says which rule it broke.</summary>
public sealed class ModLoadException : Exception
{
    public ModLoadException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// A module that has been validated and compiled to machine code but not yet given a host or run:
/// the product of <see cref="WasmModSandbox.Compile"/>, the slow half of loading, which needs no host
/// and may run on any thread. <see cref="WasmModSandbox.Load(ModCompiledModule, IModHost)"/> takes it
/// over; if that never happens, dispose it.
/// </summary>
public sealed class ModCompiledModule : IDisposable
{
    private Wasmtime.Engine? _engine;
    private Wasmtime.Module? _module;

    internal ModCompiledModule(string name, ModLimits limits, Wasmtime.Engine engine, Wasmtime.Module module, bool fromCache, double milliseconds)
    {
        Name = name;
        Limits = limits;
        _engine = engine;
        _module = module;
        FromCache = fromCache;
        Milliseconds = milliseconds;
    }

    public string Name { get; }
    public ModLimits Limits { get; }
    /// <summary>True when the machine code came from the <see cref="ModCompileCache"/> instead of the compiler.</summary>
    public bool FromCache { get; }
    /// <summary>How long producing it took, compiler or cache, in milliseconds.</summary>
    public double Milliseconds { get; }

    /// <summary>Hands the engine and module to a sandbox, which then owns them. Null once taken or disposed.</summary>
    internal (Wasmtime.Engine Engine, Wasmtime.Module Module)? Take()
    {
        Wasmtime.Engine? engine = Interlocked.Exchange(ref _engine, null);
        Wasmtime.Module? module = Interlocked.Exchange(ref _module, null);
        return engine is null || module is null ? null : (engine, module);
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _module, null)?.Dispose();
        Interlocked.Exchange(ref _engine, null)?.Dispose();
    }
}

/// <summary>Thrown inside a host import when the guest passes something it has no right to. Becomes a trap.</summary>
internal sealed class ModViolationException : Exception
{
    public ModViolationException(string message) : base(message) { }
}

/// <summary>
/// One downloaded WebAssembly module, instantiated with no authority except <see cref="IModHost"/>.
///
/// The contract with the rest of the client is that a guest can waste its own budget and nothing
/// else. Whatever it does - loops forever, recurses without end, asks for a gigabyte, hands an import
/// a pointer outside its memory, emits a malformed command buffer - the call returns false, the
/// sandbox moves to <see cref="ModSandboxState.Disabled"/> with a reason, and the game carries on
/// without the mod. Nothing here throws at the caller once <see cref="Load"/> has succeeded.
///
/// Not thread-safe: use one instance from one thread. Create a fresh one per match rather than reusing
/// it, so no guest state survives into the next server's session.
/// </summary>
public sealed class WasmModSandbox : IDisposable
{
    /// <summary>
    /// Period of the watchdog that advances Wasmtime's epoch. Budgets are rounded up to whole ticks, and
    /// the OS timer may be coarser than this (about 15 ms on Windows unless something raised the timer
    /// resolution), so a budget is a ceiling on a stuck guest, not a scheduler.
    /// </summary>
    public const int EpochTickMs = 2;

    private static readonly Lazy<string?> s_unavailableReason = new(ProbeRuntime);

    /// <summary>
    /// False where the Wasmtime native library cannot be loaded - today that is any RID the NuGet package
    /// ships no binary for (linux-ppc64le). Callers treat it as "this client cannot run mods".
    /// </summary>
    public static bool IsAvailable => s_unavailableReason.Value is null;
    public static string? UnavailableReason => s_unavailableReason.Value;

    private readonly IModHost _host;
    private readonly Engine _engine;
    private readonly Module _module;
    private readonly Linker _linker;
    private readonly Store _store;
    private readonly Timer _watchdog;
    private readonly object _engineLock = new();
    private bool _disposed;
    private bool _inGuest;
    private int _logLinesThisCall, _textureCreatesThisCall, _pcmPushesThisCall;

    // What the guest has made the host hold for it, so that it can be handed back when the guest stops
    // for any reason - including a failed start, after which nobody else knows these ids.
    private readonly Dictionary<int, int> _textureBytes = new();   // id -> width * height * 4
    private int _boundTexture;
    private ModInputCapture _capture;

    // Client events (keys, text) since the last frame: how many, and the time the guest spent on them.
    private int _clientEventsThisFrame;
    private TimeSpan _clientEventTime, _lastClientEventTime;
    private int _keyboardGeneration;

    private Memory _memory = null!;
    private Action? _initialize, _init, _shutdown;
    private Action<float> _frame = null!;
    private Action<int, int, int>? _event;
    private Func<int, int>? _alloc;

    public string Name { get; }
    public ModLimits Limits { get; }
    public ModSandboxState State { get; private set; } = ModSandboxState.Loaded;
    public string? DisabledReason { get; private set; }

    /// <summary>Current size of the guest's linear memory, for the diagnostics overlay.</summary>
    public long MemoryBytes => State == ModSandboxState.Disabled || _disposed ? 0 : _memory.GetLength();

    private WasmModSandbox(string name, IModHost host, ModLimits limits, Engine engine, Module module)
    {
        Name = name;
        _host = host;
        Limits = limits;
        _engine = engine;
        _module = module;
        _linker = new Linker(engine);
        _store = new Store(engine);
        _watchdog = new Timer(_ => Tick(), null, EpochTickMs, EpochTickMs);
    }

    /// <summary>
    /// Validates, compiles and instantiates <paramref name="wasm"/>. No guest code runs here except the
    /// module's own start function, which executes under the init budget.
    /// </summary>
    /// <exception cref="ModLoadException">The module is oversized, malformed, or asks for something outside the ABI.</exception>
    public static WasmModSandbox Load(string name, ReadOnlySpan<byte> wasm, IModHost host, ModLimits? limits = null, ModCompileCache? compileCache = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        return Load(Compile(name, wasm, limits, compileCache), host);
    }

    /// <summary>
    /// The slow half of loading: validates <paramref name="wasm"/> and compiles it to machine code - or,
    /// with a <paramref name="compileCache"/>, reads back what this client compiled for these exact bytes
    /// before. No guest code runs and no host is involved, so this may be called on a worker thread; the
    /// result is then given to <see cref="Load(ModCompiledModule, IModHost)"/> on the thread that owns the
    /// host.
    /// </summary>
    /// <exception cref="ModLoadException">The module is oversized or is not valid WebAssembly.</exception>
    public static ModCompiledModule Compile(string name, ReadOnlySpan<byte> wasm, ModLimits? limits = null, ModCompileCache? compileCache = null)
    {
        limits ??= ModLimits.Default;
        if (!IsAvailable) throw new ModLoadException($"the WebAssembly runtime is unavailable on this platform: {UnavailableReason}");
        if (wasm.Length > limits.MaxModuleBytes)
            throw new ModLoadException($"module is {wasm.Length} bytes; the limit is {limits.MaxModuleBytes}");

        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        Engine engine = new(BuildConfig(limits));
        Module? module = null;
        try
        {
            bool fromCache = false;
            string? key = compileCache is null ? null : ModCompileCache.KeyFor(wasm, EngineFingerprint(limits));
            if (key is not null && compileCache!.TryRead(key, out byte[] stored))
            {
                // The bytes passed the cache's own checksum, so they are something this installation wrote.
                // Wasmtime still refuses them if they were made by another version or for other settings.
                try
                {
                    module = Module.Deserialize(engine, name, stored);
                    fromCache = true;
                }
                catch (WasmtimeException)
                {
                    compileCache.Remove(key);
                }
            }

            if (module is null)
            {
                try { module = Module.FromBytes(engine, name, wasm); }
                catch (WasmtimeException e) { throw new ModLoadException($"not a valid WebAssembly module: {FirstLine(e.Message)}", e); }

                if (key is not null)
                {
                    try { compileCache!.Write(key, module.Serialize()); }
                    catch (WasmtimeException) { }
                }
            }

            double milliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            return new ModCompiledModule(name, limits, engine, module, fromCache, milliseconds);
        }
        catch
        {
            module?.Dispose();
            engine.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The fast half of loading: checks what the module imports and exports against the interface, binds
    /// the host and instantiates. No guest code runs here except the module's own start function, which
    /// executes under the init budget. Takes ownership of <paramref name="compiled"/> either way.
    /// </summary>
    /// <exception cref="ModLoadException">The module asks for something outside the ABI, or failed to instantiate.</exception>
    public static WasmModSandbox Load(ModCompiledModule compiled, IModHost host)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        ArgumentNullException.ThrowIfNull(host);
        if (compiled.Take() is not { } parts) throw new ModLoadException("the compiled module was already loaded or disposed");

        WasmModSandbox sandbox = new(compiled.Name, host, compiled.Limits, parts.Engine, parts.Module);
        try
        {
            sandbox.CheckExports();
            sandbox.DefineImports();
            sandbox.Instantiate();
            return sandbox;
        }
        catch
        {
            sandbox.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Every engine setting that changes the machine code generated for a module, as text. It is part of
    /// the compile cache's key, so it MUST change whenever <see cref="BuildConfig"/> does - Wasmtime would
    /// refuse a mismatched artifact anyway, but a stale key would make every load a wasted read.
    /// </summary>
    private static int EffectiveMaxStackBytes(ModLimits limits) =>
        // macOS secondary threads (including .NET ThreadPool workers) default to a 512 KiB OS stack, so a
        // 1 MiB Wasm stack limit puts Wasmtime's check past the OS stack guard page on runaway recursion.
        OperatingSystem.IsMacOS() ? Math.Min(limits.MaxStackBytes, 256 * 1024) : limits.MaxStackBytes;

    private static string EngineFingerprint(ModLimits limits)
    {
        int stack = EffectiveMaxStackBytes(limits);
        return OperatingSystem.IsMacOS()
            ? $"epoch=1;threads=0;memory64=0;multi-memory=0;gc=0;component-model=0;stack={stack};traps=software"
            : $"epoch=1;threads=0;memory64=0;multi-memory=0;gc=0;component-model=0;stack={stack}";
    }

    /// <summary>Runs the guest's one-off start-up (<c>_initialize</c>, then <c>mod_init</c>).</summary>
    public bool Init()
    {
        if (State != ModSandboxState.Loaded) return false;
        if (_initialize is not null && !Call(Limits.InitBudgetMs, ModAbi.ExportInitialize, _initialize)) return false;
        if (_init is not null && !Call(Limits.InitBudgetMs, ModAbi.ExportInit, _init)) return false;
        State = ModSandboxState.Running;
        return true;
    }

    /// <summary>Runs one frame of the guest. Returns false, without throwing, when the mod is or becomes disabled.</summary>
    public bool Frame(float deltaSeconds)
    {
        if (State != ModSandboxState.Running) return false;
        _clientEventsThisFrame = 0;
        _clientEventTime = _lastClientEventTime = TimeSpan.Zero;
        return Call(Limits.FrameBudgetMs, ModAbi.ExportFrame, (_frame, deltaSeconds),
            static args => { args._frame(args.deltaSeconds); return 0; }, out _);
    }

    /// <summary>
    /// Delivers a message from the server half of the mod to the guest. The payload is copied into a buffer
    /// the guest allocates through <c>mod_alloc</c> and then owns. Ids below zero are the client's own and are
    /// refused here, whoever asks: see <see cref="DeliverClientEvent"/>.
    /// </summary>
    public bool Event(int eventId, ReadOnlySpan<byte> payload) => eventId >= 0 && Deliver(eventId, payload);

    /// <summary>
    /// Delivers one of the client's own events, <see cref="ModAbi.ClientEventKey"/> or
    /// <see cref="ModAbi.ClientEventText"/>. The last check before a mod learns what is typed, so it depends on
    /// nothing the host got right: the guest must hold the keyboard at this moment
    /// (<see cref="ModInputCapture.Keyboard"/>), and the payload must be a key a mod may know about or printable
    /// text. Returns false when the event was dropped, also once a frame's share is used up:
    /// <see cref="ModAbi.MaxClientEventsPerFrame"/> events, or one frame budget of the guest's time for all of
    /// them together. <see cref="Frame"/> starts a new share.
    /// </summary>
    public bool DeliverClientEvent(int eventId, ReadOnlySpan<byte> payload)
    {
        if (State != ModSandboxState.Running || _event is null || _alloc is null) return false;
        bool isKeyboardEvent = eventId is ModAbi.ClientEventKey or ModAbi.ClientEventText;
        if (isKeyboardEvent && (_capture & ModInputCapture.Keyboard) == 0) return false;
        bool valid = eventId switch
        {
            ModAbi.ClientEventKey => ModKeyboard.IsKeyPayload(payload),
            ModAbi.ClientEventText => ModKeyboard.IsTextPayload(payload),
            ModAbi.ClientEventReplayTrigger => payload.Length == Marshal.SizeOf<ModReplayTriggerEvent>(),
            _ => false,
        };
        if (!valid || _clientEventsThisFrame >= ModAbi.MaxClientEventsPerFrame) return false;

        // Drop the tail of a slow burst before starting another call unlikely to fit. The watchdog
        // still enforces the remaining share if the next handler is slower than the previous one.
        TimeSpan remaining = TimeSpan.FromMilliseconds(Limits.FrameBudgetMs) - _clientEventTime;
        if (remaining <= _lastClientEventTime) return false;
        _clientEventsThisFrame++;
        long started = Stopwatch.GetTimestamp();
        bool delivered = Deliver(eventId, payload, started, remaining);
        _lastClientEventTime = Stopwatch.GetElapsedTime(started);
        _clientEventTime += _lastClientEventTime;
        return delivered;
    }

    private bool Deliver(int eventId, ReadOnlySpan<byte> payload, long started = 0, TimeSpan remaining = default)
    {
        if (State != ModSandboxState.Running || _event is null) return false;
        if (payload.Length > Limits.MaxCommandBytes) return false;

        int pointer = 0, length = payload.Length;
        int budget = Limits.FrameBudgetMs;
        if (length > 0)
        {
            if (_alloc is not { } alloc) return false;
            int generation = _keyboardGeneration;
            bool isKeyboardEvent = eventId is ModAbi.ClientEventKey or ModAbi.ClientEventText;
            if (eventId < 0) budget = (int)Math.Ceiling(remaining.TotalMilliseconds);
            if (!Call(budget, ModAbi.ExportAlloc, (alloc, length), static args => args.alloc(args.length), out pointer)) return false;
            if (pointer <= 0 || (long)pointer + length > _memory.GetLength())
            {
                Disable($"{ModAbi.ExportAlloc} returned a buffer outside guest memory");
                return false;
            }
            if (eventId < 0)
            {
                // mod_alloc is guest code too. It can give up capture (even reclaim it) or
                // exhaust the share. Do not put a single byte of the key in memory then.
                if (isKeyboardEvent && generation != _keyboardGeneration) return false;
                remaining -= Stopwatch.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero) return false;
                budget = (int)Math.Ceiling(remaining.TotalMilliseconds);
            }
            payload.CopyTo(_memory.GetSpan(pointer, length));
        }

        return Call(budget, ModAbi.ExportEvent, (_event, eventId, pointer, length),
            static args => { args._event(args.eventId, args.pointer, args.length); return 0; }, out _);
    }

    /// <summary>Best-effort <c>mod_shutdown</c>, under the init budget. Safe to call in any state.</summary>
    public void Shutdown()
    {
        if (State == ModSandboxState.Running && _shutdown is not null)
            Call(Limits.InitBudgetMs, ModAbi.ExportShutdown, _shutdown);
        if (State != ModSandboxState.Disabled) Disable("shut down");
    }

    public void Dispose()
    {
        lock (_engineLock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        ReleaseHostResources();
        _watchdog.Dispose();
        _store.Dispose();
        _linker.Dispose();
        _module.Dispose();
        _engine.Dispose();
    }

    // ------------------------------------------------------------------------------------------------

    private static string? ProbeRuntime()
    {
        try
        {
            // Must use BuildConfig (not bare `new Engine()`) so macOS never installs Wasmtime's
            // process-global Mach exception port handler thread on the first Engine creation.
            using Engine engine = new(BuildConfig(ModLimits.Default));
            return null;
        }
        catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or TypeInitializationException)
        {
            return $"{RuntimeInformation.RuntimeIdentifier}: {FirstLine(e.Message)}";
        }
    }

    private static Config BuildConfig(ModLimits limits)
    {
        Config config = new Config()
            .WithEpochInterruption(true)
            .WithMaximumStackSize(EffectiveMaxStackBytes(limits));

        // Features no v1 guest needs. Each is one less piece of the engine a hostile module can reach.
        // Guarded individually because the C API omits entry points for features a given native build
        // was compiled without, and the binding reports that only when the method is called.
        Optional(() => config.WithWasmThreads(false));
        Optional(() => config.WithMemory64(false));
        Optional(() => config.WithMultiMemory(false));
        Optional(() => config.WithGc(false));
        Optional(() => config.WithComponentModel(false));

        // On macOS CoreCLR registers a Mach exception port on the process, which runs BEFORE POSIX
        // sigaction handlers: enabling Wasmtime Mach ports fights CoreCLR's handler, while disabling
        // Mach ports alone lets Wasmtime's hardware trap faults (udf / guard pages) hit CoreCLR's Mach
        // port first and abort with Internal CLR error 0x80131506. Disabling both Mach ports and
        // signals-based traps makes Wasmtime handle all WebAssembly traps purely in software.
        ConfigureMacosTraps(config);
        return config;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NativeConfigBoolSetter(nint config, [MarshalAs(UnmanagedType.I1)] bool enable);

    /// <summary>
    /// Configure Wasmtime on macOS to avoid both Mach exception ports and hardware signal-based traps so
    /// WebAssembly traps never collide with the .NET CoreCLR Mach exception handler.
    /// Calls <c>wasmtime_config_macos_use_mach_ports_set</c> (working around Wasmtime.Dotnet 48.0.2's
    /// missing <c>_set</c> suffix) and <c>wasmtime_config_signals_based_traps_set</c> directly.
    /// </summary>
    public static void ConfigureMacosTraps(Config config)
    {
        if (!OperatingSystem.IsMacOS()) return;
        Optional(() => config.WithMemoryGuardSize(0));

        bool machPortsSet = false;
        try
        {
            config.WithMacosMachPorts(false);
            machPortsSet = true;
        }
        catch (EntryPointNotFoundException) { }

        if (typeof(Config).GetProperty("NativeHandle", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)?.GetValue(config) is not SafeHandle handle
            || handle.IsInvalid)
            return;
        if (!NativeLibrary.TryLoad("wasmtime", typeof(Engine).Assembly, null, out nint lib))
            return;

        bool added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            nint raw = handle.DangerousGetHandle();
            if (!machPortsSet && NativeLibrary.TryGetExport(lib, "wasmtime_config_macos_use_mach_ports_set", out nint setMach))
                Marshal.GetDelegateForFunctionPointer<NativeConfigBoolSetter>(setMach)(raw, false);
            if (NativeLibrary.TryGetExport(lib, "wasmtime_config_signals_based_traps_set", out nint setSignals))
                Marshal.GetDelegateForFunctionPointer<NativeConfigBoolSetter>(setSignals)(raw, false);
        }
        finally
        {
            if (added) handle.DangerousRelease();
        }
    }

    private static void Optional(Action configure)
    {
        try { configure(); }
        catch (EntryPointNotFoundException) { }
    }

    private void Tick()
    {
        lock (_engineLock)
        {
            if (!_disposed) _engine.IncrementEpoch();
        }
    }

    private void CheckExports()
    {
        bool hasMemory = false, hasFrame = false;
        foreach (Export export in _module.Exports)
        {
            switch (export)
            {
                case MemoryExport memory when export.Name == ModAbi.ExportMemory:
                    if (memory.Is64Bit) throw new ModLoadException("64-bit memories are not supported");
                    if (memory.Minimum * ModAbi.PageSize > Limits.MaxMemoryBytes)
                        throw new ModLoadException($"module starts with {memory.Minimum * ModAbi.PageSize} bytes of memory; the limit is {Limits.MaxMemoryBytes}");
                    hasMemory = true;
                    break;
                case FunctionExport function:
                    string? expected = export.Name switch
                    {
                        ModAbi.ExportInitialize or ModAbi.ExportInit or ModAbi.ExportShutdown => "()",
                        ModAbi.ExportFrame => "(f32)",
                        ModAbi.ExportEvent => "(i32,i32,i32)",
                        ModAbi.ExportAlloc => "(i32)->i32",
                        _ => null, // other exports are the guest's own business; the host never calls them
                    };
                    if (expected is null) break;
                    string actual = Signature(function.Parameters, function.Results);
                    if (actual != expected)
                        throw new ModLoadException($"export '{export.Name}' has signature {actual}; the ABI requires {expected}");
                    hasFrame |= export.Name == ModAbi.ExportFrame;
                    break;
            }
        }
        if (!hasMemory) throw new ModLoadException($"module does not export its memory as '{ModAbi.ExportMemory}'");
        if (!hasFrame) throw new ModLoadException($"module does not export '{ModAbi.ExportFrame}'");
    }

    private void DefineImports()
    {
        DefineVortexImports();
        foreach (Import import in _module.Imports)
        {
            if (import is not FunctionImport function)
                throw new ModLoadException($"module imports '{import.ModuleName}.{import.Name}', which is not a function; only host functions can be imported");

            string signature = Signature(function.Parameters, function.Results);
            switch (import.ModuleName)
            {
                case ModAbi.ImportModule:
                    if (!s_vortexSignatures.TryGetValue(import.Name, out string? expected))
                        throw new ModLoadException($"module imports '{ModAbi.ImportModule}.{import.Name}', which this client does not provide");
                    if (signature != expected)
                        throw new ModLoadException($"import '{ModAbi.ImportModule}.{import.Name}' is declared as {signature}; the ABI defines {expected}");
                    break;
                case ModAbi.WasiModule:
                    WasiStubs.Define(_linker, function, this);
                    break;
                default:
                    throw new ModLoadException($"module imports from '{import.ModuleName}'; only '{ModAbi.ImportModule}' is available");
            }
        }
    }

    private static readonly Dictionary<string, string> s_vortexSignatures = new(StringComparer.Ordinal)
    {
        ["log"] = "(i32,i32,i32)",
        ["commands"] = "(i32,i32)",
        ["state_read"] = "(i32,i32,i32,i32)->i32",
        ["entity_count"] = "()->i32",
        ["cvar_get"] = "(i32,i32,i32,i32)->i32",
        ["asset_id"] = "(i32,i32,i32)->i32",
        ["text_width"] = "(i32,f32,i32,i32)->f32",
        ["time_now"] = "()->f64",
        ["send_to_server"] = "(i32,i32)->i32",
        ["texture_create"] = "(i32,i32)->i32",
        ["texture_update"] = "(i32,i32,i32)->i32",
        ["texture_destroy"] = "(i32)",
        ["viewmodel_screen_bind"] = "(i32,i32)",
        ["data_read"] = "(i32,i32,i32,i32)->i32",
        ["data_list"] = "(i32,i32,i32,i32)->i32",
        ["input_capture"] = "(i32)",
        ["audio_pcm_push"] = "(i32,i32,i32,i32)->i32",
        // [T75] camera (capability "camera") and local replay time control (capability "replay_control").
        ["camera_request_director"] = "(i32,i32)->i32",
        ["camera_set_pose"] = "(i32,i32)->i32",
        ["camera_release"] = "()->i32",
        ["demo_seek"] = "(f64)->i32",
        ["demo_speed"] = "(f32)->i32",
        ["demo_pause"] = "(i32)->i32",
        ["demo_step"] = "(i32)->i32",
        ["demo_at"] = "(f64,i32)->i32",
        ["demo_at_clear"] = "()->i32",
    };

    private void DefineVortexImports()
    {
        const string m = ModAbi.ImportModule;

        _linker.DefineFunction(m, "log", (Caller caller, int level, int ptr, int len) =>
            LogFromGuest((ModLogLevel)Math.Clamp(level, 0, 2), GuestString(caller, ptr, len)));

        _linker.DefineFunction(m, "commands", (Caller caller, int ptr, int len) =>
        {
            ReadOnlySpan<byte> buffer = GuestBytes(caller, ptr, len, Limits.MaxCommandBytes);
            if (ModCommandDecoder.Decode(buffer, _host) < 0)
                throw new ModViolationException("malformed command buffer");
        });

        _linker.DefineFunction(m, "state_read", (Caller caller, int kind, int index, int ptr, int capacity) =>
            _host.ReadState((ModStateKind)kind, index, GuestBytes(caller, ptr, capacity, Limits.MaxCommandBytes)));

        _linker.DefineFunction(m, "entity_count", () => _host.EntityCount);

        // Returns the value's full UTF-8 length (so the guest can retry with a bigger buffer), or -1
        // when the cvar is not one a mod may read. Unknown and forbidden are deliberately the same answer.
        _linker.DefineFunction(m, "cvar_get", (Caller caller, int namePtr, int nameLen, int outPtr, int capacity) =>
        {
            string name = GuestString(caller, namePtr, nameLen);
            if (!_host.TryGetCvar(name, out string value)) return -1;
            byte[] utf8 = Encoding.UTF8.GetBytes(value);
            Span<byte> destination = GuestBytes(caller, outPtr, capacity, Limits.MaxStringBytes);
            utf8.AsSpan(0, Math.Min(utf8.Length, destination.Length)).CopyTo(destination);
            return utf8.Length;
        });

        _linker.DefineFunction(m, "asset_id", (Caller caller, int kind, int ptr, int len) =>
            _host.ResolveAsset((ModAssetKind)kind, GuestString(caller, ptr, len)));

        _linker.DefineFunction(m, "text_width", (Caller caller, int font, float size, int ptr, int len) =>
        {
            float width = _host.MeasureText(font, size, GuestString(caller, ptr, len));
            return float.IsFinite(width) ? width : 0f;
        });

        _linker.DefineFunction(m, "time_now", () => _host.Time);

        _linker.DefineFunction(m, "send_to_server", (Caller caller, int ptr, int len) =>
            _host.SendToServer(GuestBytes(caller, ptr, len, Limits.MaxCommandBytes)) ? 1 : 0);

        // [T75] Camera and replay control. The pointers are checked like every other one (a bad one is an ABI
        // violation and disables the mod); every VALUE problem - a NaN, a name that is not a director, the wrong
        // moment - is the host's plain 0, because the guest may legitimately not know the client's state yet.
        _linker.DefineFunction(m, "camera_request_director", (Caller caller, int ptr, int len) =>
            _host.CameraRequestDirector(GuestString(caller, ptr, len)));

        _linker.DefineFunction(m, "camera_set_pose", (Caller caller, int ptr, int blendMs) =>
        {
            ReadOnlySpan<byte> bytes = GuestBytes(caller, ptr, Marshal.SizeOf<ModCameraPose>(), Limits.MaxCommandBytes);
            ModCameraPose pose = MemoryMarshal.Read<ModCameraPose>(bytes);
            return _host.CameraSetPose(pose, blendMs);
        });

        _linker.DefineFunction(m, "camera_release", () => _host.CameraRelease());
        _linker.DefineFunction(m, "demo_seek", (double seconds) => _host.ReplaySeek(seconds));
        _linker.DefineFunction(m, "demo_speed", (float speed) => _host.ReplaySetSpeed(speed));
        _linker.DefineFunction(m, "demo_pause", (int paused) => _host.ReplaySetPaused(paused != 0));
        _linker.DefineFunction(m, "demo_step", (int ticks) => _host.ReplayStep(ticks));
        _linker.DefineFunction(m, "demo_at", (double seconds, int tag) => _host.ReplayAt(seconds, tag));
        _linker.DefineFunction(m, "demo_at_clear", () => _host.ReplayAtClear());

        // For the imports below, a pointer range outside guest memory is a violation as everywhere else,
        // but a wrong size or an id the guest does not hold is an answer (0), not a fault.

        _linker.DefineFunction(m, "texture_create", (Caller _, int width, int height) => CreateTexture(width, height));

        _linker.DefineFunction(m, "texture_update", (Caller caller, int id, int ptr, int len) =>
        {
            ReadOnlySpan<byte> pixels = GuestBytes(caller, ptr, len, int.MaxValue);
            if (!_textureBytes.TryGetValue(id, out int expected) || pixels.Length != expected) return 0;
            return _host.UpdateDynamicTexture(id, pixels) ? 1 : 0;
        });

        _linker.DefineFunction(m, "texture_destroy", (Caller _, int id) =>
        {
            if (!_textureBytes.Remove(id)) return;
            if (_boundTexture == id) BindViewmodelScreen(0, 0);
            _host.DestroyDynamicTexture(id);
        });

        _linker.DefineFunction(m, "viewmodel_screen_bind", (Caller _, int id, int slot) =>
        {
            if (id == 0) BindViewmodelScreen(0, 0);
            else if (_textureBytes.ContainsKey(id) && slot is >= 0 and < ModAbi.ViewmodelScreenSlots) BindViewmodelScreen(id, slot);
        });

        _linker.DefineFunction(m, "data_read", (Caller caller, int pathPtr, int pathLen, int outPtr, int capacity) =>
        {
            string path = GuestString(caller, pathPtr, pathLen);
            return Math.Max(-1, _host.ReadModData(path, DataDestination(caller, outPtr, capacity)));
        });

        _linker.DefineFunction(m, "data_list", (Caller caller, int prefixPtr, int prefixLen, int outPtr, int capacity) =>
        {
            string prefix = GuestString(caller, prefixPtr, prefixLen);
            return Math.Max(-1, _host.ListModData(prefix, DataDestination(caller, outPtr, capacity)));
        });

        _linker.DefineFunction(m, "input_capture", (Caller _, int flags) =>
        {
            flags &= (int)ModInputCapture.All;
            if ((_capture & ModInputCapture.Keyboard) != 0 && ((ModInputCapture)flags & ModInputCapture.Keyboard) == 0)
                _keyboardGeneration++;
            _capture = (ModInputCapture)flags;
            _host.SetInputCapture(flags);
        });

        _linker.DefineFunction(m, "audio_pcm_push", (Caller caller, int channel, int sampleRate, int ptr, int len) =>
        {
            ReadOnlySpan<byte> pcm = GuestBytes(caller, ptr, len, int.MaxValue);
            if (channel is < 0 or >= ModAbi.PcmChannels) return 0;
            if (sampleRate is < ModAbi.MinPcmSampleRate or > ModAbi.MaxPcmSampleRate) return 0;
            if (pcm.IsEmpty || (pcm.Length & 1) != 0 || pcm.Length > Limits.MaxPcmPushBytes) return 0;
            if (_pcmPushesThisCall++ >= Limits.MaxPcmPushesPerCall) return 0;
            return _host.PushAudioPcm(channel, sampleRate, pcm) ? 1 : 0;
        });
    }

    private int CreateTexture(int width, int height)
    {
        if (width < 1 || height < 1 || width > Limits.MaxDynamicTextureDim || height > Limits.MaxDynamicTextureDim) return 0;
        long bytes = (long)width * height * 4;
        if (bytes > Limits.MaxDynamicTextureBytes || _textureBytes.Count >= Limits.MaxDynamicTextures) return 0;
        if (_textureCreatesThisCall >= Limits.MaxTextureCreatesPerCall) return 0;
        _textureCreatesThisCall++;

        int id = _host.CreateDynamicTexture(width, height);
        if (id <= 0) return 0;
        _textureBytes[id] = (int)bytes;
        return id;
    }

    private void BindViewmodelScreen(int id, int slot)
    {
        if (id == 0 && _boundTexture == 0) return;
        _boundTexture = id;
        _host.BindViewmodelScreenTexture(id, slot);
    }

    /// <summary>The guest's output buffer, cut to what one call may copy. All of it must be the guest's own memory.</summary>
    private Span<byte> DataDestination(Caller caller, int ptr, int capacity)
    {
        Span<byte> destination = GuestBytes(caller, ptr, capacity, int.MaxValue);
        return destination.Length > Limits.MaxDataReadBytes ? destination[..Limits.MaxDataReadBytes] : destination;
    }

    /// <summary>
    /// Gives back everything the guest had the host hold: its input capture first, because a mod that has
    /// stopped must not keep the player's keys. Safe to call more than once.
    /// </summary>
    private void ReleaseHostResources()
    {
        if (_capture != ModInputCapture.None)
        {
            _capture = ModInputCapture.None;
            _host.SetInputCapture(0);
        }
        BindViewmodelScreen(0, 0);
        foreach (int id in _textureBytes.Keys) _host.DestroyDynamicTexture(id);
        _textureBytes.Clear();
    }

    private void Instantiate()
    {
        _store.SetLimits(Limits.MaxMemoryBytes, Limits.MaxTableElements, instances: 1, tables: 4, memories: 1);
        _store.SetEpochDeadline(Ticks(Limits.InitBudgetMs));

        Instance instance;
        try { instance = _linker.Instantiate(_store, _module); }
        catch (WasmtimeException e) { throw new ModLoadException($"module failed to instantiate: {FirstLine(e.Message)}", e); }

        _memory = instance.GetMemory(ModAbi.ExportMemory) ?? throw new ModLoadException("memory export disappeared at instantiation");
        _frame = instance.GetAction<float>(ModAbi.ExportFrame) ?? throw new ModLoadException($"'{ModAbi.ExportFrame}' is not callable");
        _initialize = instance.GetAction(ModAbi.ExportInitialize);
        _init = instance.GetAction(ModAbi.ExportInit);
        _shutdown = instance.GetAction(ModAbi.ExportShutdown);
        _event = instance.GetAction<int, int, int>(ModAbi.ExportEvent);
        _alloc = instance.GetFunction<int, int>(ModAbi.ExportAlloc);
    }

    private bool Call(int budgetMs, string what, Action invoke) =>
        Call(budgetMs, what, invoke, static action => { action(); return 0; }, out _);

    // Pass arguments by value so mod_alloc, mod_event and mod_frame need no closures.
    private bool Call<T>(int budgetMs, string what, T args, Func<T, int> invoke, out int result)
    {
        result = 0;
        if (_disposed || State == ModSandboxState.Disabled) return false;
        if (_inGuest) throw new InvalidOperationException("the sandbox was re-entered from inside a host import");

        _logLinesThisCall = _textureCreatesThisCall = _pcmPushesThisCall = 0;
        _inGuest = true;
        try
        {
            _store.SetEpochDeadline(Ticks(budgetMs));
            result = invoke(args);
            return true;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Traps arrive as TrapException; an exception thrown by one of our own imports comes back
            // wrapped by the binding. Either way the guest is finished: its memory may be half-written
            // and nothing about its state can be trusted after an aborted call.
            Disable($"{what}: {Describe(e)}");
            return false;
        }
        finally
        {
            _inGuest = false;
        }
    }

    private static ulong Ticks(int budgetMs) => (ulong)((budgetMs + EpochTickMs - 1) / EpochTickMs) + 1;

    private void Disable(string reason)
    {
        if (State == ModSandboxState.Disabled) return;
        State = ModSandboxState.Disabled;
        DisabledReason = reason;
        ReleaseHostResources();
    }

    private static string Describe(Exception e)
    {
        for (Exception? inner = e; inner is not null; inner = inner.InnerException)
            if (inner is ModViolationException violation) return $"ABI violation ({violation.Message})";

        return e is TrapException trap
            ? trap.Type switch
            {
                TrapCode.Interrupt => "exceeded its time budget",
                TrapCode.StackOverflow => "stack overflow",
                TrapCode.MemoryOutOfBounds => "out-of-bounds memory access",
                TrapCode.Unreachable => "guest aborted (unreachable)",
                _ => $"trap ({trap.Type}): {FirstLine(trap.Message)}",
            }
            : FirstLine(e.Message);
    }

    // ---- guest memory access: every pointer a guest supplies goes through one of these two ----------

    /// <summary>
    /// The guest's bytes at [<paramref name="ptr"/>, ptr+len), or a violation. The memory is looked up
    /// on every call because it can grow, and so move, between any two host calls.
    /// </summary>
    internal Span<byte> GuestBytes(Caller caller, int ptr, int len, int maxLength)
    {
        Memory memory = caller.GetMemory(ModAbi.ExportMemory) ?? throw new ModViolationException("no memory export");
        if (ptr < 0 || len < 0) throw new ModViolationException("negative pointer or length");
        if (len > maxLength) throw new ModViolationException($"length {len} exceeds the {maxLength}-byte limit");
        if ((long)ptr + len > memory.GetLength()) throw new ModViolationException("pointer range is outside guest memory");
        return len == 0 ? Span<byte>.Empty : memory.GetSpan(ptr, len);
    }

    internal string GuestString(Caller caller, int ptr, int len) =>
        // Invalid UTF-8 decodes to U+FFFD rather than throwing: bad text is the guest's own problem.
        Encoding.UTF8.GetString(GuestBytes(caller, ptr, len, Limits.MaxStringBytes));

    internal void LogFromGuest(ModLogLevel level, string message)
    {
        if (_logLinesThisCall++ >= Limits.MaxLogLinesPerCall) return;
        _host.Log(level, message);
    }

    internal double HostTime => _host.Time;

    private static string Signature(IReadOnlyList<ValueKind> parameters, IReadOnlyList<ValueKind> results)
    {
        StringBuilder text = new("(");
        for (int i = 0; i < parameters.Count; i++) text.Append(i == 0 ? "" : ",").Append(Short(parameters[i]));
        text.Append(')');
        if (results.Count > 0)
        {
            text.Append("->");
            for (int i = 0; i < results.Count; i++) text.Append(i == 0 ? "" : ",").Append(Short(results[i]));
        }
        return text.ToString();

        static string Short(ValueKind kind) => kind switch
        {
            ValueKind.Int32 => "i32",
            ValueKind.Int64 => "i64",
            ValueKind.Float32 => "f32",
            ValueKind.Float64 => "f64",
            _ => kind.ToString().ToLowerInvariant(),
        };
    }

    private static string FirstLine(string message)
    {
        int end = message.IndexOf('\n');
        return (end < 0 ? message : message[..end]).Trim();
    }
}
