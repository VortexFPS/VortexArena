using System;
using System.Collections.Generic;
using System.Linq;

namespace VortexArena.Common.Gameplay
{
    /// <summary>One hat or cape a player can wear over any character.</summary>
    /// <param name="Id">What travels over the network. Never reused or renumbered; 0 is nothing.</param>
    /// <param name="Slug">What the settings and the console command call it.</param>
    public sealed record CosmeticItem(byte Id, string Slug, string Name, string Summary);

    /// <summary>
    /// The hats and capes every copy of the game can make itself, for every player model. Their shapes are in
    /// VortexArena.Formats.Cosmetics, which measures the model they go on; here are only the names, so a server
    /// without any models still knows which choices are valid. The Player Forge has clothes of its own (hats among
    /// them) that are baked into a character. These are not: they are chosen beside the character and travel as two
    /// bytes in its entity.
    /// </summary>
    public static class PlayerCosmetics
    {
        /// <summary>The player's own choice, a slug or <see cref="None"/>.</summary>
        public const string HatCvar = "_cl_player_hat", CapeCvar = "_cl_player_cape";

        /// <summary>Whether this player wants to see hats and capes at all.</summary>
        public const string ShowCvar = "cl_player_cosmetics";

        /// <summary>The command that tells a server what was chosen.</summary>
        public const string Command = "player_cosmetics";

        public const string None = "none";

        public static readonly IReadOnlyList<CosmeticItem> Hats =
        [
            new(1, "santa", "Santa hat", "Red felt, white trim and a bobble"),
            new(2, "crown", "Crown", "Gold, jewels and no kingdom"),
            new(3, "tophat", "Top hat", "Tall, black and very polite"),
            new(4, "wizard", "Wizard hat", "Pointed, bent and full of stars"),
            new(5, "viking", "Viking helmet", "Iron with two honest horns"),
            new(6, "cowboy", "Cowboy hat", "Wide brim, creased crown"),
            new(7, "beanie", "Beanie", "Knitted, with a folded edge"),
            new(8, "cap", "Baseball cap", "In your own colour"),
            new(9, "kabuto", "Samurai kabuto", "Lacquered plates and a golden crest"),
            new(10, "halo", "Halo", "Floats. Nobody knows why"),
            new(11, "tricorn", "Pirate tricorn", "Three corners and a skull"),
            new(12, "beret", "Beret", "Worn at an angle"),
            new(13, "headphones", "Headphones", "Big ones, with lit cups"),
            new(14, "jester", "Jester hat", "Three points, three bells"),
            new(15, "cone", "Traffic cone", "Borrowed from the road crew"),
            new(16, "chef", "Chef hat", "Starched and puffed up"),
            new(17, "party", "Party hat", "Paper cone with a pompom"),
            new(18, "fez", "Fez", "Red felt and a tassel"),
            new(19, "sombrero", "Sombrero", "Shade for the whole team"),
            new(20, "propeller", "Propeller cap", "Does not help you fly"),
            new(21, "hardhat", "Hard hat", "Safety first"),
            new(22, "horns", "Devil horns", "They glow a little"),
            new(23, "mortarboard", "Graduation cap", "You passed"),
            new(24, "straw", "Straw hat", "A plain cone of woven straw"),
        ];

        public static readonly IReadOnlyList<CosmeticItem> Capes =
        [
            new(1, "classic", "Classic cloak", "Heavy wool in your own colour"),
            new(2, "battle", "Battle cape", "Torn at the hem and still worn"),
            new(3, "mantle", "Royal mantle", "Velvet with a fur edge and collar"),
            new(4, "twintail", "Twin-tail scarf", "Two long tails from one scarf"),
            new(5, "cyber", "Cyber cape", "Dark weave with lit trim in your glow colour"),
            new(6, "hooded", "Hooded cloak", "Thick cloth with its hood down"),
        ];

        /// <summary>The number for a slug: 0 for none, and for a name nobody knows.</summary>
        public static byte HatId(string? slug) => Find(Hats, slug)?.Id ?? 0;
        public static byte CapeId(string? slug) => Find(Capes, slug)?.Id ?? 0;

        /// <summary>The entry for a number, or null for 0 and for one a newer server knows and this copy does not.</summary>
        public static CosmeticItem? Hat(int id) => id > 0 && id <= Hats.Count ? Hats[id - 1] : null;
        public static CosmeticItem? Cape(int id) => id > 0 && id <= Capes.Count ? Capes[id - 1] : null;

        public static bool IsNone(string? slug) => string.IsNullOrEmpty(slug) || slug is None or "0" or "off";

        /// <summary>The command that sends a choice. Only names from the lists go into it, so nothing a setting holds
        /// can end up on the command line.</summary>
        public static string ChoiceCommand(string? hat, string? cape) =>
            $"{Command} {Find(Hats, hat)?.Slug ?? None} {Find(Capes, cape)?.Slug ?? None}";

        /// <summary>Read the two arguments of <see cref="Command"/>. False when either names nothing.</summary>
        public static bool TryParse(string hat, string cape, out byte hatId, out byte capeId)
        {
            (hatId, capeId) = (HatId(hat), CapeId(cape));
            return (hatId != 0 || IsNone(hat)) && (capeId != 0 || IsNone(cape));
        }

        private static CosmeticItem? Find(IReadOnlyList<CosmeticItem> list, string? slug) =>
            IsNone(slug) ? null : list.FirstOrDefault(i => string.Equals(i.Slug, slug, StringComparison.OrdinalIgnoreCase));
    }
}

namespace VortexArena.Common.Framework
{
    public partial class Entity
    {
        /// <summary>The hat and the cape on a player or a player's body (<see cref="Gameplay.PlayerCosmetics"/>); 0 is
        /// none. Set by the owner's command on the server and by the snapshot on a client. Looks only: nothing in the
        /// game reads them.</summary>
        public byte CosmeticHat, CosmeticCape;
    }
}
