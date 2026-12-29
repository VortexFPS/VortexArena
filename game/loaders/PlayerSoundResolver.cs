using System;
using System.Collections.Generic;
using VortexArena.Common.Gameplay;
using VortexArena.Formats;
using VortexArena.Formats.Sidecars;
using VortexArena.Formats.Vfs;
using VortexArena.Common.Presentation;

namespace VortexArena.Game.Loaders;

/// <summary>
/// Host-side implementation of QuakeC's <c>LoadPlayerSounds</c> / <c>UpdatePlayerSounds</c>
/// (common/effects/qc/globalsound.qc): resolve a player body-sound / voice id (e.g. <c>jump</c>,
/// <c>pain50</c>, <c>taunt</c>) to its real on-disk sample path by parsing the model's <c>.sounds</c>
/// manifest, falling back to the stock <c>sound/player/default.sounds</c> pack.
///
/// <para>The headless gameplay layer (<see cref="Sounds.PlayerSoundSample"/>) cannot read files, so it
/// exposes the <see cref="Sounds.ModelSoundResolver"/> seam; the host installs this resolver at boot once it
/// has a <see cref="VirtualFileSystem"/>. Without it, <c>PlayerSoundSample(null,"jump")</c> resolved to the
/// bogus path <c>sound/player/default.sounds/jump</c> (the <c>.sounds</c> file is a manifest, not a directory),
/// so EVERY per-model voice — the wall-jump grunt and all pain/death voices — was silent.</para>
///
/// <para>QC <c>LoadPlayerSounds</c> loads <c>default.sounds</c> first, then the model pack overrides any ids it
/// defines; an id absent from both yields the default. We mirror that: a model id wins, else the default pack,
/// else null (caller falls back to the raw concat). Variant counts (<c>N&gt;0</c> =&gt; random pick of
/// <c>{path}1..{path}N</c>) are honored as in Base.</para>
/// </summary>
public static class PlayerSoundResolver
{
    private const int MaxEagerVariants = 32;
    private const int DefaultMaxPrewarmVoiceSamples = 512;

    private readonly record struct CachedSound(string BasePath, int VariantCount, string[]? Variants);

    // Parsed manifests, keyed by their VFS vpath (default.sounds + each model's .sounds). null = parsed-but-absent.
    private static readonly object _gate = new();
    private static int _generation;
    private static readonly Dictionary<string, Dictionary<string, CachedSound>?> _cache =
        new(StringComparer.Ordinal);

    internal static void Invalidate(VirtualFileSystem vfs)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_vfs, vfs))
            {
                _generation++;
                _cache.Clear();
            }
        }
    }

    private static VirtualFileSystem? _vfs;
    private static Random _rng => VisualRandom.Sounds; // [T65] the sound visual stream (seeded in replay/capture)

    private const string DefaultManifest = "sound/player/default.sounds";

    /// <summary>
    /// Install the resolver onto <see cref="Sounds.ModelSoundResolver"/>, reading manifests from
    /// <paramref name="vfs"/>. Idempotent / safe to re-call (e.g. on map change): the manifest cache is reset
    /// so a re-mounted VFS is re-read. A null VFS clears the seam (revert to the raw concat fallback).
    /// </summary>
    public static void Install(VirtualFileSystem? vfs)
    {
        lock (_gate)
        {
            _vfs = vfs;
            _generation++;
            _cache.Clear();
        }
        Sounds.ModelSoundResolver = vfs is null ? null : Resolve;
    }

    /// <summary>
    /// Collect every voice sample path referenced by <c>sound/player/default.sounds</c> and the
    /// <c>.sounds</c> manifests of <paramref name="modelPaths"/> so <see cref="Client.LoadPrewarmer"/> can
    /// precache them off-thread into <see cref="Audio.DpSampleBank"/> before combat starts.
    /// </summary>
    public static void CollectVoiceSamples(IEnumerable<string>? modelPaths, ISet<string> dst,
        bool includeDefault = true, int maxSamples = DefaultMaxPrewarmVoiceSamples)
    {
        IEnumerable<(string Model, int Skin)>? pairs = null;
        if (modelPaths is not null)
        {
            var list = new List<(string, int)>();
            foreach (string m in modelPaths)
                if (!string.IsNullOrEmpty(m))
                    list.Add((m, 0));
            pairs = list;
        }
        CollectVoiceSamples(pairs, dst, includeDefault, maxSamples);
    }

    /// <summary>
    /// Collect voice sample paths referenced by <c>sound/player/default.sounds</c> (when <paramref name="includeDefault"/>
    /// is true) and the per-skin <c>.sounds</c> manifests of <paramref name="modelSkins"/>, capped at
    /// <paramref name="maxSamples"/> total additions so malformed manifests with huge variant counts never
    /// blow up memory or prewarm queues.
    /// </summary>
    public static void CollectVoiceSamples(IEnumerable<(string Model, int Skin)>? modelSkins, ISet<string> dst,
        bool includeDefault = true, int maxSamples = DefaultMaxPrewarmVoiceSamples)
    {
        int added = 0;
        var seenManifests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddManifest(string vpath)
        {
            if (added >= maxSamples || !seenManifests.Add(vpath))
                return;
            Dictionary<string, CachedSound>? map = GetManifest(vpath);
            if (map is null)
                return;
            foreach (CachedSound cs in map.Values)
            {
                if (added >= maxSamples)
                    return;
                if (cs.Variants is { Length: > 0 } vars)
                {
                    for (int i = 0; i < vars.Length && added < maxSamples; i++)
                        if (dst.Add(vars[i])) added++;
                }
                else if (cs.VariantCount <= 0 && !string.IsNullOrEmpty(cs.BasePath))
                {
                    if (dst.Add(cs.BasePath)) added++;
                }
                else if (cs.VariantCount > 0 && !string.IsNullOrEmpty(cs.BasePath))
                {
                    // Oversized variant count (> MaxEagerVariants): prewarm only the first bounded slice.
                    int limit = Math.Min(cs.VariantCount, MaxEagerVariants);
                    for (int n = 1; n <= limit && added < maxSamples; n++)
                        if (dst.Add(cs.BasePath + n.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                            added++;
                }
            }
        }

        if (includeDefault)
            AddManifest(DefaultManifest);
        if (modelSkins is null)
            return;
        foreach ((string model, int skin) in modelSkins)
        {
            if (added >= maxSamples)
                break;
            if (string.IsNullOrEmpty(model))
                continue;
            string? manifest = Sounds.ModelSoundsFile(model, skin);
            if (!string.IsNullOrEmpty(manifest))
                AddManifest(manifest);
        }
    }

    /// <summary>
    /// Resolve a player-sound <paramref name="id"/> for the model whose <c>.sounds</c> manifest is at
    /// <paramref name="modelSoundsFile"/> (QC <c>get_model_datafilename</c>; null/empty =&gt; default pack only).
    /// Returns the sample path (no extension; the audio loader probes .ogg/.wav), or null to fall back.
    /// </summary>
    private static string? Resolve(string? modelSoundsFile, string id)
    {
        // Model pack overrides the default (QC loads default first, then the model pack on top).
        if (!string.IsNullOrEmpty(modelSoundsFile)
            && Lookup(modelSoundsFile, id) is { } modelSample)
            return modelSample;

        return Lookup(DefaultManifest, id);
    }

    private static string? Lookup(string manifestVpath, string id)
    {
        Dictionary<string, CachedSound>? map = GetManifest(manifestVpath);
        if (map is null || !map.TryGetValue(id, out CachedSound s))
            return null;

        // Pre-built variant strings avoid per-sound string concatenation allocations during combat;
        // oversized variant counts (> MaxEagerVariants) resolve lazily without unbounded allocation.
        if (s.Variants is { Length: > 0 } vars)
            return vars[_rng.Next(vars.Length)];
        if (s.VariantCount > 0)
            return s.BasePath + (_rng.Next(s.VariantCount) + 1)
                .ToString(System.Globalization.CultureInfo.InvariantCulture);
        return s.BasePath;
    }

    private static Dictionary<string, CachedSound>? GetManifest(string vpath)
    {
        VirtualFileSystem? vfs;
        int gen;
        lock (_gate)
        {
            if (_cache.TryGetValue(vpath, out Dictionary<string, CachedSound>? cached))
                return cached;
            vfs = _vfs;
            gen = _generation;
        }

        Dictionary<string, CachedSound>? map = null;
        if (vfs is not null && vfs.Exists(vpath))
        {
            try
            {
                map = new Dictionary<string, CachedSound>(StringComparer.Ordinal);
                foreach (ModelSound entry in ModelSounds.ParseEntries(vfs.ReadText(vpath)))
                {
                    CachedSound cs;
                    if (entry.IsSingle)
                    {
                        cs = new CachedSound(entry.Path, 0, null);
                    }
                    else if (entry.VariantCount <= MaxEagerVariants)
                    {
                        var variants = new string[entry.VariantCount];
                        for (int n = 0; n < variants.Length; n++)
                            variants[n] = entry.Path + (n + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                        cs = new CachedSound(entry.Path, entry.VariantCount, variants);
                    }
                    else
                    {
                        cs = new CachedSound(entry.Path, entry.VariantCount, null);
                    }
                    map[entry.Id] = cs; // last definition wins, as QC strcpy overwrites
                }
            }
            catch (AssetParseException)
            {
                map = null; // unreadable manifest: treat as absent
            }
        }

        lock (_gate)
        {
            if (ReferenceEquals(_vfs, vfs) && _generation == gen)
                _cache[vpath] = map;
        }
        return map;
    }
}
