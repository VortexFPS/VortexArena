using System.Collections.Generic;
using Godot;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;

namespace VortexArena.Game.Hud;

/// <summary>
/// Kill feed — faithful port of Base/.../qcsrc/client/hud/panel/notify.qc (HUD panel #4, <c>HUD_Notify</c>).
/// The QC version keeps a ring of the most-recent obituary lines, each
/// "<c>attacker [weapon/death icon] victim</c>", pushed by <c>HUD_Notify_Push(icon, attacker, victim)</c>
/// from the MSG_INFO notification path, and fades each line out independently after
/// <c>hud_panel_notify_time</c> over <c>hud_panel_notify_fadetime</c>. This port reproduces the same ring +
/// per-line fade + layout:
/// <list type="bullet">
///   <item>The drawable <b>entry count</b> is derived from the panel aspect each frame —
///         <c>bound(1, floor(MAX * size.y/size.x), MAX)</c> — exactly like the QC (a tall panel shows more
///         lines, a wide one fewer).</item>
///   <item>The weapon/death icon sits <b>between</b> attacker and victim, horizontally centered, sized
///         <c>vec2(icon_aspect, 1) * entry_height</c> (<c>hud_panel_notify_icon_aspect</c>).</item>
///   <item>The attacker name is right-aligned to the left half, the victim name left-aligned to the right
///         half; both are <b>team-/^N-colored</b> via <see cref="HudText"/> and shortened to the half width.</item>
///   <item><c>hud_panel_notify_flip</c> orders lines top-down (newest at top) vs bottom-up (newest at bottom).</item>
///   <item>Body text scales with the panel via <c>0.5 * entry_height * hud_panel_notify_fontsize</c>
///         (luma <c>_fontsize 0.8</c>).</item>
/// </list>
///
/// Pipeline: the notification/net layer calls <see cref="Push"/> with attacker/victim names (which may carry
/// <c>^N</c>/<c>^xRGB</c> color codes) and an icon name, or <see cref="PushDeath"/> with the resolved MSG_INFO
/// death <see cref="Notification"/> (its <see cref="Notification.Icon"/> is the QC kill-notify icon, e.g.
/// <c>notify_death</c>, <c>notify_selfkill</c>, <c>weaponvortex</c>). The icon is resolved to a texture via
/// <see cref="TextureCache"/> (kill-notify art under <c>gfx/hud/&lt;skin&gt;/&lt;icon&gt;</c>, default-skin
/// fallback); when it is missing we fall back to a "»" separator glyph so the line is never broken.
/// </summary>
public partial class NotifyPanel : HudPanel
{
    /// <summary>QC <c>NOTIFY_MAX_ENTRIES</c> — the ring capacity (max lines ever kept/shown).</summary>
    private const int MaxEntries = 10;

    /// <summary>QC <c>NOTIFY_ICON_MARGIN</c> — gap between the centered icon and each name, as a fraction of
    /// the panel width.</summary>
    private const float IconMargin = 0.02f;

    /// <summary>Luma default for <c>hud_panel_notify_time</c> — how long a line stays fully opaque (seconds).
    /// Kept as a public constant for back-compat; the live value is read from the cvar each frame.</summary>
    public const float HoldTime = 10f;

    /// <summary>Luma default for <c>hud_panel_notify_fadetime</c> — fade-out duration after the hold.</summary>
    private const float FadeTime = 3f;

    private sealed class Entry
    {
        public string Attacker = "";
        public string Victim = "";
        public string Icon = "";
        public string AttackerCountry = "", VictimCountry = "";
        public double Time;
    }

    /// <summary>The country to show for a player's name, or "". Asked once, when the line comes in.</summary>
    public System.Func<string, string>? CountryOf { get; set; }

    private readonly List<Entry> _entries = new();
    private double _now;
    private bool _intermission;
    private double _intermissionStartTime;

    /// <summary>
    /// True while the HUD editor is open (QC <c>autocvar__hud_configure</c>). Combined with
    /// <see cref="HudPanel.IsConfiguring"/> so both live <c>_hud_configure 1</c> and programmatic previews draw
    /// the sample rows (<c>Player N [weapon icon] Player N+1</c>, <c>notify.qc:144-150</c>).
    /// </summary>
    public bool Configuring { get; set; }

    /// <summary>Live scoreboard cross-fade alpha (0..1, QC <c>scoreboard_fade_alpha</c>). Fed by <see cref="Hud"/>.</summary>
    public float ScoreboardFade { get; set; }

    /// <summary>Live screen-space bounds of the scoreboard (QC <c>scoreboard_left/top/right/bottom</c>). Fed by <see cref="Hud"/>.</summary>
    public Rect2 ScoreboardRect { get; set; }

    /// <summary>True while in match intermission (QC <c>intermission</c>).</summary>
    public bool Intermission => _intermission;

    /// <summary>
    /// Update match intermission state (QC <c>intermission</c> / <c>intermission_time</c>, <c>notify.qc:102-103</c>).
    /// Records the panel-clock instant when intermission starts so entries fade at 2× speed.
    /// </summary>
    public void SetIntermission(bool active)
    {
        if (active == _intermission) return;
        _intermission = active;
        _intermissionStartTime = active ? _now : 0.0;
        QueueRedraw();
    }

    private bool EffectiveConfiguring => Configuring || IsConfiguring;

    private float IntermissionElapsed()
        => _intermission ? (float)System.Math.Max(0.0, _now - _intermissionStartTime) : 0f;

    /// <summary>Register the panel's behaviour-cvar defaults (luma values from hud_luma.cfg). Auto-invoked by
    /// reflection from <c>HudConfig.RegisterDefaults</c>.</summary>
    public static void RegisterDefaults(VortexArena.Engine.Simulation.CvarService c)
    {
        const VortexArena.Common.Services.CvarFlags save = VortexArena.Common.Services.CvarFlags.Save;
        c.Register("hud_panel_notify_flip", "0", save);
        c.Register("hud_panel_notify_fontsize", "0.8", save);
        c.Register("hud_panel_notify_time", "10", save);
        c.Register("hud_panel_notify_fadetime", "3", save);
        c.Register("hud_panel_notify_icon_aspect", "1", save);
        c.Register("hud_panel_notify_country", "0", save, "the country of players who chose to show one, in the list of kills: 0 = do not show it, 1 = flag at the outer end of each name, 2 = flags beside the weapon, 3 = letters at the outer end");
    }

    /// <summary>
    /// Push a kill-feed line (QC <c>HUD_Notify_Push(icon, attacker, victim)</c>). A null/empty
    /// <paramref name="attacker"/> denotes a non-kill death (suicide / environment): the victim is shown alone
    /// on the victim side (the QC swaps attacker→victim in that case; here we simply leave attacker empty and
    /// only draw the victim). Names may contain <c>^N</c>/<c>^xRGB</c> codes.
    /// </summary>
    /// <param name="ageSeconds">[T76] How long ago the line originally appeared: a replay seek rebuilds the feed
    /// from the recorded notifications of the last few seconds, and a line that was 4 s old at the target instant
    /// must be 4 s into its hold/fade, exactly as first playback showed it. 0 for a live line.</param>
    public void Push(string? attacker, string victim, string icon = "", double ageSeconds = 0)
    {
        if (string.IsNullOrEmpty(victim)) return;
        double age = double.IsFinite(ageSeconds) && ageSeconds > 0 ? ageSeconds : 0;
        _entries.Insert(0, new Entry
        {
            Attacker = attacker ?? "",
            Victim = victim,
            Icon = icon,
            AttackerCountry = string.IsNullOrEmpty(attacker) ? "" : CountryOf?.Invoke(attacker) ?? "",
            VictimCountry = CountryOf?.Invoke(victim) ?? "",
            Time = _now - age,
        });
        if (_entries.Count > MaxEntries)
            _entries.RemoveRange(MaxEntries, _entries.Count - MaxEntries);
        QueueRedraw();
    }

    /// <summary>
    /// Push a death using a MSG_INFO death <see cref="Notification"/> (carries the kill-notify
    /// <see cref="Notification.Icon"/>). The attacker/victim names come from the notification's s1/s2 args,
    /// supplied by the caller (the net layer resolves entcs names; they may carry ^N color codes).
    /// </summary>
    public void PushDeath(Notification death, string? attacker, string victim)
        => Push(attacker, victim, death?.Icon ?? "");

    /// <summary>[T76] Drop every line (a replay seek: the feed is rebuilt for the new instant right after).</summary>
    public void Clear()
    {
        if (_entries.Count == 0) return;
        _entries.Clear();
        QueueRedraw();
    }

    public override bool HasVisibleContent
        => EffectiveConfiguring || _entries.Count > 0 || (Cfg.Bg != "0" && LiveBgAlpha > 0f && ScoreboardFade < 1f);

    private float _nrFgA = -1f;
    private float _nrBgA = -1f;
    private float _nrSbFade = -1f;
    private Rect2 _nrSbRect;
    private Vector2 _nrSize;
    private bool _nrConfiguring;
    private bool _nrIntermission;
    private int _nrCount = -1;

    public override bool NeedsRedraw()
    {
        bool configuring = EffectiveConfiguring;
        bool changed = configuring != _nrConfiguring
            || _entries.Count != _nrCount
            || LiveFgAlpha != _nrFgA
            || LiveBgAlpha != _nrBgA
            || ScoreboardFade != _nrSbFade
            || ScoreboardRect != _nrSbRect
            || Size2 != _nrSize
            || _intermission != _nrIntermission;
        if (changed)
        {
            _nrConfiguring = configuring;
            _nrCount = _entries.Count;
            _nrFgA = LiveFgAlpha;
            _nrBgA = LiveBgAlpha;
            _nrSbFade = ScoreboardFade;
            _nrSbRect = ScoreboardRect;
            _nrSize = Size2;
            _nrIntermission = _intermission;
            return true;
        }
        if (configuring || _entries.Count == 0)
            return false;
        float fadeStart = NotifyPanelLayout.ComputeEffectiveHoldTime(LiveHoldTime(), _intermission, IntermissionElapsed());
        for (int i = 0; i < _entries.Count; i++)
        {
            if (_now - _entries[i].Time >= fadeStart)
                return true;
        }
        return false;
    }

    public override void DriveFrame(double delta)
    {
        // delta can be NaN/Inf on a stalled frame; never poison the clock (would freeze fades / wedge expiry).
        if (double.IsFinite(delta) && delta > 0d) _now += delta;
        if (_entries.Count == 0) return;

        // Expire fully-faded lines (QC drops them off the ring once alpha hits 0), honouring intermission 2× speed.
        float fadeStart = NotifyPanelLayout.ComputeEffectiveHoldTime(LiveHoldTime(), _intermission, IntermissionElapsed());
        float total = fadeStart + LiveFadeTime();
        int before = _entries.Count;
        _entries.RemoveAll(e => _now - e.Time >= total);
        if (_entries.Count != before) QueueRedraw();
    }

    /// <summary>Coerce a cvar-derived value to a finite, non-negative number so malformed cvars
    /// (e.g. <c>set hud_panel_notify_time nan</c> / a negative / Infinity) can never produce NaN/Inf
    /// geometry or fade math in the every-frame draw path.</summary>
    private static float Finite(float v, float fallback) =>
        float.IsFinite(v) ? Mathf.Max(0f, v) : Mathf.Max(0f, fallback);

    // QC: float fade_start = max(0, autocvar_hud_panel_notify_time);
    private float LiveHoldTime() => Finite(CvarF("time", HoldTime), HoldTime);

    // QC: float fade_time = max(0, autocvar_hud_panel_notify_fadetime);
    private float LiveFadeTime() => Finite(CvarF("fadetime", FadeTime), FadeTime);

    internal double VisibleSeconds => LiveHoldTime() + LiveFadeTime();

    protected override void DrawPanel()
    {
        bool configuring = EffectiveConfiguring;
        float holdTime = LiveHoldTime();
        float fadeTime = LiveFadeTime();
        float intermissionElapsed = IntermissionElapsed();

        bool hasEntries = _entries.Count > 0
            && NotifyPanelLayout.ComputeEntryAlpha((float)(_now - _entries[0].Time), holdTime, fadeTime,
                _intermission, intermissionElapsed) > 0f;

        // QC notify.qc:66-81 — scoreboard overlap dimming: hide when empty (minalpha 0), dim to 0.5 when
        // overlapping scoreboard, keep 1.0 when clear, blended with (1 - scoreboard_fade_alpha).
        float sbScale = NotifyPanelLayout.ComputeScoreboardAlphaScale(
            ScoreboardFade,
            hasEntries,
            configuring,
            new NotifyPanelLayout.RectF(PanelRect.Position.X, PanelRect.Position.Y, PanelRect.Size.X, PanelRect.Size.Y),
            new NotifyPanelLayout.RectF(ScoreboardRect.Position.X, ScoreboardRect.Position.Y, ScoreboardRect.Size.X, ScoreboardRect.Size.Y));
        if (sbScale <= 0f) return;

        // QC notify.qc:87 — panel background chrome (no-op in luma where hud_panel_notify_bg is "0"; respects
        // configure-mode pre-pass guard and scoreboard dimming when a skin enables a notify border).
        DrawBackgroundScaled(sbScale);

        // QC notify.qc:89-90 — self-blank when empty outside configure mode.
        if (!configuring && !hasEntries) return;

        // QC notify.qc:92-99 — inset drawing rect by panel_bg_padding.
        NotifyPanelLayout.RectF inner = NotifyPanelLayout.ComputeInsetRect(Size2.X, Size2.Y, Cfg.Padding);
        float posX = inner.X;
        float posY = inner.Y;
        float w = inner.W;
        float h = inner.H;
        // Self-blank on a degenerate / non-finite panel rect (Size2 comes from the cvar layout resolver).
        if (!(w > 0f) || !(h > 0f) || !float.IsFinite(w) || !float.IsFinite(h)) return;

        // Sanitize cvar-driven geometry: a NaN/Inf/negative icon_aspect or fontsize would propagate into every
        // coordinate below (icon size, name widths, font px) and draw garbage or off-panel. QC: max(1, aspect).
        float iconAspect = Mathf.Max(1f, Finite(CvarF("icon_aspect", 1f), 1f));
        float fontMul = Finite(CvarF("fontsize", 0.8f), 0.8f);
        bool flip = CvarBool("flip");

        // QC: entry_count = bound(1, floor(NOTIFY_MAX_ENTRIES * size.y / size.x), NOTIFY_MAX_ENTRIES).
        // FloorToInt of a huge ratio (very narrow panel) can overflow to a negative int; the Clamp re-floors it
        // to 1, but compute the ratio first so the float math is well-defined (w > 0 guaranteed above).
        float ratio = MaxEntries * h / w;
        int entryCount = float.IsFinite(ratio)
            ? Mathf.Clamp(Mathf.FloorToInt(Mathf.Min(ratio, MaxEntries)), 1, MaxEntries)
            : 1;
        float entryHeight = h / entryCount;

        float panelWidthHalf = w * 0.5f;
        float iconWidthHalf = entryHeight * iconAspect * 0.5f;
        float nameMaxWidth = panelWidthHalf - iconWidthHalf - w * IconMargin;
        if (nameMaxWidth < 1f) nameMaxWidth = 1f;

        // QC font_size = '0.5 0.5 0' * entry_height * fontsize → a px height we feed the Xolonium font.
        int fontPx = Mathf.Max(6, Mathf.RoundToInt(0.5f * entryHeight * fontMul));

        // QC icon_size = vec2(icon_aspect, 1) * entry_height
        var iconSize = new Vector2(iconAspect * entryHeight, entryHeight);
        float iconLeftX = posX + panelWidthHalf - iconWidthHalf; // icon box left edge
        float attackerRightX = posX + nameMaxWidth;              // attacker name ends here
        float victimLeftX = posX + w - nameMaxWidth;             // victim name begins here

        float fgAlpha = LiveFgAlpha * sbScale;

        // Collect active rows first so Pass 1 draws all obituary icons (HudIconAtlas) and Pass 2 draws all
        // attacker/victim text runs (LegacyGlyphAtlas) without alternating textures on every killfeed row.
        _drawRows.Clear();
        if (configuring)
        {
            for (int count = 0; count < entryCount; count++)
            {
                float alpha = NotifyPanelLayout.ComputeConfigureAlpha(count, entryCount);
                if (alpha <= 0.003f) continue;

                int slot = flip ? count : (entryCount - 1 - count);
                float rowTop = posY + slot * entryHeight;
                _drawRows.Add(($"Player {count + 1}", $"Player {count + 2}", ConfigurePreviewIcon(count), rowTop, alpha * fgAlpha, "", ""));
            }
        }
        else
        {
            for (int idx = 0; idx < _entries.Count && idx < entryCount; idx++)
            {
                Entry e = _entries[idx];

                float age = (float)(_now - e.Time);
                float alpha = NotifyPanelLayout.ComputeEntryAlpha(age, holdTime, fadeTime, _intermission, intermissionElapsed);
                if (alpha <= 0f) break; // older lines are even more faded
                if (alpha <= 0.003f) continue;

                int slot = flip ? idx : (entryCount - 1 - idx);
                float rowTop = posY + slot * entryHeight;
                _drawRows.Add((e.Attacker, e.Victim, e.Icon, rowTop, alpha * fgAlpha, e.AttackerCountry, e.VictimCountry));
            }
        }

        // Pass 1: all row icons on HudIconAtlas.
        for (int i = 0; i < _drawRows.Count; i++)
        {
            var r = _drawRows[i];
            Texture2D? icon = ResolveNotifyIcon(r.Icon);
            if (icon is not null)
            {
                Vector2 imgSize = icon.GetSize();
                NotifyPanelLayout.RectF fit = NotifyPanelLayout.FitAspect(
                    iconLeftX, r.RowTop, iconSize.X, iconSize.Y, imgSize.X, imgSize.Y);
                if (fit.W > 0f && fit.H > 0f)
                    HudIconAtlas.DrawPic(this, icon, new Rect2(fit.X, fit.Y, fit.W, fit.H), new Color(1f, 1f, 1f, r.Alpha));
            }
        }

        // Pass 2: all attacker/victim names (and fallback separator glyph when icon missing) on LegacyGlyphAtlas.
        for (int i = 0; i < _drawRows.Count; i++)
        {
            var r = _drawRows[i];
            DrawObituaryText(r.Attacker, r.Victim, ResolveNotifyIcon(r.Icon) is not null, r.RowTop,
                entryHeight, fontPx, r.Alpha, iconSize, iconLeftX, attackerRightX, victimLeftX, nameMaxWidth,
                r.AttackerCountry, r.VictimCountry);
        }
    }

    private readonly List<(string Attacker, string Victim, string Icon, float RowTop, float Alpha, string AttackerCountry, string VictimCountry)> _drawRows = new(MaxEntries);
    private static string? s_iconCacheLiveSkin, s_iconCachePinnedSkin;
    private static int s_iconCacheTexGen = -1;
    private static readonly Dictionary<string, Texture2D?> s_notifyIconCache = new(System.StringComparer.Ordinal);

    private static Texture2D? ResolveNotifyIcon(string iconName)
    {
        if (string.IsNullOrEmpty(iconName)) return null;
        string liveSkin = VortexArena.Game.Hud.HudSkin.SkinName;
        string pinned = HudSkin;
        int gen = TextureCache.Generation;
        if (s_iconCacheTexGen != gen
            || !string.Equals(s_iconCacheLiveSkin, liveSkin, System.StringComparison.Ordinal)
            || !string.Equals(s_iconCachePinnedSkin, pinned, System.StringComparison.Ordinal))
        {
            s_iconCacheTexGen = gen;
            s_iconCacheLiveSkin = liveSkin;
            s_iconCachePinnedSkin = pinned;
            s_notifyIconCache.Clear();
        }
        if (s_notifyIconCache.TryGetValue(iconName, out Texture2D? cached) && (cached is null || GodotObject.IsInstanceValid(cached)))
            return cached;
        Texture2D? tex = TextureCache.GetFirst(IconPaths(iconName));
        s_notifyIconCache[iconName] = tex;
        return tex;
    }

    /// <summary>QC notify.qc:148 — sample weapon icon for HUD configure preview row <paramref name="count"/>.</summary>
    private static string ConfigurePreviewIcon(int count)
    {
        int wepCount = Registry<Weapon>.Count;
        if (wepCount <= 0) return "notify_death";
        int idx = System.Math.Min(count * 2, wepCount - 1);
        Weapon w = Registry<Weapon>.ById(idx);
        return "weapon" + WeaponHud.IconName(w.NetName);
    }

    /// <summary>
    /// Draw one obituary line at <paramref name="rowTop"/>: the attacker name right-aligned into the left half,
    /// the weapon/death icon centered with preserved aspect ratio (QC <c>drawpic_aspect_skin</c>,
    /// <c>draw.qh:57-85</c>), and the victim name left-aligned into the right half. When the art is missing we
    /// substitute a "»" glyph for two-player lines. Names render with their ^N/^xRGB color codes, shortened to
    /// the half width like the QC.
    /// </summary>
    private void DrawObituaryText(string attackerName, string victimName, bool hasIcon, float rowTop,
        float entryHeight, int fontPx, float alpha,
        Vector2 iconSize, float iconLeftX, float attackerRightX, float victimLeftX, float nameMaxWidth,
        string attackerCountry, string victimCountry)
    {
        var baseColor = new Color(1f, 1f, 1f, alpha);
        float textTopY = rowTop + 0.5f * (entryHeight - fontPx);

        if (!hasIcon && !string.IsNullOrEmpty(attackerName))
        {
            float sepW = MeasureText("»", fontPx);
            float sepX = iconLeftX + 0.5f * (iconSize.X - sepW);
            DrawText(new Vector2(sepX, textTopY), "»", baseColor, fontPx);
        }

        // Victim: left-aligned at victimLeftX, shortened to the half width (QC textShortenToWidth).
        int look = (int)CvarF("country", 0f);
        float cy = rowTop + 0.5f * entryHeight, gap = fontPx * 0.35f;
        float victimRoom = CountryWidth(victimCountry, look, fontPx);
        List<HudText.Run> victim = ShortenRuns(HudText.Parse(victimName, baseColor), nameMaxWidth - victimRoom, fontPx);
        float victimX = victimLeftX + (look == 2 ? victimRoom : 0f);
        DrawRuns(victim, victimX, textTopY, fontPx, alpha);
        if (victimRoom > 0f)
            DrawCountry(victimCountry, look, look == 2 ? victimLeftX : victimX + RunsWidth(victim, fontPx) + gap, cy, fontPx, alpha);

        // Attacker: right-aligned to attackerRightX, shortened to the half width. Omitted for lone deaths.
        if (!string.IsNullOrEmpty(attackerName))
        {
            float room = CountryWidth(attackerCountry, look, fontPx);
            List<HudText.Run> attacker = ShortenRuns(HudText.Parse(attackerName, baseColor), nameMaxWidth - room, fontPx);
            float attX = attackerRightX - RunsWidth(attacker, fontPx) - (look == 2 ? room : 0f);
            DrawRuns(attacker, attX, textTopY, fontPx, alpha);
            if (room > 0f)
                DrawCountry(attackerCountry, look, look == 2 ? attackerRightX - room + gap : attX - room, cy, fontPx, alpha);
        }
    }

    private static float CountryWidth(string country, int look, int fontPx) =>
        country.Length == 0 || look is < 1 or > 3 ? 0f
            : (look == 3 ? MeasureText(Countries.Letters(country), LettersPx(fontPx)) : CountryFlag.Width(fontPx * 0.8f)) + fontPx * 0.35f;

    private static int LettersPx(int fontPx) => Mathf.Max(6, Mathf.RoundToInt(fontPx * 0.75f));

    private void DrawCountry(string country, int look, float x, float cy, int fontPx, float alpha)
    {
        if (look == 3) DrawText(new Vector2(x, cy - LettersPx(fontPx) * 0.5f), Countries.Letters(country), new Color(0.75f, 0.75f, 0.75f, alpha), LettersPx(fontPx));
        else CountryFlag.Draw(this, country, x, cy, fontPx * 0.8f, alpha);
    }

    /// <summary>Draw a list of colored runs left-to-right starting at <paramref name="x"/>, returning the
    /// advanced x. Each run keeps its parsed color but is forced to the line alpha.</summary>
    private float DrawRuns(List<HudText.Run> runs, float x, float y, int size, float alpha)
    {
        foreach (HudText.Run r in runs)
        {
            var c = r.Color; c.A = alpha;
            DrawText(new Vector2(x, y), r.Text, c, size);
            x += MeasureText(r.Text, size);
        }
        return x;
    }

    private static float RunsWidth(List<HudText.Run> runs, int size)
    {
        float total = 0f;
        foreach (HudText.Run r in runs) total += MeasureText(r.Text, size);
        return total;
    }

    /// <summary>
    /// Trim a parsed name to fit <paramref name="maxWidth"/> px, appending "…" when truncated (the modern
    /// stand-in for QC <c>textShortenToWidth</c>). Color codes are preserved per surviving run.
    /// </summary>
    private static List<HudText.Run> ShortenRuns(List<HudText.Run> runs, float maxWidth, int size)
    {
        if (maxWidth <= 0f) return runs;
        if (RunsWidth(runs, size) <= maxWidth) return runs;

        const string ell = "…";
        float ellW = MeasureText(ell, size);
        float budget = Mathf.Max(0f, maxWidth - ellW);

        var outRuns = new List<HudText.Run>(runs.Count);
        float used = 0f;
        foreach (HudText.Run r in runs)
        {
            if (used >= budget) break;
            float runW = MeasureText(r.Text, size);
            if (used + runW <= budget)
            {
                outRuns.Add(r);
                used += runW;
                continue;
            }
            // Partially fit this run, char by char.
            var sb = new System.Text.StringBuilder();
            float w = used;
            foreach (char ch in r.Text)
            {
                float cw = MeasureText(ch.ToString(), size);
                if (w + cw > budget) break;
                sb.Append(ch);
                w += cw;
            }
            if (sb.Length > 0)
                outRuns.Add(new HudText.Run(sb.ToString(), r.Color));
            break;
        }

        // Append the ellipsis tinted like the last surviving run (or white).
        Color tail = outRuns.Count > 0 ? outRuns[^1].Color : new Color(1f, 1f, 1f, 1f);
        outRuns.Add(new HudText.Run(ell, tail));
        return outRuns;
    }

    /// <summary>The HUD skin whose kill-notify art is preferred (QC <c>hud_skin</c>); default-skin is the fallback.
    /// Kept as a public back-compat hook; the LIVE skin (the one <see cref="HudManager"/> updates when the
    /// <c>hud_skin</c> cvar changes) is the static <c>HudSkin.SkinName</c>, which <see cref="IconPaths"/> prefers
    /// so the kill feed tracks skin switches like every other panel.</summary>
    public static string HudSkin { get; set; } = "luma";

    /// <summary>
    /// Candidate texture paths for a kill-notify icon name (QC <c>icon</c>, e.g. "notify_death",
    /// "weaponvortex"), best-first. The bare names resolve the REAL Xonotic kill-notify art from the mounted
    /// game data via <see cref="TextureCache"/>'s VFS resolver (<c>gfx/hud/&lt;skin&gt;/&lt;icon&gt;</c>), with a
    /// <c>res://</c> project override last. The active skin is the manager-updated
    /// <c>VortexArena.Game.Hud.HudSkin.SkinName</c> (the type — shadowed inside this class by the
    /// <see cref="HudSkin"/> back-compat property, so it must be fully qualified here); the back-compat property
    /// is consulted too in case external code pinned a different preferred skin.
    /// </summary>
    private static string[] IconPaths(string icon)
    {
        if (string.IsNullOrEmpty(icon)) return System.Array.Empty<string>();
        string liveSkin = VortexArena.Game.Hud.HudSkin.SkinName; // manager-updated active skin (e.g. "luma")
        string pinned = HudSkin;                                   // back-compat override property
        bool pinDiffers = !string.IsNullOrEmpty(pinned) && pinned != liveSkin;
        return pinDiffers
            ? new[]
            {
                $"gfx/hud/{pinned}/{icon}",      // VFS: explicitly pinned skin (back-compat)
                $"gfx/hud/{liveSkin}/{icon}",    // VFS: live active skin
                $"gfx/hud/default/{icon}",       // VFS: default-skin fallback
                $"res://art/hud/notify/{icon}.png", // project art override
            }
            : new[]
            {
                $"gfx/hud/{liveSkin}/{icon}",    // VFS: live active skin
                $"gfx/hud/default/{icon}",       // VFS: default-skin fallback
                $"res://art/hud/notify/{icon}.png", // project art override
            };
    }
}
