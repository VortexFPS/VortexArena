using System;
using System.Collections.Generic;

namespace VortexArena.Formats;

/// <summary>
/// The one rule for turning a model file's bone (joint) names into names the Godot host can use, shared by
/// the IQM, DPM and view-model code so a bone is called the same thing wherever it is looked up.
///
/// Godot's <c>Skeleton3D.add_bone</c> refuses a name that is empty or contains <c>':'</c> or <c>'/'</c>
/// (it logs <c>Condition "p_name.is_empty() || p_name.contains_char(':') || p_name.contains_char('/')"</c>
/// and adds nothing, so every later per-bone call on that index fails too and the model renders with an
/// empty skeleton). The same names are embedded in animation track paths (<c>"Skeleton3D:&lt;bone&gt;"</c>),
/// where <c>':'</c> starts a new sub-name, and <c>'@' '%' '.'</c> are node-name hazards, so all five become
/// <c>'_'</c>. Real case (2026-12-20): Mixamo rigs export <c>mixamorig:Hips</c>, and the DPM player models
/// in the community pack <c>zzz-quake1-champions_3x.pk3</c> (<c>progs/player_bean.mdl</c> and friends) carry
/// those names verbatim.
///
/// Godot-free on purpose, so the rule is unit-tested; the format readers keep the raw names, because the
/// QuakeC side (<c>gettagindex</c>, <c>skel_find_bone</c>) matches against what the file says.
/// </summary>
public static class BoneNames
{
    /// <summary>Replace the characters Godot forbids or misreads in bone/node names with <c>'_'</c>.
    /// Null or empty input is returned unchanged.</summary>
    public static string Sanitize(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return raw ?? "";
        if (raw.AsSpan().IndexOfAny(":/@%.") < 0)
            return raw;
        return string.Create(raw.Length, raw, static (buf, src) =>
        {
            for (int i = 0; i < src.Length; i++)
                buf[i] = IsReplaced(src[i]) ? '_' : src[i];
        });
    }

    /// <summary>True when <see cref="Sanitize"/> would change <paramref name="raw"/>.</summary>
    public static bool NeedsSanitizing(string? raw) =>
        !string.IsNullOrEmpty(raw) && raw.AsSpan().IndexOfAny(":/@%.") >= 0;

    /// <summary>
    /// Godot names for a whole skeleton, index for index: each name sanitized, an empty one replaced by
    /// <c>&lt;emptyPrefix&gt;&lt;index&gt;</c>, and a repeat (including one that only collides AFTER
    /// sanitizing, such as <c>a:b</c> beside <c>a_b</c>) suffixed <c>~&lt;index&gt;</c> until unique, because
    /// <c>add_bone</c> also refuses a name the skeleton already has.
    /// </summary>
    public static string[] ResolveUnique(IReadOnlyList<string?> raw, string emptyPrefix = "bone")
    {
        ArgumentNullException.ThrowIfNull(raw);
        var names = new string[raw.Count];
        var used = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < raw.Count; i++)
        {
            string name = Sanitize(raw[i]);
            if (name.Length == 0)
                name = emptyPrefix + i;
            if (!used.Add(name))
            {
                string stem = name;
                name = $"{stem}~{i}";
                for (int n = 2; !used.Add(name); n++)
                    name = $"{stem}~{i}~{n}";
            }
            names[i] = name;
        }
        return names;
    }

    private static bool IsReplaced(char c) => c is ':' or '/' or '@' or '%' or '.';
}
