using System.Security.Cryptography;
using VortexArena.Formats.Vfs;

namespace VortexArena.Modding;

/// <summary>
/// One connection's worth of server-offered mod on the client: the offer protocol
/// (<see cref="ModOfferClient"/>) joined to the sandbox (<see cref="WasmModSandbox"/>). It is what turns
/// "the files are verified" into "the mod is running", and what stops the mod again - on a fault, a
/// budget overrun, a level change, a withdrawn offer, <c>cl_allow_mods 0</c>, or the end of the
/// connection.
///
/// The host (game/modding) owns the pixels and the socket and nothing else: it passes frames in, sends
/// frames out, shows <see cref="ModOfferClient.PendingConsent"/> to the player, and calls
/// <see cref="Update"/> and <see cref="Frame"/> once a rendered frame. It supplies the
/// <see cref="IModHost"/> the guest draws through; this class wraps it so that the two things a
/// manifest must declare before a mod can do them - talk to the server, play sounds - are refused
/// when it did not.
///
/// Nothing here throws at the caller for anything a server or a guest did.
/// </summary>
public sealed class ModClientSession : IDisposable
{
    /// <summary>Server messages handed to the mod per rendered frame. Each one is a guest call with its own frame budget.</summary>
    public const int MaxEventsPerFrame = 4;

    private readonly IModHost _host;
    private readonly Action<string> _log;
    private readonly GatedHost _gate;
    private ModLoadPlan? _loadedPlan;
    private ModLoadPlan? _packsPlan;    // whose packs are mounted; set before _loadedPlan, while the module starts
    private PendingLoad? _pending;
    private double _now;

    public ModClientSession(ModClientOptions options, ModCache cache, ModConsentStore consent, IModHost host, Action<string>? log = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _log = log ?? (_ => { });
        Offer = new ModOfferClient(options, cache, consent);
        Cache = cache;
        _gate = new GatedHost(this);
    }

    public ModOfferClient Offer { get; }
    public ModCache Cache { get; }
    /// <summary>The running mod, or null. Null too for an assets-only mod, which has no code.</summary>
    public WasmModSandbox? Sandbox { get; private set; }
    /// <summary>The plan whose module (and packs) the host currently has in use, or null.</summary>
    public ModLoadPlan? LoadedPlan => _loadedPlan;

    /// <summary>
    /// The files of the mod's own asset packs, or null when no mod is in use or it has no packs. Set before
    /// the guest's <c>mod_init</c> runs, so the host can already answer asset look-ups from it, and gone when
    /// the mod stops for any reason.
    /// </summary>
    public ModPackScope? MountedPacks { get; private set; }

    /// <summary>
    /// Cache paths in mount order, for diagnostics. Mount the verified files via <see cref="ModPackScope.MountOverlay"/>.
    /// </summary>
    public IReadOnlyList<string> MountedPackPaths { get; private set; } = Array.Empty<string>();

    /// <summary>What a mod's packs may contain. The client's own ceiling; a manifest cannot change it.</summary>
    public ModPackLimits PackLimits { get; init; } = ModPackLimits.Default;

    /// <summary>Where compiled modules are kept between sessions, or null to compile every time.</summary>
    public ModCompileCache? CompileCache { get; init; }

    /// <summary>
    /// True to check the asset packs and read, re-hash and compile a verified module on a worker thread, so the thread that calls
    /// <see cref="Update"/> (the game's main thread) does not stall for the compiler. The mod then starts
    /// a few calls to <see cref="Update"/> later instead of inside the one that finished the download;
    /// until then <see cref="IsPreparing"/> is true and the offer stays in
    /// <see cref="ModClientState.ReadyToLoad"/>. Instantiating the module and running its start-up still
    /// happen on the calling thread, because they call into the host. False - the default - does it all
    /// inline, as before.
    /// </summary>
    public bool CompileOffThread { get; init; }

    /// <summary>
    /// [T75] The camera / replay-control policy for this session's mod, or null when the host offers neither (every
    /// such request is then refused by <see cref="IModHost"/>'s defaults). The session brackets each mod frame with
    /// it, delivers its client events, and detaches it whenever the mod stops - for every reason, faults included -
    /// so a mod's hold on the camera or the playhead never outlives the mod.
    /// </summary>
    public ModPresentationControl? Presentation { get; init; }

    /// <summary>True while a worker thread is checking the packs or compiling the module of the current offer.</summary>
    public bool IsPreparing => _pending is not null;

    /// <summary>How long the last module took to compile (or to read back from the compile cache), in milliseconds.</summary>
    public double LastCompileMs { get; private set; }
    /// <summary>True when the last module's machine code came from the compile cache.</summary>
    public bool LastCompileFromCache { get; private set; }
    /// <summary>How long the last module took to instantiate and start on the calling thread, in milliseconds.</summary>
    public double LastStartMs { get; private set; }

    /// <summary>
    /// Raised when <see cref="MountedPacks"/> has just been set, before any of the mod's code runs. A host
    /// that also mounts the packs elsewhere does it here. If it throws a <see cref="ModPackException"/>, the
    /// mod is not started. Not raised for a mod without packs.
    /// </summary>
    public event Action<ModLoadPlan>? PacksMounted;
    /// <summary>Raised once for every <see cref="PacksMounted"/>, also when the mod then failed to start. No mod code runs after it.</summary>
    public event Action<ModLoadPlan>? PacksUnmounted;

    /// <summary>Before mounting or running any guest code, including the module start function.</summary>
    public event Action? Starting;

    /// <summary>Raised after a plan's module started (or, for an assets-only mod, was accepted).</summary>
    public event Action<ModLoadPlan>? Loaded;
    /// <summary>Raised on unload or a failed load attempt. The host clears what it drew.</summary>
    public event Action<ModLoadPlan>? Unloaded;

    public void HandleFrame(ReadOnlySpan<byte> frame, double now)
    {
        _now = now;
        Offer.HandleFrame(frame, now);
        Reconcile();
    }

    public bool TryDequeueOutbound(out byte[] frame) => Offer.TryDequeueOutbound(out frame);

    /// <summary>Timeouts, and loading a mod whose files have just been verified. Call once a frame, before <see cref="Frame"/>.</summary>
    public void Update(double now)
    {
        _now = now;
        Offer.Update(now);
        Reconcile();
    }

    private bool _presentationBegun;

    /// <summary>
    /// [T75] Opens the presentation frame (gate check + trigger poll) before client-side events are delivered via
    /// <see cref="DeliverClientEvent"/>, so camera poses requested in those handlers survive to <see cref="Frame"/>'s
    /// <see cref="ModPresentationControl.EndFrame"/>. Calling <see cref="Frame"/> without this still opens it once.
    /// </summary>
    public void BeginPresentationFrame()
    {
        if (Sandbox is null || Offer.State != ModClientState.Active) return;
        Presentation?.BeginFrame();
        _presentationBegun = true;
    }

    /// <summary>
    /// Runs one frame of the mod: pending server messages first, then <c>mod_frame</c>. Returns false
    /// when no mod code ran. A mod that faults here is unloaded and the server is told.
    /// </summary>
    public bool Frame(float deltaSeconds, double now)
    {
        _now = now;
        Reconcile();
        bool presentationBegun = _presentationBegun;
        _presentationBegun = false;
        if (Sandbox is null || Offer.State != ModClientState.Active) return false;

        if (Presentation is { } presentation && !presentationBegun)
            presentation.BeginFrame();

        for (int i = 0; i < MaxEventsPerFrame && Offer.TryDequeueEvent(out int id, out byte[] payload); i++)
        {
            // False without being disabled only means the mod exports no mod_event: the message is dropped.
            if (!Sandbox.Event(id, payload) && Sandbox.State == ModSandboxState.Disabled) break;
        }
        if (Presentation is { } presentationForTriggers)
        {
            // [T75] Client events (replay triggers) need no "net" capability: they come from this client, not a server.
            for (int i = 0; i < MaxEventsPerFrame && Sandbox.State == ModSandboxState.Running
                            && presentationForTriggers.TryDequeueEvent(out int id, out byte[] payload); i++)
                Sandbox.DeliverClientEvent(id, payload);
        }
        if (Sandbox.State == ModSandboxState.Running) Sandbox.Frame(deltaSeconds);
        if (Sandbox.State == ModSandboxState.Running) Presentation?.EndFrame();

        if (Sandbox.State == ModSandboxState.Disabled)
        {
            string reason = Sandbox.DisabledReason ?? "disabled";
            _log($"mod '{Sandbox.Name}' disabled: {reason}");
            Offer.ReportFailure(ModDeclineReason.Faulted, reason);
            Reconcile();
            return false;
        }
        return true;
    }

    /// <summary>
    /// Gives the running mod one of the client's own events (<see cref="WasmModSandbox.DeliverClientEvent"/>);
    /// call it before <see cref="Frame"/>. Returns false when it was dropped. A mod that faults on one is
    /// unloaded, and the server told, by the next <see cref="Frame"/>.
    /// </summary>
    public bool DeliverClientEvent(int eventId, ReadOnlySpan<byte> payload) =>
        Offer.State == ModClientState.Active && Sandbox is { } sandbox && sandbox.DeliverClientEvent(eventId, payload);

    public void ResolveConsent(ModConsentDecision decision)
    {
        Offer.ResolveConsent(decision, _now);
        Reconcile();
    }

    public void Cancel()
    {
        Offer.Cancel();
        Reconcile();
    }

    /// <summary>Stops the server's mod for the rest of this connection (the player's <c>mod_unload</c>).</summary>
    public void StopForConnection()
    {
        Offer.StopForConnection();
        Reconcile();
    }

    /// <summary>Follows <c>cl_allow_mods</c>. Switching it off stops a running mod at once.</summary>
    public void SetAllowMods(bool allow)
    {
        Offer.AllowMods = allow;
        Reconcile();
    }

    /// <summary>The level changed: stop the mod. The server offers again and a fresh instance starts.</summary>
    public void LevelChanged()
    {
        Offer.LevelChanged();
        Reconcile();
    }

    public void Disconnected()
    {
        Offer.Disconnected();
        Reconcile();
    }

    public void Dispose()
    {
        Offer.Dispose();
        AbandonPending();
        Unload();
    }

    // ------------------------------------------------------------------------------------------------

    /// <summary>Makes what is loaded match what the offer flow says should be: unload first, then load.</summary>
    private void Reconcile()
    {
        if (_loadedPlan is not null && !ReferenceEquals(_loadedPlan, Offer.Plan)) Unload();
        // A compile that was started for an offer which has since been replaced, declined or withdrawn.
        if (_pending is not null && !ReferenceEquals(_pending.Plan, Offer.Plan)) AbandonPending();
        if (_loadedPlan is not null || Offer.State != ModClientState.ReadyToLoad || Offer.Plan is not { } plan) return;

        if (_pending is { } pending)
        {
            if (!pending.Work.IsCompleted) return;
            _pending = null;
            Finish(plan, pending.Work.Result);
        }
        else if (CompileOffThread && (plan.ModulePath is not null || plan.Packs.Count > 0))
        {
            ModCompileCache? compileCache = CompileCache;
            ModPackLimits packLimits = PackLimits;
            _pending = new PendingLoad(plan, Task.Run(() => Prepare(plan, packLimits, compileCache)));
        }
        else
        {
            Finish(plan, Prepare(plan, PackLimits, CompileCache));
        }
    }

    private sealed record PendingLoad(ModLoadPlan Plan, Task<Prepared> Work);

    /// <summary>
    /// What the slow half of loading produced: the opened packs and a compiled module, either of which a mod
    /// may lack, or a reason it failed and the cached files that turned out to be damaged.
    /// </summary>
    private sealed record Prepared(ModPackScope? Packs, ModCompiledModule? Module, string? Error = null, params ModArtifact[] Damaged) : IDisposable
    {
        public void Dispose()
        {
            Module?.Dispose();
            Packs?.Dispose();
        }
    }

    /// <summary>
    /// Opens and checks the plan's asset packs, then reads its module back from the download cache, hashes it
    /// again and compiles it. Touches nothing but the two caches and its arguments, and never throws, so it
    /// can run on any thread.
    /// </summary>
    private static Prepared Prepare(ModLoadPlan plan, ModPackLimits packLimits, ModCompileCache? compileCache)
    {
        ModPackScope? packs = null;
        ModArtifact? damaged = null;
        try
        {
            if (plan.Packs.Count > 0)
                packs = ModPackScope.Open(plan.Packs.Select(p => p.Path).ToArray(), packLimits, (index, stream) =>
                {
                    ModArtifact artifact = plan.Packs[index].Artifact;
                    if (stream.Length == artifact.SizeBytes && Convert.ToHexStringLower(SHA256.HashData(stream)) == artifact.Sha256)
                        return true;
                    damaged = artifact;
                    return false;
                });
            if (plan.ModulePath is null) return new Prepared(packs, null);
            if (TryReadVerified(plan.ModulePath, plan.Manifest.ClientModule!, out byte[] module))
                return new Prepared(packs, WasmModSandbox.Compile(plan.Manifest.ModId, module, plan.Limits, compileCache));
            packs?.Dispose();
            return new Prepared(null, null, "the cached module no longer matches its SHA-256", plan.Manifest.ClientModule!);
        }
        catch (ModPackException e)
        {
            packs?.Dispose();
            if (damaged is not null)
                return new Prepared(null, null, $"asset pack '{damaged.Name}' no longer matches its SHA-256", damaged);
            return new Prepared(null, null, PackError(plan, e));
        }
        catch (ModLoadException e)
        {
            packs?.Dispose();
            return new Prepared(null, null, e.Message);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            packs?.Dispose();
            return new Prepared(null, null, "the mod's files could not be prepared");
        }
    }

    private static string PackError(ModLoadPlan plan, ModPackException e)
    {
        string? name = plan.Packs.FirstOrDefault(p => p.Path == e.PackPath).Artifact?.Name;
        return name is null ? $"asset packs refused: {e.Message}" : $"asset pack '{name}' refused: {e.Message}";
    }

    /// <summary>The fast half, on the caller's thread: bind the host, instantiate, run the guest's start-up.</summary>
    private void Finish(ModLoadPlan plan, Prepared prepared)
    {
        string name = plan.Manifest.ModId;
        // The cache held the right bytes when they were stored; if it does not now, someone else changed
        // the file. Drop it so the next offer downloads it again.
        foreach (ModArtifact damaged in prepared.Damaged) Cache.Remove(damaged);
        if (prepared.Error is { } error)
        {
            Fail(ModDeclineReason.LoadFailed, error);
            return;
        }

        Starting?.Invoke();
        if (prepared.Packs is { } packs)
        {
            MountedPacks = packs;
            MountedPackPaths = plan.Packs.Select(p => p.Path).ToArray();
            _packsPlan = plan;
            _log($"mod '{name}': {packs.MountedPackCount} asset pack(s) mounted, {packs.EntryCount} files, {packs.TotalUncompressedBytes / 1024} KiB uncompressed");
            try { PacksMounted?.Invoke(plan); }
            catch (ModPackException e)
            {
                prepared.Module?.Dispose();
                Fail(ModDeclineReason.LoadFailed, PackError(plan, e));
                return;
            }
        }

        WasmModSandbox? sandbox = null;
        if (plan.ModulePath is not null)
        {
            ModCompiledModule compiled = prepared.Module!;
            LastCompileMs = compiled.Milliseconds;
            LastCompileFromCache = compiled.FromCache;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            try { sandbox = WasmModSandbox.Load(compiled, _gate); }
            catch (ModLoadException e)
            {
                Fail(ModDeclineReason.LoadFailed, e.Message);
                return;
            }
            if (!sandbox.Init())
            {
                string reason = sandbox.DisabledReason ?? "failed to start";
                sandbox.Dispose();
                Fail(ModDeclineReason.LoadFailed, reason);
                return;
            }
            LastStartMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        Sandbox = sandbox;
        _loadedPlan = plan;
        Offer.ReportLoaded();
        _log(sandbox is null
            ? $"mod '{name}' {plan.Manifest.ModVersion} running"
            : $"mod '{name}' {plan.Manifest.ModVersion} running ({(LastCompileFromCache ? "machine code from the compile cache" : "compiled")} in {LastCompileMs:0} ms{(CompileOffThread ? " off the main thread" : "")}, started in {LastStartMs:0} ms)");
        Loaded?.Invoke(plan);

        void Fail(ModDeclineReason reason, string text)
        {
            // Both the module's start function and mod_init can take the camera before there is a loaded
            // plan for Reconcile to unload. A compile failure, by contrast, has run no guest code.
            if (prepared.Module is not null) Presentation?.Detach();
            UnmountPacks();
            Unloaded?.Invoke(plan);
            _log($"mod '{name}' not started: {text}");
            Offer.ReportFailure(reason, text);
        }
    }

    /// <summary>Lets go of a compile nobody is waiting for any more; its result is disposed when it arrives.</summary>
    private void AbandonPending()
    {
        if (_pending is not { } pending) return;
        _pending = null;
        pending.Work.ContinueWith(static done => done.Result.Dispose(), TaskScheduler.Default);
    }

    private void Unload()
    {
        ModLoadPlan? plan = _loadedPlan;
        WasmModSandbox? sandbox = Sandbox;
        _loadedPlan = null;
        Sandbox = null;
        _presentationBegun = false;
        if (sandbox is not null)
        {
            sandbox.Shutdown();
            sandbox.Dispose();
        }
        // [T75] After mod_shutdown, which may still have asked for the camera: whatever it holds goes back now.
        Presentation?.Detach();
        UnmountPacks();
        if (plan is not null) Unloaded?.Invoke(plan);
    }

    private void UnmountPacks()
    {
        if (_packsPlan is not { } plan) return;
        ModPackScope? packs = MountedPacks;
        _packsPlan = null;
        MountedPacks = null;
        MountedPackPaths = Array.Empty<string>();
        try { PacksUnmounted?.Invoke(plan); }
        finally { packs?.Dispose(); }
    }

    /// <summary>
    /// Reads a cached file back, refusing one that is not exactly the size the manifest declared, and
    /// hashes it again. Bounded by the artifact's size, which the manifest parser already capped.
    /// </summary>
    private static bool TryReadVerified(string path, ModArtifact artifact, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        try
        {
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != artifact.SizeBytes || artifact.SizeBytes > int.MaxValue) return false;
            byte[] buffer = new byte[(int)artifact.SizeBytes];
            stream.ReadExactly(buffer);
            if (Convert.ToHexString(SHA256.HashData(buffer)).ToLowerInvariant() != artifact.Sha256) return false;
            bytes = buffer;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The <see cref="IModHost"/> the guest actually gets. Everything is passed straight to the real
    /// host except the two things a manifest has to declare first: messages to the server, which go
    /// through the offer flow's size and rate limits and are refused without the "net" capability, and
    /// sounds, which are dropped without the "sound" capability. It adds no capability; it can only
    /// remove one.
    /// </summary>
    private sealed class GatedHost : IModHost
    {
        private readonly ModClientSession _session;
        public GatedHost(ModClientSession session) => _session = session;

        private IModHost Host => _session._host;
        private ModManifest? Manifest => _session.Offer.Manifest;

        public bool SendToServer(ReadOnlySpan<byte> payload) => _session.Offer.TrySendToServer(payload, _session._now);

        public void PlaySound(int assetId, int channel, float volume, float pitch)
        {
            if (Manifest is { } manifest && manifest.HasCapability(ModCapabilities.Sound)) Host.PlaySound(assetId, channel, volume, pitch);
        }

        public int CreateDynamicTexture(int width, int height) => Host.CreateDynamicTexture(width, height);
        public bool UpdateDynamicTexture(int id, ReadOnlySpan<byte> pixels) => Host.UpdateDynamicTexture(id, pixels);
        public void DestroyDynamicTexture(int id) => Host.DestroyDynamicTexture(id);
        public void BindViewmodelScreenTexture(int id, int slot) => Host.BindViewmodelScreenTexture(id, slot);
        public void SetInputCapture(int flags) => Host.SetInputCapture(flags);
        public bool PushAudioPcm(int channel, int rate, ReadOnlySpan<byte> pcm) =>
            Manifest?.HasCapability(ModCapabilities.Sound) == true && Host.PushAudioPcm(channel, rate, pcm);
        public void DrawDynamicTex(int id, float x, float y, float w, float h, uint rgba) =>
            Host.DrawDynamicTex(id, x, y, w, h, rgba);
        public void DrawSubPic(int id, float x, float y, float w, float h, float u0, float v0, float u1, float v1, uint rgba) =>
            Host.DrawSubPic(id, x, y, w, h, u0, v0, u1, v1, rgba);
        public void DrawLine(float x0, float y0, float x1, float y1, float thickness, uint rgba) =>
            Host.DrawLine(x0, y0, x1, y1, thickness, rgba);

        public int ReadModData(string path, Span<byte> destination)
        {
            if (_session.MountedPacks is not { } packs) return -1;
            return packs.TryReadInto(path, destination, out int size) ? size : -1;
        }

        public int ListModData(string prefix, Span<byte> destination)
        {
            if (prefix.Length != 0 && !AssetPaths.IsSafePath(prefix.Replace('\\', '/'))) return -1;
            if (_session.MountedPacks is not { } packs) return 0;
            return ModPackScope.CopyListing(packs.ListFiles(prefix), destination);
        }

        public void Log(ModLogLevel level, string message) => Host.Log(level, message);
        public int ReadState(ModStateKind kind, int index, Span<byte> destination) => kind switch
        {
            ModStateKind.Camera when !Has(ModCapabilities.Camera) => -1,
            ModStateKind.Replay when !Has(ModCapabilities.ReplayControl) => -1,
            _ => Host.ReadState(kind, index, destination),
        };

        // [T75] Camera and replay control: refused (0) unless the manifest declared the capability. The player was
        // shown that capability in the consent prompt; an undeclared one is simply absent.
        private bool Has(string capability) => Manifest is { } manifest && manifest.HasCapability(capability);
        public int CameraRequestDirector(string name) => Has(ModCapabilities.Camera) ? Host.CameraRequestDirector(name) : 0;
        public int CameraSetPose(in ModCameraPose pose, int blendMs) => Has(ModCapabilities.Camera) ? Host.CameraSetPose(pose, blendMs) : 0;
        public int CameraRelease() => Has(ModCapabilities.Camera) ? Host.CameraRelease() : 0;
        public int ReplaySeek(double seconds) => Has(ModCapabilities.ReplayControl) ? Host.ReplaySeek(seconds) : 0;
        public int ReplaySetSpeed(float speed) => Has(ModCapabilities.ReplayControl) ? Host.ReplaySetSpeed(speed) : 0;
        public int ReplaySetPaused(bool paused) => Has(ModCapabilities.ReplayControl) ? Host.ReplaySetPaused(paused) : 0;
        public int ReplayStep(int ticks) => Has(ModCapabilities.ReplayControl) ? Host.ReplayStep(ticks) : 0;
        public int ReplayAt(double seconds, int tag) => Has(ModCapabilities.ReplayControl) ? Host.ReplayAt(seconds, tag) : 0;
        public int ReplayAtClear() => Has(ModCapabilities.ReplayControl) ? Host.ReplayAtClear() : 0;
        public int EntityCount => Host.EntityCount;
        public bool TryGetCvar(string name, out string value) => Host.TryGetCvar(name, out value);
        public int ResolveAsset(ModAssetKind kind, string path) =>
            kind == ModAssetKind.Sound && Manifest is { } manifest && !manifest.HasCapability(ModCapabilities.Sound) ? 0 : Host.ResolveAsset(kind, path);
        public float MeasureText(int fontId, float size, string text) => Host.MeasureText(fontId, size, text);
        public double Time => Host.Time;
        public void DrawRect(float x, float y, float width, float height, uint rgba) => Host.DrawRect(x, y, width, height, rgba);
        public void DrawPic(int assetId, float x, float y, float width, float height, uint rgba) => Host.DrawPic(assetId, x, y, width, height, rgba);
        public void DrawText(int fontId, float x, float y, float size, uint rgba, ReadOnlySpan<byte> utf8) => Host.DrawText(fontId, x, y, size, rgba, utf8);
        public void SetClip(float x, float y, float width, float height) => Host.SetClip(x, y, width, height);
        public void ResetClip() => Host.ResetClip();
    }
}
