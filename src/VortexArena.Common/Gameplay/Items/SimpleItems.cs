using System;
using System.Collections.Generic;

namespace VortexArena.Common.Gameplay;

/// <summary>
/// Which file draws an item as a flat icon (<c>cl_simple_items</c>): QC <c>ItemSetModel</c>,
/// client/items/items.qc:32. Free of Godot so it can be tested.
/// </summary>
public static class SimpleItems
{
    private static readonly string[] Extensions = { ".iqm", ".dpm", ".md3", ".mdl" };

    /// <summary>
    /// The icon models to try for an item model, best first: the player's set (<c>cl_simpleitems_postfix</c>), then
    /// the original <c>_simple</c> set for an item the player's set does not draw. Empty when it cannot have one.
    /// </summary>
    public static IEnumerable<string> Candidates(string? model, string? postfix)
    {
        if (string.IsNullOrEmpty(model) || model[0] == '*') yield break;
        int dot = model.LastIndexOf('.');
        if (dot <= model.LastIndexOf('/')) yield break;
        string name = model[..dot];
        postfix = string.IsNullOrWhiteSpace(postfix) ? "_simple" : postfix.Trim();
        foreach (string ext in Extensions) yield return name + postfix + ext;
        if (string.Equals(postfix, "_simple", StringComparison.OrdinalIgnoreCase)) yield break;
        foreach (string ext in Extensions) yield return name + "_simple" + ext;
    }
}
