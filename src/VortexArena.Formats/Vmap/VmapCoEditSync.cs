using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace VortexArena.Formats.Vmap;

/// <summary>
/// Authoritative snapshot of a co-editing <see cref="VmapDocument"/> sent from the server to a joining
/// (or resyncing) guest during the C2 document handshake.
/// </summary>
public sealed class VmapCoEditSnapshot
{
    public required VmapDocument Document { get; init; }
    public required long Revision { get; init; }
    public required int AssignedClientId { get; init; }
    public required string DocumentHash { get; init; }
}

/// <summary>Kind of server-authoritative co-editing transition carried inside a <see cref="VmapCoEditEnvelope"/>.</summary>
public enum VmapCoEditAction : byte
{
    /// <summary>Normal applied edit op originated by <see cref="VmapCoEditEnvelope.AuthorClientId"/>.</summary>
    Apply = 0,

    /// <summary>Primary restore op emitted by a per-client Undo (C3) originated by <see cref="VmapCoEditEnvelope.AuthorClientId"/>.</summary>
    Undo = 1,

    /// <summary>Primary restore op emitted by a per-client Redo (C3) originated by <see cref="VmapCoEditEnvelope.AuthorClientId"/>.</summary>
    Redo = 2,

    /// <summary>Follow-up state-sync op belonging to a multi-domain Undo/Redo; applies geometry without pushing/popping history again.</summary>
    Sync = 3,
}

/// <summary>
/// Outcome of a per-client Undo or Redo request on <see cref="VmapEditServer"/> (backlog C3).
/// </summary>
public enum VmapClientUndoStatus
{
    /// <summary>Snapshot restored and replicated to all peers.</summary>
    Applied,

    /// <summary>That client has no steps left on its personal undo/redo stack.</summary>
    Empty,

    /// <summary>Another peer currently holds a lock on one of the touched brushes.</summary>
    Locked,

    /// <summary>Another peer modified one of the touched objects after this step, so restoring would clobber their work.</summary>
    Conflict,
}

/// <summary>
/// Sequenced wire envelope wrapping a <see cref="VmapOpWire"/> line for C2 ordered join/resync and C3
/// per-client undo/redo attribution.
///
/// Format: <c>@v1 &lt;revision&gt; &lt;authorClientId&gt; &lt;actionCode&gt; &lt;escapedLabel&gt; | &lt;opLine&gt;</c>.
/// Plain non-prefixed <see cref="VmapOpWire"/> lines remain supported as a legacy fallback when decoding.
/// </summary>
public readonly record struct VmapCoEditEnvelope(
    long Revision,
    int AuthorClientId,
    VmapCoEditAction Action,
    string Label,
    string OpLine)
{
    public const string Prefix = "@v1 ";

    public string Format()
    {
        string code = Action switch
        {
            VmapCoEditAction.Apply => "a",
            VmapCoEditAction.Undo => "u",
            VmapCoEditAction.Redo => "r",
            _ => "s",
        };
        string escapedLabel = Uri.EscapeDataString(string.IsNullOrEmpty(Label) ? "Edit" : Label);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{Prefix}{Revision} {AuthorClientId} {code} {escapedLabel} | {OpLine}");
    }

    public static bool TryParse(string? rawLine, out VmapCoEditEnvelope envelope)
    {
        envelope = default;
        if (string.IsNullOrEmpty(rawLine) || !rawLine.StartsWith(Prefix, StringComparison.Ordinal))
            return false;

        int sep = rawLine.IndexOf(" | ", Prefix.Length, StringComparison.Ordinal);
        if (sep < 0)
            return false;

        string header = rawLine.Substring(Prefix.Length, sep - Prefix.Length);
        string opLine = rawLine[(sep + 3)..];
        if (string.IsNullOrWhiteSpace(opLine))
            return false;

        string[] parts = header.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 4)
            return false;

        if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long rev) || rev < 0)
            return false;
        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int author))
            return false;

        VmapCoEditAction action;
        switch (parts[2])
        {
            case "a": action = VmapCoEditAction.Apply; break;
            case "u": action = VmapCoEditAction.Undo; break;
            case "r": action = VmapCoEditAction.Redo; break;
            case "s": action = VmapCoEditAction.Sync; break;
            default: return false;
        }

        string label;
        try
        {
            label = Uri.UnescapeDataString(parts[3]);
        }
        catch (UriFormatException)
        {
            return false;
        }

        envelope = new VmapCoEditEnvelope(rev, author, action, label, opLine);
        return true;
    }
}

/// <summary>
/// Binary snapshot codec for the C2 co-editing document handshake.
///
/// Layout:
/// <c>"VMCS"</c> (4B) + <c>version</c> (int32=1) + <c>revision</c> (int64) + <c>assignedClientId</c> (int32)
/// + <c>uncompressedLength</c> (int32) + <c>docHashLen</c> (int32) + <c>docHashUtf8</c>
/// + <c>compressedLen</c> (int32) + <c>deflatePayload</c> + trailing 32-byte SHA-256 over all preceding bytes.
///
/// Enforces hard size and checksum bounds BEFORE allocating or decompressing so a corrupt or malicious server
/// packet cannot cause an out-of-memory allocation on a joining guest.
/// </summary>
public static class VmapCoEditSync
{
    private static readonly byte[] Magic = "VMCS"u8.ToArray();
    public const int SnapshotFormatVersion = 1;
    public const int MaxUncompressedBytes = 64 * 1024 * 1024;
    public const int MaxCompressedBytes = 32 * 1024 * 1024;
    private const int Sha256Bytes = 32;
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public static byte[] EncodeSnapshot(VmapDocument doc, long revision, int assignedClientId)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (revision < 0)
            throw new ArgumentOutOfRangeException(nameof(revision), "Revision must be non-negative.");

        string docHash = VmapBuildCache.ComputeDocumentHash(doc);
        byte[] hashBytes = Utf8NoBom.GetBytes(docHash);
        string vmapText = VmapText.Write(doc);
        byte[] rawUtf8 = Utf8NoBom.GetBytes(vmapText);
        if (rawUtf8.Length > MaxUncompressedBytes)
            throw new InvalidOperationException(
                $"Document snapshot exceeds maximum size ({rawUtf8.Length} > {MaxUncompressedBytes} bytes).");

        byte[] compressed;
        using (var compStream = new MemoryStream(capacity: Math.Max(256, rawUtf8.Length / 4)))
        {
            using (var deflate = new DeflateStream(compStream, CompressionLevel.Fastest, leaveOpen: true))
                deflate.Write(rawUtf8, 0, rawUtf8.Length);
            compressed = compStream.ToArray();
        }

        if (compressed.Length > MaxCompressedBytes)
            throw new InvalidOperationException(
                $"Compressed document snapshot exceeds maximum wire size ({compressed.Length} > {MaxCompressedBytes} bytes).");

        int payloadLen = Magic.Length
            + sizeof(int)   // version
            + sizeof(long)  // revision
            + sizeof(int)   // assignedClientId
            + sizeof(int)   // uncompressedLen
            + sizeof(int) + hashBytes.Length
            + sizeof(int) + compressed.Length;

        var result = new byte[payloadLen + Sha256Bytes];
        Span<byte> span = result;
        int at = 0;

        Magic.CopyTo(span.Slice(at, Magic.Length)); at += Magic.Length;
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(at, 4), SnapshotFormatVersion); at += 4;
        BinaryPrimitives.WriteInt64LittleEndian(span.Slice(at, 8), revision); at += 8;
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(at, 4), assignedClientId); at += 4;
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(at, 4), rawUtf8.Length); at += 4;
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(at, 4), hashBytes.Length); at += 4;
        hashBytes.CopyTo(span.Slice(at, hashBytes.Length)); at += hashBytes.Length;
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(at, 4), compressed.Length); at += 4;
        compressed.CopyTo(span.Slice(at, compressed.Length)); at += compressed.Length;

        SHA256.HashData(span[..payloadLen], span.Slice(payloadLen, Sha256Bytes));
        return result;
    }

    public static bool TryDecodeSnapshot(
        ReadOnlySpan<byte> bytes,
        out VmapCoEditSnapshot? snapshot,
        out string? error)
    {
        snapshot = null;
        error = null;

        int minLen = Magic.Length + sizeof(int) * 5 + sizeof(long) + Sha256Bytes;
        if (bytes.Length < minLen)
        {
            error = "snapshot truncated";
            return false;
        }
        if (!bytes[..Magic.Length].SequenceEqual(Magic))
        {
            error = "invalid snapshot magic header";
            return false;
        }

        int payloadLen = bytes.Length - Sha256Bytes;
        Span<byte> computed = stackalloc byte[Sha256Bytes];
        SHA256.HashData(bytes[..payloadLen], computed);
        if (!computed.SequenceEqual(bytes.Slice(payloadLen, Sha256Bytes)))
        {
            error = "snapshot checksum mismatch";
            return false;
        }

        int at = Magic.Length;
        int version = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(at, 4)); at += 4;
        if (version != SnapshotFormatVersion)
        {
            error = $"unsupported snapshot version {version}";
            return false;
        }

        long revision = BinaryPrimitives.ReadInt64LittleEndian(bytes.Slice(at, 8)); at += 8;
        if (revision < 0)
        {
            error = "negative snapshot revision";
            return false;
        }

        int assignedClientId = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(at, 4)); at += 4;
        int uncompressedLen = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(at, 4)); at += 4;
        if (uncompressedLen < 0 || uncompressedLen > MaxUncompressedBytes)
        {
            error = $"uncompressed length {uncompressedLen} out of bounds";
            return false;
        }

        int hashLen = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(at, 4)); at += 4;
        if (hashLen <= 0 || hashLen > 256 || at + hashLen + sizeof(int) > payloadLen)
        {
            error = "corrupt snapshot hash length";
            return false;
        }
        string docHash = Utf8NoBom.GetString(bytes.Slice(at, hashLen)); at += hashLen;

        int compressedLen = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(at, 4)); at += 4;
        if (compressedLen < 0 || compressedLen > MaxCompressedBytes || at + compressedLen != payloadLen)
        {
            error = "corrupt snapshot compressed length";
            return false;
        }

        byte[] rawUtf8 = new byte[uncompressedLen];
        try
        {
            using var compStream = new MemoryStream(bytes.Slice(at, compressedLen).ToArray(), writable: false);
            using var deflate = new DeflateStream(compStream, CompressionMode.Decompress);
            int totalRead = 0;
            while (totalRead < uncompressedLen)
            {
                int n = deflate.Read(rawUtf8, totalRead, uncompressedLen - totalRead);
                if (n == 0)
                    break;
                totalRead += n;
            }
            if (totalRead != uncompressedLen || deflate.ReadByte() != -1)
            {
                error = "decompressed snapshot length mismatch";
                return false;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            error = $"snapshot decompression failed ({ex.Message})";
            return false;
        }

        VmapDocument doc;
        try
        {
            doc = VmapText.Read(Utf8NoBom.GetString(rawUtf8));
        }
        catch (Exception ex)
        {
            error = $"snapshot .vmap parse failed ({ex.Message})";
            return false;
        }

        string actualHash = VmapBuildCache.ComputeDocumentHash(doc);
        if (!string.Equals(actualHash, docHash, StringComparison.Ordinal))
        {
            error = $"snapshot document hash mismatch (expected {docHash[..Math.Min(12, docHash.Length)]}, got {actualHash[..Math.Min(12, actualHash.Length)]})";
            return false;
        }

        snapshot = new VmapCoEditSnapshot
        {
            Document = doc,
            Revision = revision,
            AssignedClientId = assignedClientId,
            DocumentHash = docHash,
        };
        return true;
    }
}

/// <summary>Result of feeding one received <c>EditorOp</c> line into <see cref="VmapCoEditGuestState"/>.</summary>
public readonly record struct VmapCoEditReceiveOutcome(
    bool Applied,
    bool Buffered,
    bool DuplicateIgnored,
    bool NeedsResync,
    bool TouchedBrushes,
    bool TouchedBlend,
    bool TouchedBlocks,
    bool TouchedDecor,
    string? Error);

/// <summary>
/// Guest-side state machine for C2 (authoritative document handshake, pre-snapshot op buffering, ordered replay,
/// and sequence-gap resync) and C3 (guest-local undo/redo label stacks synchronized with server echoes).
/// Completely Godot-free so full multi-peer host/guest scenarios run deterministically in xUnit.
/// </summary>
public sealed class VmapCoEditGuestState
{
    public const int MaxBufferedOpsBeforeSnapshot = 512;
    public const int MaxLocalHistoryEntries = 256;

    private readonly List<string> _bufferedBeforeSnapshot = new();
    private readonly List<LocalHistoryItem> _localUndo = new();
    private readonly List<LocalHistoryItem> _localRedo = new();

    private readonly record struct LocalHistoryItem(long Revision, string Label);

    /// <summary>True once the guest has received and loaded a valid authoritative C2 snapshot from the host.</summary>
    public bool IsSynced { get; private set; }

    /// <summary>Latest server revision applied to this guest's document.</summary>
    public long AppliedRevision { get; private set; }

    /// <summary>Client ID assigned to this guest by the server during the C2 handshake.</summary>
    public int LocalClientId { get; private set; }

    /// <summary>Document hash verified on the most recently received C2 snapshot.</summary>
    public string LastSnapshotHash { get; private set; } = string.Empty;

    /// <summary>Number of ops buffered while awaiting the initial C2 snapshot.</summary>
    public int BufferedOpCount => _bufferedBeforeSnapshot.Count;

    public bool CanUndoEdit => IsSynced && _localUndo.Count > 0;
    public bool CanRedoEdit => IsSynced && _localRedo.Count > 0;
    public int LocalUndoCount => _localUndo.Count;
    public int LocalRedoCount => _localRedo.Count;
    public string? UndoEditLabel => _localUndo.Count > 0 ? _localUndo[^1].Label : null;
    public string? RedoEditLabel => _localRedo.Count > 0 ? _localRedo[^1].Label : null;

    /// <summary>Guest-local personal history rows (oldest first) for <c>editor_history</c> (backlog C3).</summary>
    public IReadOnlyList<VmapEditSession.HistoryStep> LocalHistory()
    {
        var rows = new List<VmapEditSession.HistoryStep>(_localUndo.Count + _localRedo.Count);
        for (int i = 0; i < _localUndo.Count; i++)
            rows.Add(new VmapEditSession.HistoryStep(_localUndo[i].Label, i == _localUndo.Count - 1, false));
        for (int i = _localRedo.Count - 1; i >= 0; i--)
            rows.Add(new VmapEditSession.HistoryStep(_localRedo[i].Label, false, true));
        return rows;
    }

    /// <summary>Reset to unsynced state (e.g. when requesting a fresh resync or joining a new editor match).</summary>
    public void Reset()
    {
        IsSynced = false;
        AppliedRevision = 0;
        LocalClientId = 0;
        LastSnapshotHash = string.Empty;
        _bufferedBeforeSnapshot.Clear();
        _localUndo.Clear();
        _localRedo.Clear();
    }

    /// <summary>
    /// Install an authoritative C2 snapshot as the guest's live <see cref="VmapEditSession"/> and replay any
    /// buffered ops whose revision is strictly newer than <see cref="VmapCoEditSnapshot.Revision"/>.
    /// </summary>
    public VmapEditSession InstallSnapshot(
        VmapCoEditSnapshot snapshot,
        out int replayedOpCount,
        out bool needsResync)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var session = new VmapEditSession(snapshot.Document);
        IsSynced = true;
        AppliedRevision = snapshot.Revision;
        LocalClientId = snapshot.AssignedClientId;
        LastSnapshotHash = snapshot.DocumentHash;
        _localUndo.Clear();
        _localRedo.Clear();

        replayedOpCount = 0;
        needsResync = false;

        if (_bufferedBeforeSnapshot.Count > 0)
        {
            List<string> pending = new(_bufferedBeforeSnapshot);
            _bufferedBeforeSnapshot.Clear();

            for (int i = 0; i < pending.Count; i++)
            {
                VmapCoEditReceiveOutcome outcome = ReceiveWireLine(pending[i], session);
                if (outcome.NeedsResync)
                {
                    needsResync = true;
                    break;
                }
                if (outcome.Applied)
                    replayedOpCount++;
            }
        }

        return session;
    }

    /// <summary>
    /// Process one wire line arrived over <c>NetControl.EditorOp</c> (either a sequenced <c>@v1</c> envelope or
    /// a legacy raw <see cref="VmapOpWire"/> line).
    /// </summary>
    public VmapCoEditReceiveOutcome ReceiveWireLine(string rawLine, VmapEditSession? session)
    {
        if (string.IsNullOrWhiteSpace(rawLine))
            return new VmapCoEditReceiveOutcome(false, false, false, false, false, false, false, false, "empty wire line");

        if (!IsSynced || session is null)
        {
            if (_bufferedBeforeSnapshot.Count >= MaxBufferedOpsBeforeSnapshot)
            {
                _bufferedBeforeSnapshot.Clear();
                return new VmapCoEditReceiveOutcome(false, false, false, NeedsResync: true, false, false, false, false, "pre-snapshot op buffer overflow");
            }
            _bufferedBeforeSnapshot.Add(rawLine);
            return new VmapCoEditReceiveOutcome(false, Buffered: true, false, false, false, false, false, false, null);
        }

        bool hasEnvelope = VmapCoEditEnvelope.TryParse(rawLine, out VmapCoEditEnvelope env);
        string opLine = hasEnvelope ? env.OpLine : rawLine;

        if (hasEnvelope)
        {
            if (env.Revision <= AppliedRevision)
            {
                return new VmapCoEditReceiveOutcome(false, false, DuplicateIgnored: true, false, false, false, false, false, null);
            }
            if (env.Revision > AppliedRevision + 1)
            {
                return new VmapCoEditReceiveOutcome(
                    false, false, false, NeedsResync: true, false, false, false, false,
                    $"sequence gap: expected rev {AppliedRevision + 1}, received rev {env.Revision}");
            }
        }

        IVmapOp? op = VmapOpWire.Deserialize(opLine, session.Document);
        if (op is null)
        {
            return new VmapCoEditReceiveOutcome(
                false, false, false, NeedsResync: true, false, false, false, false,
                "could not decode replicated op");
        }

        if (!session.ApplyReplicated(op))
        {
            return new VmapCoEditReceiveOutcome(
                false, false, false, NeedsResync: true, false, false, false, false,
                $"replicated op '{op.Describe()}' failed to apply — document diverged from server");
        }

        if (hasEnvelope)
        {
            AppliedRevision = env.Revision;
            UpdateLocalHistoryFromEnvelope(env, op);
        }

        bool touchedBlend = op is PaintBlendOp or SetBlendRegionOp;
        return new VmapCoEditReceiveOutcome(
            Applied: true,
            Buffered: false,
            DuplicateIgnored: false,
            NeedsResync: false,
            TouchedBrushes: session.LastTransitionTouchedBrushes,
            TouchedBlend: touchedBlend,
            TouchedBlocks: session.LastTransitionTouchedBlocks,
            TouchedDecor: session.LastTransitionTouchedDecor,
            Error: null);
    }

    private void UpdateLocalHistoryFromEnvelope(VmapCoEditEnvelope env, IVmapOp op)
    {
        if (LocalClientId <= 0 || env.AuthorClientId != LocalClientId)
            return;

        string label = string.IsNullOrWhiteSpace(env.Label) ? op.Describe() : env.Label;

        switch (env.Action)
        {
            case VmapCoEditAction.Apply:
                _localUndo.Add(new LocalHistoryItem(env.Revision, label));
                if (_localUndo.Count > MaxLocalHistoryEntries)
                    _localUndo.RemoveAt(0);
                _localRedo.Clear();
                break;

            case VmapCoEditAction.Undo:
                if (_localUndo.Count > 0)
                {
                    LocalHistoryItem item = _localUndo[^1];
                    _localUndo.RemoveAt(_localUndo.Count - 1);
                    _localRedo.Add(new LocalHistoryItem(env.Revision, item.Label));
                    if (_localRedo.Count > MaxLocalHistoryEntries)
                        _localRedo.RemoveAt(0);
                }
                else
                {
                    _localRedo.Add(new LocalHistoryItem(env.Revision, label));
                }
                break;

            case VmapCoEditAction.Redo:
                if (_localRedo.Count > 0)
                {
                    LocalHistoryItem item = _localRedo[^1];
                    _localRedo.RemoveAt(_localRedo.Count - 1);
                    _localUndo.Add(new LocalHistoryItem(env.Revision, item.Label));
                    if (_localUndo.Count > MaxLocalHistoryEntries)
                        _localUndo.RemoveAt(0);
                }
                else
                {
                    _localUndo.Add(new LocalHistoryItem(env.Revision, label));
                }
                break;

            case VmapCoEditAction.Sync:
                break;
        }
    }
}
