using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Hud;
using VortexArena.Common.Services;
using VortexArena.Engine.Console;
using VortexArena.Engine.Simulation;
using VortexArena.Game.Menu;
using VortexArena.Game.Text;

namespace VortexArena.Game.Hud;

/// <summary>
/// In-HUD chat history — faithful port of Base/.../qcsrc/client/hud/panel/chat.qc (HUD panel #12) and
/// DarkPlaces <c>console.c</c> (<c>Con_DrawNotifyRect</c>):
/// <list type="bullet">
///   <item>Strips DarkPlaces chat control prefixes (<c>\x01</c>/<c>\x02</c>/<c>\x03</c>/<c>\r</c>) defensively so
///         control bytes never draw as stray glyphs.</item>
///   <item>Word-wraps long lines with <c>"^3 ... "</c> continuation while preserving active <c>^N</c>/<c>^xRGB</c>
///         colors across wrapped rows.</item>
///   <item>Retains up to <see cref="MaxStored"/> lines even after <c>con_chattime</c> expires so holding
///         <c>+con_chat_maximize</c> (<c>U</c>) expands the chat area to full height with a readable backdrop
///         and mouse-wheel / PgUp / PgDn scrollback.</item>
///   <item>Renders sample lines in <c>_hud_configure 1</c> and clamps to the bottom 20% during MapVote.</item>
///   <item>Exposes <see cref="GetPromptAnchorRect"/> so <see cref="ChatPrompt"/> anchors directly below the
///         chat lines in the bottom-left corner, matching Xonotic.</item>
/// </list>
/// </summary>
public partial class ChatPanel : HudPanel
{
    /// <summary>Engine cvar default (QC <c>con_chattime</c>): seconds a line shows before fading. 0 = forever.</summary>
    public const float DefaultChatTime = 30f;

    /// <summary>Engine cvar default (<c>xonotic-client.cfg</c> <c>con_chatsize 10</c>): per-line font size in virtual units.</summary>
    public const float DefaultChatSize = 10f;

    /// <summary>Tail of the display window spent fading the line out (engine-style soft expiry), in seconds.</summary>
    private const float FadeTime = 1f;

    /// <summary>Retained chat scrollback capacity (kept even after <c>con_chattime</c> for <c>+con_chat_maximize</c>).</summary>
    private const int MaxStored = 200;

    /// <summary>Hard cap on a single stored line's character length.</summary>
    private const int MaxLineChars = 1024;

    /// <summary>Hard cap on how many rows a single <see cref="AddLine"/> call may contribute.</summary>
    private const int MaxLinesPerAdd = 128;

    /// <summary>Seconds after leaving maximized chat before manual scroll offset resets to bottom (QC <c>chat.qc</c>).</summary>
    private const double ScrollResetDelay = 3.0;

    // Oldest first, newest last (we render bottom-up so the newest sits at the panel's bottom edge). [T78] The store
    // (ordering of backdated replay lines, the recorded tag, expiry) is the Godot-free ChatLineLog.
    private readonly ChatLineLog _lines = new(MaxStored);

    // Maximized chat scrollback state (+con_chat_maximize / U key).
    private float _scrollRows;
    private double _maximizedClosedAt = double.NegativeInfinity;
    private bool _wasMaximized;
    private bool _wasMapVote;

    /// <summary>QC <c>con_chattime</c> (engine cvar): seconds before a line fades; 0 = infinite. Read live.</summary>
    private float ChatTime => CurrentChatTime;

    /// <summary>Rebuild even partially faded lines. Zero retains the unlimited-history setting.</summary>
    internal static float CurrentRebuildWindow
    {
        get
        {
            float hold = CurrentChatTime;
            return hold > 0f ? hold + FadeTime : hold;
        }
    }

    public static float CurrentChatTime => GlobalF("con_chattime", DefaultChatTime);

    /// <summary>Set by <see cref="Hud"/> each frame from <c>MapVote.Visible</c> so chat clamps cleanly below the ballot.</summary>
    public bool MapVoteActive { get; set; }

    /// <summary>True while <c>+con_chat_maximize</c> (<c>_con_chat_maximized 1</c>) is active.</summary>
    public bool IsMaximized => GlobalF("_con_chat_maximized", 0f) != 0f;

    private float ChatSize => GlobalF("con_chatsize", DefaultChatSize);

    /// <summary>QC <c>con_chatsound</c>: whether incoming chat messages play the talk/talk2 sound.</summary>
    public static bool ChatSoundEnabled => GlobalF("con_chatsound", 1f) != 0f;

    /// <summary>Whether the chime plays when another player writes <c>@you</c> (<c>con_chatsound 0</c> silences it too).</summary>
    public static bool MentionSoundEnabled => ChatSoundEnabled && GlobalF("con_chatsound_mention", 1f) != 0f;

    /// <summary>The chime of a mention, when <c>con_chatsound_mention_file</c> names none.</summary>
    public const string DefaultMentionSound = "misc/increasevalue.wav";

    /// <summary>Current font height in device pixels (shared with <see cref="ChatPrompt"/> for visual parity).</summary>
    public int CurrentFontPx => ResolveFontPx();

    /// <summary>Scroll maximized chat history upward (+delta) or downward (-delta) by visual rows.</summary>
    public void ScrollMaximized(float deltaRows)
    {
        if (!IsMaximized) return;
        _scrollRows = Mathf.Max(0f, _scrollRows + deltaRows);
        QueueRedraw();
    }

    /// <summary>
    /// Push one chat line into the history (QC the engine's chat ring, fed by <c>Cmd_AddCommand("chat")</c> /
    /// the <c>chat</c> notification path). The text may carry Xonotic <c>^N</c> color codes (e.g. a
    /// team-colored sender name, the spectator channel prefix). Empty input is ignored. The line fades out
    /// after <c>con_chattime</c> and is dropped; the panel self-blanks once the ring is empty.
    /// <paramref name="mentionsMe"/>: the line calls for the local player and gets a tinted band.
    /// </summary>
    public void AddLine(string text, bool mentionsMe = false) => AddLine(text, 0.0, recorded: false, mentionsMe: mentionsMe);

    /// <summary>
    /// [T78] Push a line that was said <paramref name="ageSeconds"/> ago (a demo seek's rebuild window re-adds the
    /// recorded chat of the last seconds, each line as far into its fade as it was on first playback), optionally
    /// tagged as <paramref name="recorded"/> demo chat so <see cref="ClearRecorded"/> can drop exactly those.
    /// Lines stay in arrival order; a rebuild arrives oldest first, after the seek cleared the recorded ones.
    /// </summary>
    public void AddLine(string text, double ageSeconds, bool recorded, bool mentionsMe = false)
    {
        if (string.IsNullOrEmpty(text)) return;
        _addAge = double.IsFinite(ageSeconds) ? System.Math.Max(0.0, ageSeconds) : 0.0;
        _addRecorded = recorded;

        bool added = false;
        if (text.IndexOf('\n') < 0)
        {
            added |= TryAddRow(text, mentionsMe);
        }
        else
        {
            string[] rows = text.Split('\n', MaxLinesPerAdd + 1);
            int count = Mathf.Min(rows.Length, MaxLinesPerAdd);
            for (int i = 0; i < count; i++)
                added |= TryAddRow(rows[i], mentionsMe);
        }

        if (!added) return;

        _lines.Trim();

        QueueRedraw();
    }

    private bool TryAddRow(string raw, bool mentionsMe)
    {
        if (string.IsNullOrEmpty(raw)) return false;
        string cleaned = ChatFormatting.ParseMessage(raw).Text;
        if (cleaned.Length == 0) return false;
        if (cleaned.Length > MaxLineChars)
            cleaned = cleaned.Substring(0, MaxLineChars);
        // Kept time-ordered by the log: a backdated rebuild line goes in after
        // the last line that is not newer than it, which for an ordinary line (age 0) is the end.
        _lines.Add(cleaned, _addAge, _addRecorded, mentionsMe);
        return true;
    }

    // [T78] The age / recorded tag of the AddLine call in progress (TryAddRow stamps every row it splits off).
    private double _addAge;
    private bool _addRecorded;

    /// <summary>[T78] Drop only the recorded demo chat (a replay seek: the recorded lines belong to the old instant;
    /// the replay session's own prints — someone typing in the replay, join notices — do not).</summary>
    public void ClearRecorded()
    {
        if (_lines.ClearRecorded())
            QueueRedraw();
    }

    /// <summary>Drop every chat line (e.g. on disconnect / map change). The panel then draws nothing.</summary>
    public void ClearAll()
    {
        _scrollRows = 0f;
        if (_lines.Clear())
            QueueRedraw();
    }

    /// <summary>Holding <c>+con_chat_maximize</c> forces chat visible even if <c>hud_panel_chat</c> is 0 (QC <c>chat.qc</c>).</summary>
    public override bool ResolveVisible(in HudShowContext ctx)
    {
        if (IsMaximized) return true;
        return base.ResolveVisible(ctx);
    }

    public override bool HasVisibleContent =>
        IsMaximized || IsConfiguring || HasUnexpiredLine();

    private bool HasUnexpiredLine()
    {
        if (_lines.Count == 0) return false;
        float life = ChatTime;
        if (life <= 0f) return true;
        double cutoff = _lines.Now - (life + FadeTime);
        return _lines[_lines.Count - 1].Time > cutoff;
    }

    private float _nrFgA = -1f, _nrBgA = -1f;
    private Vector2 _nrSize;
    private bool _nrMax, _nrVote, _nrCfg, _nrPrompt;
    private float _nrScroll;
    private int _nrCount;

    public override bool NeedsRedraw()
    {
        bool max = IsMaximized;
        bool vote = MapVoteActive;
        bool cfg = IsConfiguring;
        bool prompt = ChatPrompt.IsOpen;

        if (max || vote)
            SyncDynamicRect();

        if (max != _nrMax || vote != _nrVote || cfg != _nrCfg || prompt != _nrPrompt
            || !Mathf.IsEqualApprox(_scrollRows, _nrScroll) || _lines.Count != _nrCount
            || LiveFgAlpha != _nrFgA || LiveBgAlpha != _nrBgA || Size2 != _nrSize)
        {
            _nrMax = max;
            _nrVote = vote;
            _nrCfg = cfg;
            _nrPrompt = prompt;
            _nrScroll = _scrollRows;
            _nrCount = _lines.Count;
            _nrFgA = LiveFgAlpha;
            _nrBgA = LiveBgAlpha;
            _nrSize = Size2;
            return true;
        }

        if (max || cfg || _lines.Count == 0)
            return false;

        float life = ChatTime;
        if (life > 0f)
        {
            double fadeStart = _lines.Now - life;
            double fadeEnd = _lines.Now - (life + FadeTime);
            for (int i = _lines.Count - 1; i >= 0; i--)
            {
                double t = _lines[i].Time;
                if (t <= fadeStart && t >= fadeEnd - 0.1)
                    return true;
                if (t < fadeEnd - 0.1)
                    break;
            }
        }
        return false;
    }

    public override void DriveFrame(double delta)
    {
        _lines.Advance(delta);

        bool max = IsMaximized;
        bool vote = MapVoteActive;

        // Track maximize exit so scroll offset resets 3s after releasing U (QC chat.qc).
        if (_wasMaximized && !max)
            _maximizedClosedAt = _lines.Now;
        if (!max && _scrollRows > 0f && _lines.Now - _maximizedClosedAt >= ScrollResetDelay)
            _scrollRows = 0f;

        if (max != _wasMaximized || vote != _wasMapVote)
        {
            _wasMaximized = max;
            _wasMapVote = vote;
            SyncDynamicRect();
            QueueRedraw();
        }
    }

    private void SyncDynamicRect()
    {
        Vector2 vp = GetViewportRect().Size;
        if (vp.X <= 0f || vp.Y <= 0f) return;

        Rect2 eff = ComputeEffectiveRect(vp, IsMaximized, MapVoteActive);
        Position = eff.Position;
        Size = eff.Size;
    }

    private Rect2 ComputeEffectiveRect(Vector2 vp, bool maximized, bool mapVote)
    {
        Vector2 pos = Cfg.PosPx;
        Vector2 sz = Cfg.SizePx;

        if (maximized)
        {
            // Keep the bottom aligned with the chat panel's own bottom edge so maximized history never
            // spills over the bottom-center Ammo/Health HUD, expanding upward toward the top of the screen.
            float bottom = Mathf.Clamp(pos.Y + sz.Y, vp.Y * 0.45f, vp.Y - 40f);
            float top = Mathf.Max(14f, vp.Y * 0.04f);
            float width = Mathf.Clamp(Mathf.Max(sz.X, vp.X * 0.46f), 260f, vp.X - pos.X - 16f);
            return new Rect2(pos.X, top, width, Mathf.Max(120f, bottom - top));
        }

        if (mapVote && !IsConfiguring)
        {
            // QC chat.qc: during map vote, clamp chat near the bottom edge at <= 20% screen height.
            float h = Mathf.Min(sz.Y, vp.Y * 0.20f);
            int fontPx = ResolveFontPx();
            float promptReserve = fontPx + 18f;
            float y = Mathf.Max(8f, vp.Y - h - promptReserve);
            return new Rect2(pos.X, y, sz.X, h);
        }

        return new Rect2(pos, sz);
    }

    /// <summary>
    /// Compute the screen-space anchor rectangle for <see cref="ChatPrompt"/> so <c>say:</c> / <c>say_team:</c>
    /// sits at the bottom edge of the bottom-left chat area (with chat lines shifting up above it while open),
    /// matching DarkPlaces <c>Con_DrawNotifyRect</c> and never overlapping the bottom-center Ammo/Health HUD.
    /// </summary>
    public Rect2 GetPromptAnchorRect(Vector2 viewport)
    {
        if (viewport.X <= 0f || viewport.Y <= 0f)
            return ComputeFallbackPromptRect(new Vector2(1280f, 720f));

        Rect2 chatRect = ComputeEffectiveRect(viewport, IsMaximized, MapVoteActive);
        int fontPx = ResolveFontPx();
        float boxH = fontPx + 10f;
        float x = Mathf.Clamp(chatRect.Position.X, 4f, Mathf.Max(4f, viewport.X - 240f));
        float w = Mathf.Clamp(chatRect.Size.X, 240f, viewport.X - x - 8f);
        float y = chatRect.End.Y - boxH;
        y = Mathf.Clamp(y, 6f, Mathf.Max(6f, viewport.Y - boxH - 6f));
        return new Rect2(Mathf.Round(x), Mathf.Round(y), Mathf.Round(w), Mathf.Round(boxH));
    }

    /// <summary>Fallback anchor computed directly from <c>hud_panel_chat_pos/_size</c> cvars when no <see cref="ChatPanel"/> is mounted.</summary>
    public static Rect2 ComputeFallbackPromptRect(Vector2 viewport)
    {
        HudLayoutDefaults.Entry def = HudLayoutDefaults.For("chat");
        Vector2 posF = ParseVec2Static(MenuState.Cvars.GetString("hud_panel_chat_pos"), def.Pos);
        Vector2 sizeF = ParseVec2Static(MenuState.Cvars.GetString("hud_panel_chat_size"), def.Size);

        float chatSize = MenuState.Cvars.GetFloat("con_chatsize");
        if (!(chatSize > 0f)) chatSize = DefaultChatSize;
        int fontPx = Mathf.Clamp(Mathf.RoundToInt(chatSize * DpText.PixelsPerUnit), 8, 64);
        float boxH = fontPx + 10f;

        float x = Mathf.Clamp(posF.X * viewport.X, 4f, Mathf.Max(4f, viewport.X - 240f));
        float w = Mathf.Clamp(sizeF.X * viewport.X, 240f, viewport.X - x - 8f);
        float y = (posF.Y + sizeF.Y) * viewport.Y - boxH;
        y = Mathf.Clamp(y, 6f, Mathf.Max(6f, viewport.Y - boxH - 6f));
        return new Rect2(Mathf.Round(x), Mathf.Round(y), Mathf.Round(w), Mathf.Round(boxH));
    }

    private static Vector2 ParseVec2Static(string raw, Vector2 fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        string[] parts = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2
            && float.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float x)
            && float.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float y))
            return new Vector2(x, y);
        return fallback;
    }

    // console.c Con_DrawNotifyRect(CON_MASK_CHAT, ...): the engine draws chat in FONT_CHAT, not the HUD's font.
    protected override int DefaultFont => DpText.Chat;

    protected override void DrawPanel()
    {
        bool maximized = IsMaximized;
        bool configuring = IsConfiguring;

        Vector2 vp = GetViewportRect().Size;
        if (vp.X > 0f && vp.Y > 0f)
        {
            Rect2 eff = ComputeEffectiveRect(vp, maximized, MapVoteActive);
            if (!Position.IsEqualApprox(eff.Position) || !Size.IsEqualApprox(eff.Size))
            {
                Position = eff.Position;
                Size = eff.Size;
            }
        }

        Vector2 drawSize = Size;
        if (drawSize.X <= 4f || drawSize.Y <= 4f)
            return;

        if (!maximized && !configuring && !HasUnexpiredLine())
            return;

        int fontPx = ResolveFontPx();
        float rowH = fontPx + 2.5f;
        float padding = maximized ? Mathf.Max(8f, Cfg.Padding) : Cfg.Padding;

        if (maximized)
        {
            float bgA = Mathf.Clamp(0.80f * Mathf.Max(0.4f, LiveFgAlpha), 0.35f, 0.90f);
            DrawRect(new Rect2(Vector2.Zero, drawSize), new Color(0.03f, 0.06f, 0.11f, bgA));
            DrawRect(new Rect2(0.5f, 0.5f, drawSize.X - 1f, drawSize.Y - 1f),
                new Color(0.28f, 0.72f, 0.98f, 0.55f * bgA), false, 1.25f);
        }
        else
        {
            DrawBackgroundRect(new Rect2(Vector2.Zero, drawSize), LiveBgAlpha);
        }

        float headerH = 0f;
        if (maximized)
        {
            int hdrFs = Mathf.Clamp(fontPx - 1, 9, 15);
            headerH = hdrFs + 10f;
            DrawRect(new Rect2(1f, 1f, drawSize.X - 2f, headerH), new Color(0.07f, 0.14f, 0.24f, 0.72f));
            string hdr = _scrollRows > 0.5f
                ? $"Chat history  (scrolled +{Mathf.RoundToInt(_scrollRows)}  •  Wheel / PgUp / PgDn)"
                : "Chat history  (Wheel / PgUp / PgDn to scroll)";
            DrawText(new Vector2(padding, 4f), hdr, new Color(0.75f, 0.88f, 1f, 0.9f), hdrFs);
        }

        float innerW = drawSize.X - padding * 2f;
        float topY = padding + headerH;
        float bottomLimitY = drawSize.Y - padding;
        if (!configuring && ChatPrompt.IsOpen)
        {
            if (vp.X > 0f && vp.Y > 0f)
            {
                Rect2 promptRect = GetPromptAnchorRect(vp);
                float promptH = Mathf.Max(promptRect.Size.Y, fontPx + 10f);
                float promptTop = promptRect.Position.Y;
                if (promptTop + promptH > vp.Y - 4f)
                    promptTop = Mathf.Max(4f, vp.Y - promptH - 4f);
                bottomLimitY = Mathf.Min(bottomLimitY, promptTop - Position.Y - 6f);
            }
            else
            {
                bottomLimitY -= (fontPx + 16f);
            }
        }
        float innerH = bottomLimitY - topY;
        if (innerW <= 8f || innerH <= rowH * 0.5f)
            return;

        int maxRows = Mathf.Max(1, Mathf.FloorToInt(innerH / rowH));

        // HUD configure-mode preview (QC chat.qc): draw sample lines so sizing/placement is crystal clear.
        if (configuring)
        {
            float sampleAlpha = Mathf.Max(0.35f, LiveFgAlpha);
            float baseY = topY + innerH;
            int rowsToDraw = Mathf.Min(maxRows, 6);
            for (int r = 0; r < rowsToDraw; r++)
            {
                float y = baseY - rowH * (r + 1);
                if (y < topY - 0.5f) break;
                DrawChatRow("^3Player^7: This is the chat area.", new Vector2(padding, y), innerW, fontPx, sampleAlpha);
            }
            return;
        }

        // Build wrapped visual rows (oldest -> newest) for visible lines.
        float life = maximized ? 0f : ChatTime;
        var visualRows = new List<(string Text, float Alpha, bool MentionsMe)>(Math.Min(MaxStored * 2, 256));
        for (int i = 0; i < _lines.Count; i++)
        {
            ChatLineLog.Line ln = _lines[i];
            float a = maximized ? Mathf.Max(0.85f, LiveFgAlpha) : LineAlpha(ln, life);
            if (a <= 0.01f) continue;

            List<string> wrapped = ChatFormatting.WrapColorCodedLines(ln.Text, innerW, s => MeasureText(s, fontPx));
            for (int w = 0; w < wrapped.Count; w++)
                visualRows.Add((wrapped[w], a, ln.MentionsMe));
        }

        if (visualRows.Count == 0)
            return;

        int maxScroll = Math.Max(0, visualRows.Count - maxRows);
        int scroll = maximized ? Math.Clamp(Mathf.RoundToInt(_scrollRows), 0, maxScroll) : 0;
        if (maximized && _scrollRows > maxScroll)
            _scrollRows = maxScroll;

        int endIdx = visualRows.Count - 1 - scroll;
        float bottomY = topY + innerH;
        int drawn = 0;

        for (int idx = endIdx; idx >= 0 && drawn < maxRows; idx--)
        {
            float y = bottomY - rowH * (drawn + 1);
            if (y < topY - 0.5f) break;

            var (rowText, alpha, mentionsMe) = visualRows[idx];
            if (mentionsMe)
            {
                Color gold = HudText.ResolveColorTag(ChatMentions.LocalColor, Colors.White);
                DrawRect(new Rect2(padding - 3f, y, innerW + 6f, rowH), new Color(gold, 0.15f * alpha));
                DrawRect(new Rect2(padding - 3f, y, 2f, rowH), new Color(gold, 0.9f * alpha));
            }
            DrawChatRow(rowText, new Vector2(padding, y), innerW, fontPx, alpha);
            drawn++;
        }
    }

    private float LineAlpha(in ChatLineLog.Line ln, float life)
    {
        float a = 1f;
        if (life > 0f)
        {
            double age = _lines.Now - ln.Time;
            if (age >= life)
                a = Mathf.Clamp(1f - (float)(age - life) / FadeTime, 0f, 1f);
        }
        return a * LiveFgAlpha;
    }

    private void DrawChatRow(string text, Vector2 pos, float maxWidth, int fontPx, float alpha)
    {
        var baseColor = new Color(1f, 1f, 1f, alpha);
        List<HudText.Run> runs = HudText.Parse(text, baseColor);
        if (runs.Count == 0) return;

        float x = pos.X;
        float limit = pos.X + maxWidth;
        foreach (HudText.Run r in runs)
        {
            if (x >= limit) break;
            Color c = r.Color;
            c.A = r.Color.A * alpha / Mathf.Max(0.0001f, baseColor.A);

            string piece = r.Text;
            float w = MeasureText(piece, fontPx);
            if (x + w > limit)
            {
                piece = TruncateToWidth(piece, limit - x, fontPx);
                if (piece.Length > 0)
                    DrawText(new Vector2(x, pos.Y), piece, c, fontPx);
                break;
            }

            DrawText(new Vector2(x, pos.Y), piece, c, fontPx);
            x += w;
        }
    }

    private static string TruncateToWidth(string text, float maxWidth, int fontPx)
    {
        if (maxWidth <= 0f || string.IsNullOrEmpty(text)) return "";
        int lo = 0, hi = text.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (MeasureText(text.Substring(0, mid), fontPx) <= maxWidth) lo = mid;
            else hi = mid - 1;
        }
        return lo > 0 ? text.Substring(0, lo) : "";
    }

    private int ResolveFontPx()
    {
        float size = ChatSize;
        if (!(size > 0f)) size = DefaultChatSize;
        float scaled = size * DpText.PixelsPerUnit;
        if (!float.IsFinite(scaled)) scaled = DefaultChatSize;
        int px = Mathf.RoundToInt(scaled);
        return Mathf.Clamp(px, 8, 64);
    }

    /// <summary>Register engine chat cvars (invoked by <see cref="HudConfig"/> via reflection).</summary>
    public static void RegisterDefaults(CvarService c)
    {
        if (c is null) return;
        const CvarFlags save = CvarFlags.Save;
        c.Register("con_chatsize", "10", save);
        c.Register("con_chattime", "30", save);
        c.Register("con_chatsound", "1", save);
        c.Register("con_chatsound_file", "misc/talk.wav", save);
        c.Register("con_chatsound_team_file", "misc/talk2.wav", save);
        c.Register("con_chatsound_team_mask", "40", save);
        c.Register("con_chatsound_mention", "1", save, "play a chime when another player writes @ and your name in chat (needs con_chatsound)");
        c.Register("con_chatsound_mention_file", DefaultMentionSound, save, "the sound to play when another player mentions you in chat");
        c.Register("_con_chat_maximized", "0", CvarFlags.None);
    }
}
