using System;

namespace VortexArena.Formats.Materials;

/// <summary>
/// Turns the source of a one-sided world shader into the one a <c>cull none</c> Quake 3 shader needs.
/// DarkPlaces draws such a surface (MATERIALFLAG_NOCULLFACE: grates, chain-link, leaves) from behind with the
/// lighting of its front. Godot mirrors NORMAL on a back face, so a fragment stage that reads it gets it turned back.
/// </summary>
public static class TwoSidedShaderSource
{
    private const string FragmentHead = "void fragment() {";

    public static string Convert(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        int modes = code.IndexOf("render_mode ", StringComparison.Ordinal);
        int cull = modes < 0 ? -1 : code.IndexOf("cull_back", modes, StringComparison.Ordinal);
        if (cull < 0 || cull > code.IndexOf(';', modes))
            return code; // already two-sided
        code = string.Concat(code.AsSpan(0, cull), "cull_disabled", code.AsSpan(cull + "cull_back".Length));

        int fragment = code.IndexOf(FragmentHead, StringComparison.Ordinal);
        // Only where it is read: naming NORMAL at all costs the fast shaders a varying they were written to avoid.
        if (fragment < 0 || code.IndexOf("NORMAL", fragment, StringComparison.Ordinal) < 0)
            return code;
        int body = fragment + FragmentHead.Length;
        return code.Insert(body, "\n    if (!FRONT_FACING) { NORMAL = -NORMAL; }");
    }
}
