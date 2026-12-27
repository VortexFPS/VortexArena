namespace VortexArena.Formats.Forge;

/// <summary>The groups the profile page sorts Player Forge characters into.</summary>
public enum ForgeModelGroup { All, Outfits, NoHelmet, Specialists, Custom }

public static class ForgeModelFilter
{
    /// <summary>What the groups are called, in the order of <see cref="ForgeModelGroup"/>.</summary>
    public static readonly IReadOnlyList<string> Labels = ["All", "Outfits", "No Helmet", "Specialists", "Custom"];

    /// <summary>The group a character is in besides All, by the group the catalog has it in. High-Vis is an outfit made
    /// to be seen.</summary>
    public static ForgeModelGroup GroupOf(string category) => category switch
    {
        "Without a helmet" => ForgeModelGroup.NoHelmet,
        "Specialists" => ForgeModelGroup.Specialists,
        "Custom" => ForgeModelGroup.Custom,
        _ => ForgeModelGroup.Outfits,
    };

    /// <summary>Whether a character is in the group and every word of the search is in one of the texts about it.</summary>
    public static bool Matches(ForgeModelGroup group, string search, string category, params ReadOnlySpan<string> texts)
    {
        if (group != ForgeModelGroup.All && GroupOf(category) != group) return false;
        foreach (string word in search.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            bool found = false;
            foreach (string text in texts) found |= text.Contains(word, StringComparison.OrdinalIgnoreCase);
            if (!found) return false;
        }
        return true;
    }

    public static List<PlayerModelFile> Filter(IEnumerable<PlayerModelFile> models, ForgeModelGroup group, string search = "") =>
        models.Where(m => Matches(group, search, m.Builtin?.Category ?? "Custom", m.Name, m.Builtin?.Slug ?? "", m.Builtin?.Summary ?? "")).ToList();
}
