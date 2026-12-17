namespace VortexArena.Net;

/// <summary>Why <see cref="JoinGate.Judge"/> did not admit a peer, so the host can log it and pick the matching
/// wire answer without comparing reason strings.</summary>
public enum JoinRefusal : byte
{
    /// <summary>Admitted.</summary>
    None,

    /// <summary>The peer's network (or allowlisted identity) must wait before another password check after
    /// repeated wrong passwords (<see cref="JoinFailureThrottle"/>).</summary>
    Throttled,

    /// <summary>The access rules said no (<see cref="JoinAccess.Evaluate"/>), or redirected.</summary>
    Access,

    /// <summary>Every player seat is taken (DP <c>SV_ConnectClient</c>'s full-server check).</summary>
    ServerFull,
}

/// <summary>Everything the server knows about one verified join attempt at the moment it is judged.</summary>
/// <param name="IsLocalHost">The listen host's own client: never subject to the access rules.</param>
/// <param name="Address">The peer's address; its network (<see cref="JoinFailureThrottle.KeyFor"/>) keys the
/// password-guessing throttle.</param>
/// <param name="Now">Wall-clock seconds, for the throttle.</param>
/// <param name="Policy">The server's join rules (<see cref="JoinPolicyCache"/>).</param>
/// <param name="Attempt">The verified attempt.</param>
/// <param name="ConnectedSpectators">Watch-only clients already admitted.</param>
/// <param name="SeatsTaken">Clients that hold a player seat, bots included and watch-only clients excluded
/// (<c>ClientManager.SeatCount</c>).</param>
/// <param name="MaxSeats"><c>maxplayers</c>.</param>
/// <param name="PlayerSlotFree">The match can take one more player now (read only when spectators are refused).</param>
public readonly record struct JoinGateInput(bool IsLocalHost, string Address, double Now, JoinAccessPolicy Policy,
    JoinAttempt Attempt, int ConnectedSpectators, int SeatsTaken, int MaxSeats, bool PlayerSlotFree);

/// <summary>The gate's answer. <see cref="Decision"/> carries the verdict, reason and redirect target;
/// <see cref="Refusal"/> says which check stopped the peer; <see cref="ThrottleDelay"/> is the wait this attempt's
/// wrong password imposed on its throttle key before the next check (0 = none; worth a log line when not), and
/// <see cref="ThrottleKey"/> names that key.</summary>
public readonly record struct JoinGateOutcome(JoinDecision Decision, JoinRefusal Refusal, double ThrottleDelay = 0,
    string ThrottleKey = "")
{
    public bool Admitted => Refusal == JoinRefusal.None;
    public bool SpectatorOnly => Admitted && Decision.Verdict == JoinVerdict.AdmitSpectator;
    public bool MustPlay => Admitted && Decision.MustPlay;
}

/// <summary>
/// The whole admission sequence ServerNet's <c>HandleAuth</c> runs once a peer's identity signature verifies
/// [T80], in the order that matters, Godot-free so the ordering itself has tests:
/// <list type="number">
///   <item>The listen host's own client skips the access rules: an operator is never locked out of their own
///   server by a password they set, and on a dedicated host that client is the loopback observer.</item>
///   <item>A network (or allowlisted identity) still waiting out its backoff after wrong passwords is refused,
///   with the seconds left, before its proof is looked at (<see cref="JoinFailureThrottle"/>).</item>
///   <item>The access rules (<see cref="JoinAccess.Evaluate"/>). A wrong password counts toward the backoff.</item>
///   <item>The seat check, for everyone but watch-only spectators: those live in their own pool, capped by
///   <c>sv_maxspectators</c> inside the rules, so a stranger who came to watch can never fill the seat an
///   allowlisted duelist needs. Run AFTER the rules so a refused stranger hears why, not "server is full".</item>
/// </list>
/// Not thread-safe: the server calls it from the one thread that owns its peers.
/// </summary>
public sealed class JoinGate
{
    public const string ReasonServerFull = "server is full";

    public JoinFailureThrottle Throttle { get; } = new();

    public JoinGateOutcome Judge(in JoinGateInput input)
    {
        JoinDecision decision;
        if (input.IsLocalHost)
        {
            decision = new JoinDecision(JoinVerdict.AdmitPlayer);
        }
        else
        {
            string key = ThrottleKey(input);
            double wait = Throttle.RetryAfter(key, input.Now);
            if (wait > 0)
                return new(new JoinDecision(JoinVerdict.Reject, JoinFailureThrottle.ReasonBlocked(wait)),
                    JoinRefusal.Throttled, ThrottleKey: key);

            decision = JoinAccess.Evaluate(input.Policy, input.Attempt, input.ConnectedSpectators, input.PlayerSlotFree);
            if (!decision.Admitted)
            {
                double delay = decision.WrongPassword ? Throttle.RecordFailure(key, input.Now) : 0;
                return new(decision, JoinRefusal.Access, delay, key);
            }
            if (input.Policy.PasswordRequired)
                Throttle.RecordSuccess(key);
        }

        if (decision.Verdict != JoinVerdict.AdmitSpectator && input.SeatsTaken >= input.MaxSeats)
            return new(new JoinDecision(JoinVerdict.Reject, ReasonServerFull), JoinRefusal.ServerFull);
        return new(decision, JoinRefusal.None);
    }

    /// <summary>
    /// Whose budget a password check spends: an allowlisted identity's own (its signature has already verified,
    /// so nobody else can spend it), otherwise the peer's network (<see cref="JoinFailureThrottle.KeyFor"/>).
    /// </summary>
    public static string ThrottleKey(in JoinGateInput input)
    {
        string fingerprint = (input.Attempt.Fingerprint ?? "").ToLowerInvariant();
        return fingerprint.Length > 0 && input.Policy.Allowlist.Contains(fingerprint)
            ? JoinFailureThrottle.IdentityKey(fingerprint)
            : JoinFailureThrottle.KeyFor(input.Address);
    }
}

/// <summary>The join cvars as raw text, the key <see cref="JoinPolicyCache"/> rebuilds on.</summary>
/// <param name="SpectatorReserve">The watch-only connection reserve the server opened at start
/// (<see cref="JoinAccessPolicy.SpectatorPeerReserve"/>).</param>
public readonly record struct JoinPolicyCvars(string Password, string Allowlist, string AllowlistFile,
    string MaxSpectators, string RelayAddress, int SpectatorReserve);

/// <summary>
/// Builds the server's <see cref="JoinAccessPolicy"/> from its cvars and keeps it [T80]. HandleAuth runs on the
/// sim worker for every connection attempt, and any stranger can make attempts in a loop with fresh keypairs, so
/// the policy is rebuilt only when a cvar's text changes or, for <c>sv_allowlist_file</c>, at most every
/// <see cref="FileRecheckSeconds"/> (an operator editing the file still sees it apply within seconds). A problem
/// (malformed ids, a missing or unreadable file) is reported once when it appears, not once per attempt.
/// </summary>
public sealed class JoinPolicyCache
{
    public const double FileRecheckSeconds = 2.0;

    /// <summary>What the host's file access reports for the allowlist file.</summary>
    public readonly record struct FileState(bool Exists, DateTime Stamp, string Error = "");

    private readonly Func<string, string> _resolvePath;
    private readonly Func<string, FileState> _stat;
    private readonly Func<string, string[]> _readLines;
    private readonly Action<string> _warn;

    private JoinPolicyCvars _key;
    private JoinAccessPolicy? _policy;
    private double _nextFileCheck = double.NegativeInfinity;
    private string _filePath = "";
    private DateTime _fileStamp;
    private string[] _fileLines = Array.Empty<string>();
    private string _lastWarning = "";

    /// <param name="resolvePath">Turns the cvar's (possibly relative) path into the one to open.</param>
    /// <param name="stat">Exists + write time of a path; should not throw (put an exception in Error).</param>
    /// <param name="readLines">Reads the file; may throw IO exceptions, which are reported and treated as empty.</param>
    /// <param name="warn">Where problems go (the host's error log).</param>
    public JoinPolicyCache(Func<string, string> resolvePath, Func<string, FileState> stat,
        Func<string, string[]> readLines, Action<string> warn)
    {
        _resolvePath = resolvePath;
        _stat = stat;
        _readLines = readLines;
        _warn = warn;
    }

    /// <summary>How many times the policy has been rebuilt (tests check the cache holds).</summary>
    public int Rebuilds { get; private set; }

    public JoinAccessPolicy Get(in JoinPolicyCvars cvars, double now)
    {
        bool keyChanged = _policy is null || cvars != _key;
        bool hasFile = !string.IsNullOrWhiteSpace(cvars.AllowlistFile);
        if (!keyChanged && (!hasFile || now < _nextFileCheck))
            return _policy!;

        var problems = new List<string>();
        bool fileChanged = RefreshFile(cvars.AllowlistFile, problems);
        _nextFileCheck = now + FileRecheckSeconds;
        if (!keyChanged && !fileChanged)
            return _policy!;

        var ignored = new List<string>();
        HashSet<string> allowlist = JoinAccessPolicy.ParseAllowlist(cvars.Allowlist, _fileLines, ignored);
        if (ignored.Count > 0)
            problems.Add($"sv_allowlist: ignored {ignored.Count} entr{(ignored.Count == 1 ? "y" : "ies")} " +
                         "that are not full 64-character player ids.");
        Report(problems);

        int cvar = int.TryParse(cvars.MaxSpectators.Trim(), System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out int n)
            ? n
            : float.TryParse(cvars.MaxSpectators.Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float f) && float.IsFinite(f)
                ? (int)Math.Clamp(f, int.MinValue, int.MaxValue)
                : -1;
        _policy = new JoinAccessPolicy(cvars.Password ?? "", allowlist,
            JoinAccessPolicy.EffectiveSpectatorCap(cvar, cvars.SpectatorReserve), (cvars.RelayAddress ?? "").Trim());
        _key = cvars;
        Rebuilds++;
        return _policy;
    }

    /// <summary>Re-stat the allowlist file and re-read it when it changed. True when its lines changed.</summary>
    private bool RefreshFile(string file, List<string> problems)
    {
        if (string.IsNullOrWhiteSpace(file))
            return SetLines("", default, Array.Empty<string>());
        string path;
        try
        {
            path = _resolvePath(file);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException)
        {
            problems.Add($"sv_allowlist_file '{file}' is not a usable path: {e.Message}");
            return SetLines("", default, Array.Empty<string>());
        }
        FileState st = _stat(path);
        if (st.Error.Length > 0 || !st.Exists)
        {
            problems.Add(st.Error.Length > 0
                ? $"sv_allowlist_file '{file}' could not be read: {st.Error}"
                : $"sv_allowlist_file '{file}' not found ({path}).");
            return SetLines("", default, Array.Empty<string>());
        }
        if (path == _filePath && st.Stamp == _fileStamp)
            return false;
        try
        {
            return SetLines(path, st.Stamp, _readLines(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            problems.Add($"sv_allowlist_file '{file}' could not be read: {e.Message}");
            return SetLines("", default, Array.Empty<string>());
        }
    }

    private bool SetLines(string path, DateTime stamp, string[] lines)
    {
        bool changed = path != _filePath || stamp != _fileStamp || !lines.AsSpan().SequenceEqual(_fileLines);
        _filePath = path;
        _fileStamp = stamp;
        _fileLines = lines;
        return changed;
    }

    private void Report(List<string> problems)
    {
        string text = string.Join(" ", problems);
        if (text != _lastWarning && text.Length > 0)
            _warn(text);
        _lastWarning = text;
    }
}
