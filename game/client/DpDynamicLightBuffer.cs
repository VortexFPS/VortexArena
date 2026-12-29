using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Godot;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Materials;

namespace VortexArena.Game.Client;

/// <summary>
/// Packs active non-shadow-casting dynamic lights into a tiny global 32×3 RGBA32F texture
/// (<c>dp_dlight_tex</c> + <c>dp_dlight_count</c>) so world (<see cref="Loaders.LightmapShader"/>,
/// <see cref="Loaders.WorldMegaBatch"/>) and model (<see cref="Loaders.PlayerSkinShader"/>) shaders can
/// run in <c>render_mode unshaded</c> with zero Godot light-clustering overhead while preserving exact
/// DarkPlaces dynamic lighting (attenuation, normal-mapped diffuse, and gloss specular).
///
/// <para>Whenever shadow-casting lights (<c>r_shadow_realtime_dlight_shadows</c>,
/// <c>r_shadow_realtime_world_shadows</c>), model shadows (<c>r_shadows</c>), a <c>SpotLight3D</c>, or
/// the legacy linear-framebuffer mode (<c>r_darkplaces_colour 0</c>) are active, <see cref="SetUnshadedMode"/>
/// seamlessly switches all registered materials to their lit Godot <c>light()</c> shaders and restores
/// Godot's light nodes so every feature works with zero compromise.</para>
/// </summary>
public static class DpDynamicLightBuffer
{
    public const int MaxLights = 32;

    public static readonly StringName TextureUniform = "dp_dlight_tex";
    public static readonly StringName CountUniform = "dp_dlight_count";

    /// <summary>One packed dynamic light in Godot world space and DarkPlaces display colour space.</summary>
    public readonly record struct PackedLight(
        Vector3 Position,
        float Radius,
        Vector3 Color,
        float AmbientScale,
        float DiffuseScale,
        float SpecularScale);

    private readonly struct TrackedMaterial
    {
        public readonly WeakReference<ShaderMaterial> Material;
        public readonly Shader FastZeroDlight;
        public readonly Shader DlightUnshaded;
        public readonly Shader Lit;
        public readonly bool WorldCellScoped;

        public TrackedMaterial(ShaderMaterial mat, Shader fastZeroDlight, Shader dlightUnshaded, Shader lit, bool worldCellScoped)
        {
            Material = new WeakReference<ShaderMaterial>(mat);
            FastZeroDlight = fastZeroDlight;
            DlightUnshaded = dlightUnshaded;
            Lit = lit;
            WorldCellScoped = worldCellScoped;
        }
    }

    private sealed class TrackedWorldCell
    {
        public readonly WeakReference<MeshInstance3D> Node;
        public readonly Aabb Bounds;
        public readonly (int SurfaceIndex, ShaderMaterial BaseMaterial)[] Surfaces;
        public ShaderMaterial?[]? DlightOverrides;
        public bool Overridden;
        public long LastTouchedTicks;

        public TrackedWorldCell(MeshInstance3D node, Aabb bounds, (int SurfaceIndex, ShaderMaterial BaseMaterial)[] surfaces)
        {
            Node = new WeakReference<MeshInstance3D>(node);
            Bounds = bounds;
            Surfaces = surfaces;
        }
    }

    private enum Tier : byte
    {
        FastZeroDlight = 0,
        DlightUnshaded = 1,
        Lit = 2,
    }

    private static readonly object s_gate = new();
    private static readonly List<TrackedMaterial> s_tracked = new();
    private static readonly List<TrackedWorldCell> s_worldCells = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ShaderMaterial, Shader> s_dlightShaderMap = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ShaderMaterial, ShaderMaterial> s_dlightCloneCache = new();

    private static bool s_registered;
    private static bool s_unshadedMode = true;
    private static bool s_debugOverrides;
    private static bool s_dlightsActive;
    private static int s_overriddenCellCount;
    private static long s_lastNonZeroTicks;
    private static Tier s_activeTier = Tier.FastZeroDlight;
    private static Image? s_image;
    private static Image?[]? s_imageRing;
    private static int s_imageRingIdx;
    private static ImageTexture? s_texture;
    private static readonly float[] s_floats = new float[MaxLights * 3 * 4];
    private static readonly byte[] s_bytes = new byte[MaxLights * 3 * 4 * sizeof(float)];
    private static int s_lastCount = -1;
    private static ulong s_lastHash;
    private static bool? s_useTierSplit;

    /// <summary>
    /// True when Tier 0 (zero-dlight) vs Tier 1 (packed-dlight) runtime shader swapping is active.
    /// On software rasterizers (<c>llvmpipe</c>/<c>swiftshader</c>) stripping the dlight loop saves real CPU
    /// shading time; on hardware GPUs a uniform <c>dp_dlight_count > 0.5</c> branch is effectively free and
    /// staying permanently on Tier 1 eliminates every mid-match <c>mat.Shader</c> swap, per-cell material
    /// override churn, and synchronous Vulkan PSO compile hitch when the first dynamic light fires.
    /// Override via <c>r_dlight_tier_split 0/1</c>.
    /// </summary>
    private static int s_tierSplitCvarVer = int.MinValue;
    private static bool s_tierSplitCached;

    public static bool UseTierSplit
    {
        get
        {
            var cv = VortexArena.Game.Menu.MenuState.Cvars;
            int ver = cv?.ChangeVersion ?? 0;
            if (ver != 0 && ver == s_tierSplitCvarVer)
                return s_tierSplitCached;
            if (cv is not null && !string.IsNullOrWhiteSpace(cv.GetString("r_dlight_tier_split")))
            {
                bool v = cv.GetFloat("r_dlight_tier_split") != 0f;
                s_tierSplitCvarVer = ver;
                s_tierSplitCached = v;
                return v;
            }
            if (!s_useTierSplit.HasValue)
            {
                string adapter = RenderingServer.GetVideoAdapterName() ?? string.Empty;
                s_useTierSplit = adapter.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase)
                              || adapter.Contains("swiftshader", StringComparison.OrdinalIgnoreCase)
                              || adapter.Contains("softpipe", StringComparison.OrdinalIgnoreCase);
            }
            s_tierSplitCvarVer = ver;
            s_tierSplitCached = s_useTierSplit.Value;
            return s_tierSplitCached;
        }
    }

    /// <summary>True when world/model materials should use the <c>unshaded</c> + packed-light fast path.</summary>
    public static bool UnshadedActive => s_unshadedMode && DisplayFramebuffer.Active;

    /// <summary>True when materials are currently on the minimal zero-dlight specialized shader tier.</summary>
    public static bool FastTierActive => ComputeTier() == Tier.FastZeroDlight;

    /// <summary>Number of dynamic lights currently uploaded to the packed GPU buffer.</summary>
    public static int LastCount => Math.Max(0, s_lastCount);

    private static Tier ComputeTier()
    {
        if (!s_unshadedMode || !DisplayFramebuffer.Active)
            return Tier.Lit;
        if (!UseTierSplit)
            return Tier.DlightUnshaded;
        return (s_dlightsActive || s_debugOverrides) ? Tier.DlightUnshaded : Tier.FastZeroDlight;
    }

    /// <summary>Pick the active shader tier for a newly constructed material.</summary>
    public static Shader SelectShader(Shader fastZeroDlight, Shader dlightUnshaded, Shader lit, bool worldCellScoped = false)
    {
        Tier t = ComputeTier();
        if (UseTierSplit && worldCellScoped && t == Tier.DlightUnshaded && !s_debugOverrides)
            return fastZeroDlight;
        return t switch
        {
            Tier.FastZeroDlight => fastZeroDlight,
            Tier.DlightUnshaded => dlightUnshaded,
            _ => lit,
        };
    }

    /// <summary>Register the global shader parameters once before any world or model shader compiles.</summary>
    public static void EnsureRegistered()
    {
        if (s_registered)
            return;
        s_registered = true;
        s_image = Image.CreateFromData(MaxLights, 3, false, Image.Format.Rgbaf, s_bytes);
        s_imageRing = new Image[8];
        s_imageRing[0] = s_image;
        for (int i = 1; i < s_imageRing.Length; i++)
            s_imageRing[i] = Image.CreateFromData(MaxLights, 3, false, Image.Format.Rgbaf, s_bytes);
        s_imageRingIdx = 0;
        s_texture = ImageTexture.CreateFromImage(s_image);
        RenderingServer.GlobalShaderParameterAdd(
            TextureUniform, RenderingServer.GlobalShaderParameterType.Sampler2D, s_texture);
        RenderingServer.GlobalShaderParameterAdd(
            CountUniform, RenderingServer.GlobalShaderParameterType.Float, 0.0f);
    }

    /// <summary>Track a material that has paired unshaded and lit shader variants so mode switches update it live.</summary>
    public static void Register(ShaderMaterial material, Shader unshaded, Shader lit)
        => Register(material, unshaded, unshaded, lit);

    /// <summary>Track a material with 3-tier shaders: minimal zero-dlight, unshaded with packed dlights, and lit.
    /// When <paramref name="worldCellScoped"/> is true, dynamic lights keep the shared material on Tier 0 and only
    /// apply a Tier 1 surface override on the individual PVS world cells overlapping a live light sphere.</summary>
    public static void Register(ShaderMaterial material, Shader fastZeroDlight, Shader dlightUnshaded, Shader lit, bool worldCellScoped = false)
    {
        if (material is null) return;
        lock (s_gate)
        {
            if (s_tracked.Count > 512 && (s_tracked.Count & 63) == 0)
                PruneLocked();
            s_tracked.Add(new TrackedMaterial(material, fastZeroDlight, dlightUnshaded, lit, worldCellScoped));
            s_dlightShaderMap.AddOrUpdate(material, dlightUnshaded);
            s_dlightCloneCache.Remove(material);
        }
    }

    /// <summary>Update the paired unshaded/lit shaders for an already-tracked material (e.g. polygon offset).</summary>
    public static void Replace(ShaderMaterial material, Shader unshaded, Shader lit)
        => Replace(material, unshaded, unshaded, lit);

    /// <summary>Update the 3-tier shaders for an already-tracked material.</summary>
    public static void Replace(ShaderMaterial material, Shader fastZeroDlight, Shader dlightUnshaded, Shader lit, bool? worldCellScoped = null)
    {
        if (material is null) return;
        lock (s_gate)
        {
            s_dlightShaderMap.AddOrUpdate(material, dlightUnshaded);
            s_dlightCloneCache.Remove(material);
            for (int i = s_tracked.Count - 1; i >= 0; i--)
            {
                if (s_tracked[i].Material.TryGetTarget(out ShaderMaterial? mat) && ReferenceEquals(mat, material))
                {
                    bool scoped = worldCellScoped ?? s_tracked[i].WorldCellScoped;
                    s_tracked[i] = new TrackedMaterial(material, fastZeroDlight, dlightUnshaded, lit, scoped);
                    return;
                }
            }
            s_tracked.Add(new TrackedMaterial(material, fastZeroDlight, dlightUnshaded, lit, worldCellScoped ?? false));
        }
    }

    /// <summary>Register a static PVS world cell so dynamic lights only upgrade surfaces of cells whose AABB
    /// actually intersects an active light sphere, leaving the rest of the world on Tier 0.</summary>
    public static void RegisterWorldCell(MeshInstance3D cellNode, Aabb bounds, (int SurfaceIndex, ShaderMaterial BaseMaterial)[] surfaces)
    {
        if (cellNode is null || surfaces.Length == 0)
            return;
        lock (s_gate)
        {
            for (int i = s_worldCells.Count - 1; i >= 0; i--)
            {
                if (!s_worldCells[i].Node.TryGetTarget(out MeshInstance3D? existing)
                    || !GodotObject.IsInstanceValid(existing)
                    || existing.IsQueuedForDeletion())
                {
                    if (s_worldCells[i].Overridden)
                        s_overriddenCellCount = Math.Max(0, s_overriddenCellCount - 1);
                    s_worldCells.RemoveAt(i);
                }
            }
            s_worldCells.Add(new TrackedWorldCell(cellNode, bounds, surfaces));
        }
    }

    /// <summary>Drop dead or queued-for-deletion world cells so their <c>ShaderMaterial</c> arrays (which hold
    /// <c>WorldMegaBatch</c> <c>Texture2DArray</c>s and <c>LightmapAtlas</c>es) are never pinned across matches
    /// when <c>UseTierSplit</c> is false.</summary>
    public static void PruneWorldCells()
    {
        lock (s_gate)
        {
            for (int i = s_worldCells.Count - 1; i >= 0; i--)
            {
                if (!s_worldCells[i].Node.TryGetTarget(out MeshInstance3D? existing)
                    || !GodotObject.IsInstanceValid(existing)
                    || existing.IsQueuedForDeletion()
                    || !existing.IsInsideTree())
                {
                    if (s_worldCells[i].Overridden)
                        s_overriddenCellCount = Math.Max(0, s_overriddenCellCount - 1);
                    s_worldCells.RemoveAt(i);
                }
            }
            for (int i = s_tracked.Count - 1; i >= 0; i--)
            {
                if (!s_tracked[i].Material.TryGetTarget(out ShaderMaterial? mat) || !GodotObject.IsInstanceValid(mat))
                    s_tracked.RemoveAt(i);
            }
        }
    }

    /// <summary>Clear every tracked world cell on match/level teardown so no strong reference to any
    /// <c>WorldMegaBatch</c> or <c>LightmapAtlas</c> material survives the exiting map.</summary>
    public static void ClearWorldCells()
    {
        lock (s_gate)
        {
            s_worldCells.Clear();
            s_overriddenCellCount = 0;
            for (int i = s_tracked.Count - 1; i >= 0; i--)
            {
                if (!s_tracked[i].Material.TryGetTarget(out ShaderMaterial? mat) || !GodotObject.IsInstanceValid(mat))
                    s_tracked.RemoveAt(i);
            }
        }
    }

    /// <summary>Switch all registered materials between the unshaded fast path and the lit shadowed path.</summary>
    public static void SetUnshadedMode(bool unshaded)
    {
        bool effective = unshaded && DisplayFramebuffer.Active;
        if (effective != s_unshadedMode)
        {
            s_unshadedMode = effective;
            if (!effective)
                Clear();
        }
        ApplyTierIfChanged();
    }

    /// <summary>Force Tier 1 (<c>DlightUnshaded</c>) while debug lighting overrides (<c>deluxe_enabled 0</c>,
    /// <c>world_nolightmaps 1</c>, <c>r_shadow_gloss 0</c>, <c>gl_lightmaps 1</c>, <c>r_fullbright</c>,
    /// <c>r_fakelight</c>) are active, so minimal Tier 0 shaders stay branch-free in normal play.</summary>
    public static void SetDebugOverrides(bool active)
    {
        if (active == s_debugOverrides)
            return;
        s_debugOverrides = active;
        ApplyTierIfChanged();
    }

    private static void ApplyTierIfChanged()
    {
        Tier wantTier = ComputeTier();
        if (wantTier == s_activeTier)
            return;
        s_activeTier = wantTier;

        // Global mode change (Lit or DebugOverrides): clear per-cell overrides so the base material controls all cells.
        if (wantTier == Tier.Lit || s_debugOverrides)
            ClearAllWorldCellOverrides();

        lock (s_gate)
        {
            for (int i = s_tracked.Count - 1; i >= 0; i--)
            {
                TrackedMaterial entry = s_tracked[i];
                if (!entry.Material.TryGetTarget(out ShaderMaterial? mat) || !GodotObject.IsInstanceValid(mat))
                {
                    s_tracked.RemoveAt(i);
                    continue;
                }
                Shader want = wantTier switch
                {
                    Tier.FastZeroDlight => entry.FastZeroDlight,
                    Tier.DlightUnshaded => (UseTierSplit && entry.WorldCellScoped && !s_debugOverrides) ? entry.FastZeroDlight : entry.DlightUnshaded,
                    _ => entry.Lit,
                };
                if (mat.Shader != want)
                    mat.Shader = want;
            }
        }
    }

    private static int SafeSurfaceOverrideLimit(MeshInstance3D node) =>
        node.Mesh is { } mesh && GodotObject.IsInstanceValid(mesh)
            ? Math.Min(mesh.GetSurfaceCount(), node.GetSurfaceOverrideMaterialCount())
            : 0;

    private static void ClearAllWorldCellOverrides()
    {
        lock (s_gate)
        {
            for (int i = s_worldCells.Count - 1; i >= 0; i--)
            {
                TrackedWorldCell cell = s_worldCells[i];
                if (!cell.Node.TryGetTarget(out MeshInstance3D? node) || !GodotObject.IsInstanceValid(node))
                {
                    if (cell.Overridden) s_overriddenCellCount = Math.Max(0, s_overriddenCellCount - 1);
                    s_worldCells.RemoveAt(i);
                    continue;
                }
                if (cell.Overridden)
                {
                    int limit = SafeSurfaceOverrideLimit(node);
                    for (int s = 0; s < cell.Surfaces.Length; s++)
                    {
                        int idx = cell.Surfaces[s].SurfaceIndex;
                        if ((uint)idx < (uint)limit)
                            node.SetSurfaceOverrideMaterial(idx, null);
                    }
                    cell.Overridden = false;
                }
            }
        }
    }

    /// <summary>[T65] The hysteresis clock, in Stopwatch ticks: the capture clock under video capture (when a cell or the
    /// whole map switches shader tier must not depend on render speed), the wall clock otherwise.</summary>
    private static long NowTicks() => VortexArena.Common.Presentation.PresentationDeterminism.Active
        ? (long)(VisualClock.Seconds * System.Diagnostics.Stopwatch.Frequency) // capture-audit: the capture clock (VisualClock) in ticks
        : System.Diagnostics.Stopwatch.GetTimestamp(); // capture-audit: live play only

    private static void UpdateWorldCellOverrides(ReadOnlySpan<PackedLight> lights, int count)
    {
        if (!UseTierSplit || s_debugOverrides || !UnshadedActive)
            return;
        if (count == 0 && s_overriddenCellCount == 0)
            return;
        long now = NowTicks();
        long holdTicks = System.Diagnostics.Stopwatch.Frequency / 4; // 0.25s per-cell hysteresis // capture-audit: a tick scale, not a read
        lock (s_gate)
        {
            for (int i = s_worldCells.Count - 1; i >= 0; i--)
            {
                TrackedWorldCell cell = s_worldCells[i];
                if (!cell.Node.TryGetTarget(out MeshInstance3D? node) || !GodotObject.IsInstanceValid(node))
                {
                    if (cell.Overridden) s_overriddenCellCount = Math.Max(0, s_overriddenCellCount - 1);
                    s_worldCells.RemoveAt(i);
                    continue;
                }
                bool hit = false;
                if (count > 0 && node.Visible)
                {
                    Vector3 bMin = cell.Bounds.Position;
                    Vector3 bMax = cell.Bounds.End;
                    for (int l = 0; l < count; l++)
                    {
                        Vector3 p = lights[l].Position;
                        float r = lights[l].Radius;
                        float cx = Math.Clamp(p.X, bMin.X, bMax.X) - p.X;
                        float cy = Math.Clamp(p.Y, bMin.Y, bMax.Y) - p.Y;
                        float cz = Math.Clamp(p.Z, bMin.Z, bMax.Z) - p.Z;
                        if (cx * cx + cy * cy + cz * cz <= r * r)
                        {
                            hit = true;
                            break;
                        }
                    }
                }
                if (hit)
                {
                    cell.LastTouchedTicks = now;
                    if (!cell.Overridden)
                    {
                        int limit = SafeSurfaceOverrideLimit(node);
                        if (limit > 0)
                        {
                            cell.DlightOverrides ??= new ShaderMaterial?[cell.Surfaces.Length];
                            bool applied = false;
                            for (int s = 0; s < cell.Surfaces.Length; s++)
                            {
                                int idx = cell.Surfaces[s].SurfaceIndex;
                                if ((uint)idx >= (uint)limit) continue;
                                ShaderMaterial baseMat = cell.Surfaces[s].BaseMaterial;
                                if (!GodotObject.IsInstanceValid(baseMat)) continue;
                                ShaderMaterial? ov = cell.DlightOverrides[s];
                                if (ov is null || !GodotObject.IsInstanceValid(ov))
                                    cell.DlightOverrides[s] = ov = GetOrCreateDlightCloneLocked(baseMat);
                                if (ov is not null)
                                {
                                    node.SetSurfaceOverrideMaterial(idx, ov);
                                    applied = true;
                                }
                            }
                            if (applied)
                            {
                                cell.Overridden = true;
                                s_overriddenCellCount++;
                            }
                        }
                    }
                }
                else if (cell.Overridden && now - cell.LastTouchedTicks >= holdTicks)
                {
                    int limit = SafeSurfaceOverrideLimit(node);
                    for (int s = 0; s < cell.Surfaces.Length; s++)
                    {
                        int idx = cell.Surfaces[s].SurfaceIndex;
                        if ((uint)idx < (uint)limit)
                            node.SetSurfaceOverrideMaterial(idx, null);
                    }
                    cell.Overridden = false;
                    s_overriddenCellCount = Math.Max(0, s_overriddenCellCount - 1);
                }
            }
        }
    }

    private static ShaderMaterial? GetOrCreateDlightCloneLocked(ShaderMaterial baseMat)
    {
        if (s_dlightCloneCache.TryGetValue(baseMat, out ShaderMaterial? cached) && GodotObject.IsInstanceValid(cached))
            return cached;
        if (!s_dlightShaderMap.TryGetValue(baseMat, out Shader? dlightShader))
            return null;
        var clone = (ShaderMaterial)baseMat.Duplicate();
        clone.Shader = dlightShader;
        s_dlightCloneCache.AddOrUpdate(baseMat, clone);
        return clone;
    }

    /// <summary>Collect every unique Tier-1 (packed-dlight unshaded) Shader currently tracked so
    /// <see cref="GpuWarmPass"/> can precompile all world mega-batch and model variants up front.</summary>
    public static void CollectUniqueDlightShaders(List<Shader> outShaders)
    {
        var seen = new HashSet<ulong>();
        lock (s_gate)
        {
            for (int i = 0; i < s_tracked.Count; i++)
            {
                Shader sh = s_tracked[i].DlightUnshaded;
                if (sh is not null && GodotObject.IsInstanceValid(sh) && seen.Add(sh.GetInstanceId()))
                    outShaders.Add(sh);
            }
        }
    }

    /// <summary>Clear managed tracking references on shell teardown (GPU resources are released safely by Godot).</summary>
    public static void ReleaseStaticResources()
    {
        lock (s_gate)
        {
            s_tracked.Clear();
            s_worldCells.Clear();
            s_dlightShaderMap.Clear();
            s_dlightCloneCache.Clear();
            s_texture = null;
            s_image = null;
            if (s_imageRing is not null)
            {
                for (int i = 0; i < s_imageRing.Length; i++)
                {
                    s_imageRing[i]?.Dispose();
                    s_imageRing[i] = null;
                }
                s_imageRing = null;
            }
            s_imageRingIdx = 0;
            s_registered = false;
            s_overriddenCellCount = 0;
            s_lastCount = -1;
            s_lastHash = 0;
            s_dlightsActive = false;
        }
    }

    public static void Clear()
    {
        if (s_registered && s_lastCount != 0)
        {
            s_lastCount = 0;
            s_lastHash = 0;
            RenderingServer.GlobalShaderParameterSet(CountUniform, 0.0f);
        }
        UpdateWorldCellOverrides(ReadOnlySpan<PackedLight>.Empty, 0);
        if (s_dlightsActive)
        {
            long now = NowTicks();
            // 0.5 s hysteresis avoids shader swaps between rapid muzzle flashes/projectiles.
            if (s_lastNonZeroTicks == 0 || now - s_lastNonZeroTicks >= System.Diagnostics.Stopwatch.Frequency / 2) // capture-audit: a tick scale, not a read
            {
                s_dlightsActive = false;
                ApplyTierIfChanged();
            }
        }
        else
        {
            ApplyTierIfChanged();
        }
    }

    /// <summary>Upload up to <see cref="MaxLights"/> dynamic lights to the global packed texture.</summary>
    public static void Upload(ReadOnlySpan<PackedLight> lights)
    {
        if (!s_registered) EnsureRegistered();
        int count = Math.Min(lights.Length, MaxLights);
        if (count == 0)
        {
            Clear();
            return;
        }
        s_lastNonZeroTicks = NowTicks();
        if (!s_dlightsActive)
        {
            s_dlightsActive = true;
            ApplyTierIfChanged();
        }
        UpdateWorldCellOverrides(lights, count);

        // Pack into 3 rows of 32 RGBA32F pixels and hash to skip redundant GPU uploads on static lights.
        const int RowStride = MaxLights * 4;
        ulong hash = (ulong)count * 1099511628211UL;
        float[] f = s_floats;
        for (int i = 0; i < count; i++)
        {
            ref readonly PackedLight l = ref lights[i];
            int c0 = i * 4;
            int c1 = RowStride + c0;
            int c2 = RowStride * 2 + c0;
            float invR = 1.0f / MathF.Max(l.Radius, 1e-4f);
            f[c0] = l.Position.X;
            f[c0 + 1] = l.Position.Y;
            f[c0 + 2] = l.Position.Z;
            f[c0 + 3] = invR;

            f[c1] = l.Color.X;
            f[c1 + 1] = l.Color.Y;
            f[c1 + 2] = l.Color.Z;
            f[c1 + 3] = l.AmbientScale;

            f[c2] = l.DiffuseScale;
            f[c2 + 1] = l.SpecularScale;
            f[c2 + 2] = 0f;
            f[c2 + 3] = 0f;

            hash = Mix(hash, l.Position.X); hash = Mix(hash, l.Position.Y); hash = Mix(hash, l.Position.Z);
            hash = Mix(hash, invR);
            hash = Mix(hash, l.Color.X); hash = Mix(hash, l.Color.Y); hash = Mix(hash, l.Color.Z);
            hash = Mix(hash, l.AmbientScale); hash = Mix(hash, l.DiffuseScale); hash = Mix(hash, l.SpecularScale);
        }

        if (count != s_lastCount || hash != s_lastHash)
        {
            Buffer.BlockCopy(f, 0, s_bytes, 0, s_bytes.Length);
            // Round-robin an 8-slot pre-allocated Image ring so thread_model=2's render thread never sees an
            // Image mutated while still queued in _texture_2d_update, while eliminating ~400/s Image heap
            // allocations and finalizer frees on active firefights.
            Image img;
            if (s_imageRing is { Length: > 0 } ring)
            {
                s_imageRingIdx = (s_imageRingIdx + 1) % ring.Length;
                img = ring[s_imageRingIdx] ??= Image.CreateFromData(MaxLights, 3, false, Image.Format.Rgbaf, s_bytes);
                img.SetData(MaxLights, 3, false, Image.Format.Rgbaf, s_bytes);
            }
            else
            {
                img = Image.CreateFromData(MaxLights, 3, false, Image.Format.Rgbaf, s_bytes);
            }
            s_image = img;
            s_texture!.Update(img);
            if (count != s_lastCount)
                RenderingServer.GlobalShaderParameterSet(CountUniform, (float)count);
            s_lastCount = count;
            s_lastHash = hash;
        }
    }

    /// <summary>Convert a Godot <see cref="OmniLight3D"/> (configured with <c>DisplayFramebuffer.ForEngine</c>)
    /// into a <see cref="PackedLight"/>.</summary>
    public static PackedLight FromOmni(OmniLight3D omni)
        => FromOmni(omni, omni.GlobalPosition, omni.OmniRange);

    /// <summary>As <see cref="FromOmni(OmniLight3D)"/>, reusing already-fetched position and range.</summary>
    public static PackedLight FromOmni(OmniLight3D omni, Vector3 globalPos, float range)
    {
        Color c = omni.LightColor;
        float energy = omni.LightEnergy;
        // Undo DisplayFramebuffer.ForEngine's display-encode so we get back the exact DarkPlaces display RGB.
        float r = DpColour.ToLinear(c.R) * energy;
        float g = DpColour.ToLinear(c.G) * energy;
        float b = DpColour.ToLinear(c.B) * energy;
        (float amb, float diff, float spec) = DpLightModel.UnpackScales(omni.LightSpecular);
        return new PackedLight(globalPos, range, new Vector3(r, g, b), amb, diff, spec);
    }

    private static ulong Mix(ulong h, float v) =>
        (h ^ (uint)BitConverter.SingleToInt32Bits(v)) * 1099511628211UL;

    private static void PruneLocked()
    {
        for (int i = s_tracked.Count - 1; i >= 0; i--)
        {
            if (!s_tracked[i].Material.TryGetTarget(out ShaderMaterial? mat) || !GodotObject.IsInstanceValid(mat))
                s_tracked.RemoveAt(i);
        }
    }

    /// <summary>
    /// Shared GDShader declarations + evaluator for packed DarkPlaces dynamic lights inside
    /// <c>render_mode unshaded</c> fragment shaders. Runs zero loop iterations when
    /// <c>dp_dlight_count &lt; 0.5</c>. Compatible with Forward+, Forward Mobile, and GL Compatibility.
    /// </summary>
    public const string ShaderDecl = @"
global uniform sampler2D dp_dlight_tex : filter_nearest, repeat_disable;
global uniform float dp_dlight_count;

vec3 dp_eval_dlights(vec3 world_pos, vec3 world_nrm, vec3 view_dir_world, vec3 diffuse_albedo, vec4 gloss_param, float usenormalmap, float strength) {
    int count = int(dp_dlight_count + 0.5);
    if (count <= 0 || strength <= 0.0) { return vec3(0.0); }
    vec3 acc = vec3(0.0);
    for (int i = 0; i < 32; i++) {
        if (i >= count) { break; }
        vec4 p0 = texelFetch(dp_dlight_tex, ivec2(i, 0), 0);
        vec3 to_l = p0.xyz - world_pos;
        float r_inv = p0.w;
        float d2 = dot(to_l, to_l);
        float dr2 = d2 * r_inv * r_inv;
        if (dr2 >= 1.0) { continue; }
        vec4 p1 = texelFetch(dp_dlight_tex, ivec2(i, 1), 0);
        vec4 p2 = texelFetch(dp_dlight_tex, ivec2(i, 2), 0);
        float dr = sqrt(dr2);
        float att = min(1.0, (1.0 - dr) * 2.0 / (1.0 + dr2));
        float amb = p1.w;
        float dif = p2.x;
        float spc = p2.y;
        float ndotl = 0.0;
        vec3 ldir = vec3(0.0, 1.0, 0.0);
        if (usenormalmap > 0.5) {
            ldir = to_l * inversesqrt(max(d2, 1e-8));
            ndotl = max(dot(world_nrm, ldir), 0.0);
        } else {
            amb += dif;
            dif = 0.0;
            spc = 0.0;
        }
        vec3 lc = p1.rgb * (att * strength);
        acc += diffuse_albedo * lc * (amb + dif * ndotl);
        if (spc > 0.0 && gloss_param.a > 1.0) {
            float s = pow(clamp(dot(reflect(-ldir, world_nrm), view_dir_world), 0.0, 1.0), gloss_param.a);
            acc += lc * gloss_param.rgb * (spc * s);
        }
    }
    return acc;
}
";

    /// <summary>
    /// Gloss-free specialization of <see cref="ShaderDecl"/> for materials/mega-buckets with no gloss map:
    /// strips the <c>reflect()</c>/<c>pow()</c> specular term and view-dir dependency from the 32-light loop,
    /// reducing fragment VGPR pressure with bit-identical output when <c>gloss_param.rgb == 0</c>.
    /// </summary>
    public const string ShaderDeclNoGloss = @"
global uniform sampler2D dp_dlight_tex : filter_nearest, repeat_disable;
global uniform float dp_dlight_count;

vec3 dp_eval_dlights_nogloss(vec3 world_pos, vec3 world_nrm, vec3 diffuse_albedo, float usenormalmap, float strength) {
    int count = int(dp_dlight_count + 0.5);
    if (count <= 0 || strength <= 0.0) { return vec3(0.0); }
    vec3 acc = vec3(0.0);
    for (int i = 0; i < 32; i++) {
        if (i >= count) { break; }
        vec4 p0 = texelFetch(dp_dlight_tex, ivec2(i, 0), 0);
        vec3 to_l = p0.xyz - world_pos;
        float r_inv = p0.w;
        float d2 = dot(to_l, to_l);
        float dr2 = d2 * r_inv * r_inv;
        if (dr2 >= 1.0) { continue; }
        vec4 p1 = texelFetch(dp_dlight_tex, ivec2(i, 1), 0);
        vec4 p2 = texelFetch(dp_dlight_tex, ivec2(i, 2), 0);
        float dr = sqrt(dr2);
        float att = min(1.0, (1.0 - dr) * 2.0 / (1.0 + dr2));
        float amb = p1.w;
        float dif = p2.x;
        float ndotl = 0.0;
        if (usenormalmap > 0.5) {
            vec3 ldir = to_l * inversesqrt(max(d2, 1e-8));
            ndotl = max(dot(world_nrm, ldir), 0.0);
        } else {
            amb += dif;
            dif = 0.0;
        }
        acc += diffuse_albedo * (p1.rgb * (att * strength)) * (amb + dif * ndotl);
    }
    return acc;
}
";
}
