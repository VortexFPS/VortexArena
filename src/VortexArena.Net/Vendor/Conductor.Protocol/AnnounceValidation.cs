namespace Conductor.Protocol;

/// <summary>The field rules from spec §3, implemented once.
///
/// Both ends run this. The master runs it because it must never trust a request; the game server runs
/// it before sending, so a misconfiguration surfaces in the server's own log with the field name
/// rather than as an opaque 400 from a remote host. One implementation is what keeps "valid" from
/// meaning two different things.</summary>
public static class AnnounceValidation
{
    /// <summary>Null when the request is valid, otherwise the first problem found.</summary>
    public static ProtocolError? Validate(AnnounceRequest r)
    {
        if (r.ProtocolVersion != AnnounceProtocol.Version)
            return ProtocolError.Of(ProtocolErrorCodes.UnsupportedProtocolVersion,
                $"this master speaks announce v{AnnounceProtocol.Version}",
                SnakeCase(nameof(r.ProtocolVersion)));

        if (r.Port is < 1 or > 65535)
            return Invalid(nameof(r.Port), "port must be 1-65535");

        // Rejecting a bad value does not tighten a v1 rule: the field is new, and omitting it stays
        // valid forever (§9).
        if (r.QueryPort is < 1 or > 65535)
            return Invalid(nameof(r.QueryPort), "query_port must be 1-65535");

        if (string.IsNullOrWhiteSpace(r.Hostname))
            return Missing(nameof(r.Hostname));
        if (Sanitize(r.Hostname).Length > AnnounceProtocol.HostnameMaxLength)
            return Invalid(nameof(r.Hostname),
                $"hostname exceeds {AnnounceProtocol.HostnameMaxLength} characters");

        if (string.IsNullOrWhiteSpace(r.Map))
            return Missing(nameof(r.Map));
        if (string.IsNullOrWhiteSpace(r.Gametype))
            return Missing(nameof(r.Gametype));
        if (string.IsNullOrWhiteSpace(r.GameVersion))
            return Missing(nameof(r.GameVersion));

        if (r.MaxPlayers < 1)
            return Invalid(nameof(r.MaxPlayers), "max_players must be at least 1");
        if (r.Players < 0)
            return Invalid(nameof(r.Players), "players cannot be negative");
        if (r.Bots < 0)
            return Invalid(nameof(r.Bots), "bots cannot be negative");
        if (r.Players + r.Bots > r.MaxPlayers)
            return Invalid(nameof(r.MaxPlayers), "players + bots exceeds max_players");

        // sv_public 0 servers do not announce at all. Reaching the master with 0 is a client bug, and
        // answering it with a plain rejection is better than listing something that asked not to be.
        if (r.SvPublic != 1)
            return ProtocolError.Of(ProtocolErrorCodes.NotPublic,
                "sv_public 0 servers must not announce", SnakeCase(nameof(r.SvPublic)));

        if (r.AvailableForControl)
        {
            if (string.IsNullOrEmpty(r.ControlKeyFingerprint))
                return Missing(nameof(r.ControlKeyFingerprint));
            if (!IsHexSha256(r.ControlKeyFingerprint))
                return Invalid(nameof(r.ControlKeyFingerprint),
                    $"expected {AnnounceProtocol.ControlKeyFingerprintLength} lowercase hex characters");
        }

        // Rejecting a malformed value here does not tighten a v1 rule, because the field is new: no
        // server speaking v1 today sends it at all (announce-v1 §9). Omitting it stays valid forever.
        var catalogError = MapCatalogValidation.ValidateAnnouncedHash(r.MapCatalogHash);
        if (catalogError is not null)
            return catalogError;

        if (r.Game is not null)
        {
            if (r.Game.Length is < 1 or > 32 || !IsValidGameSlug(r.Game))
                return Invalid(nameof(r.Game), "game must be 1-32 characters of [a-z0-9_-]");
        }

        if (r.ModName is not null && r.ModName.Length > 64)
            return Invalid(nameof(r.ModName), "mod_name exceeds 64 characters");

        if (r.FreeSlots is < 0)
            return Invalid(nameof(r.FreeSlots), "free_slots cannot be negative");

        if (r.QcStatus is not null && r.QcStatus.Length > 512)
            return Invalid(nameof(r.QcStatus), "qc_status exceeds 512 characters");

        if (r.TosUrl is not null && r.TosUrl.Length > 256)
            return Invalid(nameof(r.TosUrl), "tos_url exceeds 256 characters");

        if (r.Tags is not null)
        {
            if (r.Tags.Count > 16)
                return Invalid(nameof(r.Tags), "tags exceeds 16 items");
            foreach (var tag in r.Tags)
            {
                if (string.IsNullOrWhiteSpace(tag) || tag.Length > 32)
                    return Invalid(nameof(r.Tags), "each tag must be 1-32 characters");
            }
        }

        if (r.PlayerList is not null)
        {
            if (r.PlayerList.Count > 64)
                return Invalid(nameof(r.PlayerList), "player_list exceeds 64 items");
            foreach (var player in r.PlayerList)
            {
                if (player is null || string.IsNullOrEmpty(player.Name) || player.Name.Length > 64)
                    return Invalid(nameof(r.PlayerList), "each player name must be 1-64 characters");
            }
        }

        if (r.RelayAddress is not null && r.RelayAddress.Length > 128)
            return Invalid(nameof(r.RelayAddress), "relay_address exceeds 128 characters");

        if (r.RelayOf is not null && r.RelayOf.Length > 128)
            return Invalid(nameof(r.RelayOf), "relay_of exceeds 128 characters");

        if (r.RelayDelaySeconds is < 0)
            return Invalid(nameof(r.RelayDelaySeconds), "relay_delay_seconds cannot be negative");

        return null;
    }

    private static bool IsValidGameSlug(string value)
    {
        foreach (var c in value)
            if (c is not (>= 'a' and <= 'z') and not (>= '0' and <= '9') and not '_' and not '-')
                return false;
        return true;
    }

    /// <summary>Strip control characters from operator-supplied text before it is stored or shown.
    /// Hostnames reach a server browser and a web panel, and a raw newline or an escape sequence in
    /// one is somebody else's rendering bug.</summary>
    public static string Sanitize(string value)
    {
        Span<char> buffer = value.Length <= 256 ? stackalloc char[value.Length] : new char[value.Length];
        var n = 0;
        foreach (var c in value)
            if (!char.IsControl(c))
                buffer[n++] = c;
        return new string(buffer[..n]).Trim();
    }

    public static bool IsHexSha256(string value)
    {
        if (value.Length != AnnounceProtocol.ControlKeyFingerprintLength)
            return false;
        foreach (var c in value)
            if (c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))
                return false;
        return true;
    }

    private static ProtocolError Invalid(string field, string message) =>
        ProtocolError.Of(ProtocolErrorCodes.InvalidField, message, SnakeCase(field));

    private static ProtocolError Missing(string field) =>
        ProtocolError.Of(ProtocolErrorCodes.MissingField, $"{SnakeCase(field)} is required",
            SnakeCase(field));

    /// <summary>Report the wire name, not the C# name. An operator reading the error is looking at
    /// JSON, and "MaxPlayers" is not a field they can find in it.</summary>
    private static string SnakeCase(string name) =>
        System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(name);
}
