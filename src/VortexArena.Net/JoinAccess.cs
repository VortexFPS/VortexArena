using System.Security.Cryptography;
using System.Text;

namespace VortexArena.Net;

/// <summary>
/// What a connecting client says it wants to do, sent at the end of the native <c>HandshakeRequest</c> [T80].
///
/// <para>Xonotic has no such field: every client connects, sits as an observer, and joins from there. A
/// private duel server needs to know BEFORE admitting someone whether they came to play (and must therefore
/// pass the password and allowlist) or only to watch (and can be sent to the relay instead of taking a seat on
/// the match server). A client that sends nothing is treated as <see cref="Play"/>, which is what every
/// connection was before this field existed.</para>
/// </summary>
public enum JoinIntent : byte
{
    /// <summary>The client intends to play. The default, and the only meaning before [T80].</summary>
    Play = 0,

    /// <summary>The client only wants to watch (<c>cl_connect_spectate 1</c> / <c>--spectate</c>).</summary>
    Spectate = 1,
}

/// <summary>The outcome of <see cref="JoinAccess.Evaluate"/>.</summary>
public enum JoinVerdict : byte
{
    /// <summary>Admit as an ordinary client that may join the match.</summary>
    AdmitPlayer,

    /// <summary>Admit, but hold as a spectator for the whole connection: <c>join</c> is refused.</summary>
    AdmitSpectator,

    /// <summary>Refuse with <see cref="JoinDecision.Reason"/>.</summary>
    Reject,

    /// <summary>Refuse, and point the client at <see cref="JoinDecision.RedirectAddress"/> (the relay).</summary>
    Redirect,
}

/// <summary>The server's answer to one join attempt. <see cref="Reason"/> is shown to the player as written,
/// so it is a sentence that tells them what to do, not a code.</summary>
/// <param name="MustPlay">Only with <see cref="JoinVerdict.AdmitPlayer"/>: the server takes no spectators
/// (<see cref="JoinAccessPolicy.SpectatorsRefused"/>), so this client is put into the match at once and may not
/// <c>spectate</c>. Without it a client could claim Play and sit as an observer for the whole match, which is
/// exactly the omniscient view a relay-only or spectator-free server exists to withhold.</param>
/// <param name="WrongPassword">The refusal was a wrong password: the one outcome the guessing throttle counts.
/// A flag rather than a comparison of <see cref="Reason"/>, so rewording the message cannot switch it off.</param>
public readonly record struct JoinDecision(JoinVerdict Verdict, string Reason = "", string RedirectAddress = "",
    bool MustPlay = false, bool WrongPassword = false)
{
    public bool Admitted => Verdict is JoinVerdict.AdmitPlayer or JoinVerdict.AdmitSpectator;
}

/// <summary>
/// A server's join rules [T80], read from its cvars once per decision so a change from the console applies to
/// the next connection without a restart.
/// </summary>
/// <param name="Password"><c>sv_password</c>; empty = no password.</param>
/// <param name="Allowlist">Player ids (lowercase SessionAuth fingerprints) allowed to PLAY; empty = anyone who
/// passes the password. It does not constrain spectators: a spectator is either redirected to the relay or
/// held as a spectator for the whole connection, so they never take a player's seat.</param>
/// <param name="MaxSpectators">How many watch-only (spectator-intent) clients may be connected at once: the
/// <c>sv_maxspectators</c> cvar already clamped by <see cref="EffectiveSpectatorCap"/> to the connection reserve
/// the server opened at start. Negative = no limit (only tests pass that), 0 = none at all.</param>
/// <param name="RelayAddress"><c>sv_relay_address</c>: where spectators are sent instead; empty = no relay.</param>
public sealed record JoinAccessPolicy(string Password, IReadOnlySet<string> Allowlist, int MaxSpectators, string RelayAddress)
{
    /// <summary>No password, no allowlist, no spectator limit, no relay: exactly the server before [T80].</summary>
    public static JoinAccessPolicy Open { get; } = new("", new HashSet<string>(), -1, "");

    public bool PasswordRequired => Password.Length > 0;
    public bool HasRelay => RelayAddress.Length > 0;

    /// <summary>
    /// No one may watch the match from THIS server: <c>sv_maxspectators 0</c>, or a relay is set (spectators
    /// belong there). Then a spectator-intent client is refused or redirected, AND a play-intent client is
    /// admitted only when it can actually take part (<see cref="JoinDecision.MustPlay"/>): it is put into the
    /// match straight away and may not <c>spectate</c>, and when the match has no free player slot it is
    /// refused or redirected like a spectator. Otherwise "no spectators" would hold only for clients honest
    /// enough to say they came to watch.
    /// </summary>
    public bool SpectatorsRefused => MaxSpectators == 0 || HasRelay;

    /// <summary>Hard ceiling on the extra connection reserve (ENet caps a host at 4095 peers in all).</summary>
    public const int MaxSpectatorReserve = 1024;

    /// <summary>
    /// How many connections the server opens ON TOP of its <c>maxplayers</c> seats for watch-only spectators,
    /// from <c>sv_maxspectators</c> as it stands at server start: the cvar itself when it is 0 or more, and one
    /// extra per seat when it is negative ("no limit" still needs a number, because the transport's peer table
    /// is sized once). Watch-only spectators live in this separate pool, so they never take a player's seat.
    /// </summary>
    public static int SpectatorPeerReserve(int maxSpectatorsCvar, int playerSlots) =>
        Math.Clamp(maxSpectatorsCvar >= 0 ? maxSpectatorsCvar : Math.Max(0, playerSlots), 0, MaxSpectatorReserve);

    /// <summary>
    /// The spectator cap a join is judged against: <c>sv_maxspectators</c>, but never more than the reserve the
    /// transport was opened with (a spectator past it would take a connection a player needs), and the whole
    /// reserve for the negative "no limit" value.
    /// </summary>
    public static int EffectiveSpectatorCap(int maxSpectatorsCvar, int reserve) =>
        maxSpectatorsCvar < 0 ? Math.Max(0, reserve) : Math.Min(maxSpectatorsCvar, Math.Max(0, reserve));

    /// <summary>
    /// Build the allowlist from the <c>sv_allowlist</c> cvar text and the lines of the <c>sv_allowlist_file</c>
    /// file (either may be empty). Ids are separated by whitespace, commas or semicolons; <c>#</c> or <c>//</c>
    /// starts a comment that runs to the end of the line. Ids are lowercased, because the fingerprint is
    /// lowercase hex and an operator pasting it from a chat client may not keep the case.
    ///
    /// <para>Only full 64-character fingerprints are kept. A prefix would let someone grind keypairs until one
    /// matched it, and a typo that silently admits nobody is easier to notice than one that admits a
    /// stranger; <paramref name="ignored"/> collects what was dropped so the host can log it.</para>
    /// </summary>
    public static HashSet<string> ParseAllowlist(string cvarText, IEnumerable<string>? fileLines, List<string>? ignored = null)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        void AddLine(string line)
        {
            int hash = line.IndexOf('#');
            if (hash >= 0) line = line[..hash];
            int slashes = line.IndexOf("//", StringComparison.Ordinal);
            if (slashes >= 0) line = line[..slashes];
            foreach (string token in line.Split(new[] { ' ', '\t', ',', ';', '\r', '\n' },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                string id = token.Trim().ToLowerInvariant();
                if (IsFingerprint(id)) ids.Add(id);
                else ignored?.Add(token);
            }
        }
        AddLine(cvarText ?? "");
        if (fileLines is not null)
            foreach (string line in fileLines)
                AddLine(line);
        return ids;
    }

    /// <summary>True for a lowercase hex SHA-256 fingerprint (<see cref="PlayerIdentity.ComputeFingerprint"/>).</summary>
    public static bool IsFingerprint(string id)
    {
        if (id.Length != 64) return false;
        foreach (char c in id)
            if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                return false;
        return true;
    }
}

/// <summary>
/// The join password proof [T80]. The password never crosses the wire: the client answers the server's
/// SessionAuth challenge with <c>HMAC-SHA256(key = password, "vortex-join-v1" ‖ challenge ‖ publicKey)</c>.
///
/// <para>WHY not plaintext like DarkPlaces' userinfo: a native connection is not encrypted, and a plaintext
/// password is readable by anyone on the path and reusable forever. The HMAC is bound to the server's
/// single-use challenge (so a captured proof cannot be replayed on the next connection) and to the client's
/// public key (so it cannot be lifted onto a different identity mid-handshake). It does not stop an observer
/// from guessing a weak password offline from one captured proof; the docs say to use a long one.</para>
///
/// <para>The server only asks for a proof when it has a password (<see cref="HandshakeWire.ChallengeFlags"/>),
/// so a client never hands a guessable proof of its saved password to every server it visits.</para>
/// </summary>
public static class JoinPassword
{
    private static readonly byte[] Label = Encoding.ASCII.GetBytes("vortex-join-v1");

    /// <summary>Length of a proof (HMAC-SHA256).</summary>
    public const int ProofSize = 32;

    public static byte[] Proof(string password, ReadOnlySpan<byte> challenge, ReadOnlySpan<byte> publicKey)
    {
        byte[] message = new byte[Label.Length + challenge.Length + publicKey.Length];
        Label.CopyTo(message, 0);
        challenge.CopyTo(message.AsSpan(Label.Length));
        publicKey.CopyTo(message.AsSpan(Label.Length + challenge.Length));
        return HMACSHA256.HashData(Encoding.UTF8.GetBytes(password ?? ""), message);
    }

    /// <summary>Constant-time check of <paramref name="proof"/> against the expected one. An empty or wrong-length
    /// proof is simply wrong; this never throws on wire input.</summary>
    public static bool Verify(string password, ReadOnlySpan<byte> challenge, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> proof)
    {
        if (proof.Length != ProofSize) return false;
        byte[] expected = Proof(password, challenge, publicKey);
        return CryptographicOperations.FixedTimeEquals(expected, proof);
    }
}

/// <summary>One verified connection attempt, as the server sees it once SessionAuth has passed.</summary>
/// <param name="Intent">What the client asked for in its handshake.</param>
/// <param name="Fingerprint">The verified identity (SessionAuth), lowercase hex.</param>
/// <param name="Challenge">The challenge this server issued to this peer.</param>
/// <param name="PublicKey">The client's SPKI public key (the one its signature verified against).</param>
/// <param name="PasswordProof">The client's <see cref="JoinPassword"/> proof; empty when it sent none.</param>
public readonly record struct JoinAttempt(JoinIntent Intent, string Fingerprint, byte[] Challenge, byte[] PublicKey, byte[] PasswordProof);

/// <summary>
/// The join decision [T80], Godot-free so every branch has a unit test. ServerNet calls it from
/// <c>HandleAuth</c>, after the identity signature has verified and before the full-server check.
///
/// <para>The rules, in order:</para>
/// <list type="number">
///   <item><b>Spectators go to the relay when there is one.</b> Checked first, so a fan never needs the
///   players' password to watch. With no relay, <c>sv_maxspectators</c> 0 refuses them, a positive value caps
///   them, and the password (when set) applies to them like anyone else.</item>
///   <item><b>Players need the password.</b> A player who sent NO password while a relay exists is
///   redirected: they most likely clicked the server in a browser and want to watch. One who sent a WRONG
///   password is refused, not redirected: they meant to play and need to know the password was wrong.</item>
///   <item><b>Players need to be on the allowlist</b>, when there is one. Not on it: redirected to the relay
///   if there is one, else refused with their own id in the message so they can send it to the operator.</item>
///   <item><b>On a server that takes no spectators, players must play</b>
///   (<see cref="JoinAccessPolicy.SpectatorsRefused"/>): admitted with <see cref="JoinDecision.MustPlay"/> when
///   the match has a free player slot, else redirected or refused like a spectator.</item>
/// </list>
/// </summary>
public static class JoinAccess
{
    public const string ReasonNoSpectators = "This server does not accept spectators.";
    public const string ReasonSpectatorsFull = "All spectator slots on this server are taken.";
    public const string ReasonPasswordMissing =
        "This server needs a password. Set it in the console with: password <text>  (or launch with --password <text>), then reconnect.";
    public const string ReasonPasswordWrong = "Incorrect server password.";
    public const string ReasonRedirectSpectator = "Spectators on this server watch through its relay.";
    public const string ReasonRedirectNotPlayer = "This match is private; you are being sent to its relay to watch.";
    public const string ReasonMatchFullNoSpectators =
        "The match is full, and this server does not accept spectators.";
    public const string ReasonRedirectMatchFull = "The match is full; you are being sent to its relay to watch.";

    /// <summary>The refusal text for a player who is not on the allowlist, naming their id.</summary>
    public static string ReasonNotAllowlisted(string fingerprint) =>
        $"This server only admits listed players. Your player id is {fingerprint}; send it to the server operator to be added.";

    /// <param name="policy">The server's rules.</param>
    /// <param name="attempt">The verified attempt.</param>
    /// <param name="connectedSpectators">Spectator-intent clients already connected (not counting this one).</param>
    /// <param name="playerSlotFree">Whether the match has room for one more PLAYER right now (the server's
    /// advertised free-slot count is above zero). Read only when <see cref="JoinAccessPolicy.SpectatorsRefused"/>:
    /// a play-intent client that could not take part would otherwise become exactly the spectator the server
    /// refuses.</param>
    public static JoinDecision Evaluate(JoinAccessPolicy policy, in JoinAttempt attempt, int connectedSpectators,
        bool playerSlotFree = true)
    {
        ArgumentNullException.ThrowIfNull(policy);

        bool sentPassword = attempt.PasswordProof is { Length: > 0 };
        bool passwordOk = !policy.PasswordRequired
            || (sentPassword && JoinPassword.Verify(policy.Password, attempt.Challenge, attempt.PublicKey, attempt.PasswordProof));

        if (attempt.Intent == JoinIntent.Spectate)
        {
            if (policy.HasRelay)
                return new(JoinVerdict.Redirect, ReasonRedirectSpectator, policy.RelayAddress);
            if (policy.MaxSpectators == 0)
                return new(JoinVerdict.Reject, ReasonNoSpectators);
            if (policy.MaxSpectators > 0 && connectedSpectators >= policy.MaxSpectators)
                return new(JoinVerdict.Reject, ReasonSpectatorsFull);
            if (!passwordOk)
                return sentPassword
                    ? new(JoinVerdict.Reject, ReasonPasswordWrong, WrongPassword: true)
                    : new(JoinVerdict.Reject, ReasonPasswordMissing);
            return new(JoinVerdict.AdmitSpectator);
        }

        if (!passwordOk)
        {
            if (sentPassword)
                return new(JoinVerdict.Reject, ReasonPasswordWrong, WrongPassword: true);
            return policy.HasRelay
                ? new(JoinVerdict.Redirect, ReasonRedirectNotPlayer, policy.RelayAddress)
                : new(JoinVerdict.Reject, ReasonPasswordMissing);
        }

        if (policy.Allowlist.Count > 0 && !policy.Allowlist.Contains((attempt.Fingerprint ?? "").ToLowerInvariant()))
        {
            return policy.HasRelay
                ? new(JoinVerdict.Redirect, ReasonRedirectNotPlayer, policy.RelayAddress)
                : new(JoinVerdict.Reject, ReasonNotAllowlisted(attempt.Fingerprint ?? ""));
        }

        if (policy.SpectatorsRefused)
        {
            if (!playerSlotFree)
                return policy.HasRelay
                    ? new(JoinVerdict.Redirect, ReasonRedirectMatchFull, policy.RelayAddress)
                    : new(JoinVerdict.Reject, ReasonMatchFullNoSpectators);
            return new(JoinVerdict.AdmitPlayer, MustPlay: true);
        }

        return new(JoinVerdict.AdmitPlayer);
    }
}

/// <summary>
/// Slows down password guessing against <c>sv_password</c> [T80]: after <see cref="MaxFailures"/> wrong
/// passwords from one address inside <see cref="WindowSeconds"/>, that address is refused outright for
/// <see cref="BlockSeconds"/> without its proof being looked at. Same idea as the rcon failure limit.
///
/// <para>Only a WRONG password counts. A missing one is a player who has not set it yet, and counting those would
/// lock out everyone behind one NAT who clicked the server in the browser. Not thread-safe: the server calls it
/// from the one thread that owns its peers.</para>
/// </summary>
public sealed class JoinFailureThrottle
{
    public const int MaxFailures = 5;
    public const double WindowSeconds = 60.0;
    public const double BlockSeconds = 60.0;

    /// <summary>Addresses remembered at once; the oldest entries are forgotten first. Bounds memory under a
    /// spoofed-address flood (ENet needs a round trip to connect, so spoofing is hard, but the bound is cheap).</summary>
    public const int MaxTracked = 4096;

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    private sealed class Entry
    {
        public double WindowStart;
        public int Failures;
        public double BlockedUntil;
    }

    public const string ReasonBlocked = "Too many wrong passwords from your address. Wait a minute and try again.";

    /// <summary>True while <paramref name="address"/> is refused.</summary>
    public bool IsBlocked(string address, double now) =>
        _entries.TryGetValue(address, out Entry? e) && now < e.BlockedUntil;

    /// <summary>Count one wrong password. Returns true when this failure started a block.</summary>
    public bool RecordFailure(string address, double now)
    {
        if (!_entries.TryGetValue(address, out Entry? e))
        {
            if (_entries.Count >= MaxTracked) Prune(now);
            e = new Entry { WindowStart = now };
            _entries[address] = e;
        }
        if (now - e.WindowStart > WindowSeconds)
        {
            e.WindowStart = now;
            e.Failures = 0;
        }
        e.Failures++;
        if (e.Failures < MaxFailures) return false;
        e.BlockedUntil = now + BlockSeconds;
        e.Failures = 0;
        e.WindowStart = now;
        return true;
    }

    /// <summary>A correct password clears the address's count.</summary>
    public void RecordSuccess(string address) => _entries.Remove(address);

    private void Prune(double now)
    {
        var stale = new List<string>();
        foreach (var (key, e) in _entries)
            if (now >= e.BlockedUntil && now - e.WindowStart > WindowSeconds)
                stale.Add(key);
        foreach (string key in stale) _entries.Remove(key);
        // Still full of live entries: drop an arbitrary one rather than grow without bound.
        if (_entries.Count >= MaxTracked)
            foreach (string key in _entries.Keys) { _entries.Remove(key); break; }
    }
}
