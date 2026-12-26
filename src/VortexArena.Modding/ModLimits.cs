namespace VortexArena.Modding;

/// <summary>
/// The resource budget one guest runs under. A server's manifest may ask for less than the client's
/// ceiling but never more: <see cref="ClampTo"/> is applied to whatever the manifest carries.
/// </summary>
public sealed record ModLimits
{
    /// <summary>Largest linear memory the guest may grow to. A <c>memory.grow</c> past it fails inside the guest.</summary>
    /// <remarks>
    /// 128 MiB because of C#: the .NET runtime inside a NativeAOT-LLVM guest grows its memory to about
    /// 50 MiB while starting up, before the mod has allocated anything (measured with the hello-hud
    /// template). A Rust guest of the same mod needs a fraction of a megabyte.
    /// </remarks>
    public long MaxMemoryBytes { get; init; } = 128L * 1024 * 1024;

    /// <summary>Largest module accepted for compilation, before any of it is parsed.</summary>
    public long MaxModuleBytes { get; init; } = 16L * 1024 * 1024;

    /// <summary>
    /// Wall-clock budget for one per-frame call. Enforced by Wasmtime's epoch interruption, which the
    /// guest cannot evade, at the resolution of <see cref="WasmModSandbox.EpochTickMs"/>.
    /// </summary>
    public int FrameBudgetMs { get; init; } = 8;

    /// <summary>Budget for the one-off calls (<c>_initialize</c>, <c>mod_init</c>, <c>mod_shutdown</c>). A C# guest
    /// starts a garbage-collected runtime in here, so it is far larger than the frame budget.</summary>
    public int InitBudgetMs { get; init; } = 2000;

    /// <summary>Guest call-stack ceiling. Runaway recursion traps here rather than reaching the host's stack.</summary>
    public int MaxStackBytes { get; init; } = 1024 * 1024;

    /// <summary>Largest command buffer accepted from one <c>commands</c> call.</summary>
    public int MaxCommandBytes { get; init; } = 1024 * 1024;

    /// <summary>Largest single string the host will read out of guest memory (log line, cvar name, asset path).</summary>
    public int MaxStringBytes { get; init; } = 4096;

    /// <summary>Log lines accepted per call into the guest; the rest are dropped, so a guest cannot flood the console.</summary>
    public int MaxLogLinesPerCall { get; init; } = 32;

    public uint MaxTableElements { get; init; } = 100_000;

    /// <summary>Dynamic textures (<c>texture_create</c>) one guest may hold at a time.</summary>
    public int MaxDynamicTextures { get; init; } = 16;

    /// <summary>Largest width or height of a dynamic texture, in pixels.</summary>
    public int MaxDynamicTextureDim { get; init; } = 512;

    /// <summary>Largest dynamic texture in bytes of RGBA8, which is also the most one <c>texture_update</c> can upload.</summary>
    public int MaxDynamicTextureBytes { get; init; } = 512 * 512 * 4;

    /// <summary>
    /// Dynamic textures created per call into the guest. The live count is capped above; this stops a
    /// create-and-destroy loop from handing the renderer thousands of short-lived textures in one frame.
    /// </summary>
    public int MaxTextureCreatesPerCall { get; init; } = 16;

    /// <summary>Most bytes <c>data_read</c> or <c>data_list</c> copies into the guest in one call.</summary>
    public int MaxDataReadBytes { get; init; } = 4 * 1024 * 1024;

    /// <summary>Largest <c>audio_pcm_push</c>: 16,384 mono samples.</summary>
    public int MaxPcmPushBytes { get; init; } = 32768;

    /// <summary><c>audio_pcm_push</c> calls accepted per call into the guest; the rest are dropped.</summary>
    public int MaxPcmPushesPerCall { get; init; } = 8;

    public static ModLimits Default { get; } = new();

    /// <summary>Returns these limits with every field lowered to <paramref name="ceiling"/> where it exceeds it.</summary>
    public ModLimits ClampTo(ModLimits ceiling) => this with
    {
        MaxMemoryBytes = Math.Clamp(MaxMemoryBytes, ModAbi.PageSize, ceiling.MaxMemoryBytes),
        MaxModuleBytes = Math.Clamp(MaxModuleBytes, 1, ceiling.MaxModuleBytes),
        FrameBudgetMs = Math.Clamp(FrameBudgetMs, 1, ceiling.FrameBudgetMs),
        InitBudgetMs = Math.Clamp(InitBudgetMs, 1, ceiling.InitBudgetMs),
        MaxStackBytes = Math.Clamp(MaxStackBytes, 64 * 1024, ceiling.MaxStackBytes),
        MaxCommandBytes = Math.Clamp(MaxCommandBytes, 0, ceiling.MaxCommandBytes),
        MaxStringBytes = Math.Clamp(MaxStringBytes, 0, ceiling.MaxStringBytes),
        MaxLogLinesPerCall = Math.Clamp(MaxLogLinesPerCall, 0, ceiling.MaxLogLinesPerCall),
        MaxTableElements = Math.Min(MaxTableElements, ceiling.MaxTableElements),
        MaxDynamicTextures = Math.Clamp(MaxDynamicTextures, 0, ceiling.MaxDynamicTextures),
        MaxDynamicTextureDim = Math.Clamp(MaxDynamicTextureDim, 0, ceiling.MaxDynamicTextureDim),
        MaxDynamicTextureBytes = Math.Clamp(MaxDynamicTextureBytes, 0, ceiling.MaxDynamicTextureBytes),
        MaxTextureCreatesPerCall = Math.Clamp(MaxTextureCreatesPerCall, 0, ceiling.MaxTextureCreatesPerCall),
        MaxDataReadBytes = Math.Clamp(MaxDataReadBytes, 0, ceiling.MaxDataReadBytes),
        MaxPcmPushBytes = Math.Clamp(MaxPcmPushBytes, 0, ceiling.MaxPcmPushBytes),
        MaxPcmPushesPerCall = Math.Clamp(MaxPcmPushesPerCall, 0, ceiling.MaxPcmPushesPerCall),
    };
}
