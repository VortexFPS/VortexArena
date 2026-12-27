using System;
using System.Collections.Generic;

namespace VortexArena.Common.Menu;

/// <summary>
/// Which server a short list of servers has picked, and what a press on one of its rows means. One click picks a
/// server and never joins it; a double click, Enter on the picked row or its Join button joins. The pick is held by
/// address, because the list is sorted again while the player looks at it: a row that changed under the pointer
/// between the two clicks is picked, not joined.
/// </summary>
public sealed class ServerRowSelection
{
    public enum Answer { Nothing, Select, Join }

    /// <summary>The picked server's address; empty when none is.</summary>
    public string Address { get; private set; } = "";

    public bool Has(string? address) => !string.IsNullOrEmpty(address) && string.Equals(address, Address, StringComparison.OrdinalIgnoreCase);

    /// <summary>A single click on a row, or Enter on one that is not picked yet.</summary>
    public Answer Click(string? address)
    {
        if (string.IsNullOrEmpty(address)) return Answer.Nothing;
        Address = address;
        return Answer.Select;
    }

    /// <summary>A double click, Enter on the picked row, or its Join button.</summary>
    public Answer Activate(string? address) => Has(address) ? Answer.Join : Click(address);

    /// <summary>The list was filled again: the pick is dropped when its server is no longer shown.</summary>
    public void Keep(IEnumerable<string> shown)
    {
        if (Address.Length == 0) return;
        foreach (string address in shown)
            if (Has(address)) return;
        Address = "";
    }
}
