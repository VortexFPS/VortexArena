using System;

namespace VortexArena.Common.Gameplay;

/// <summary>
/// Godot-free layout, aspect-fit, scoreboard-dimming, intermission fade, and HUD-editor preview helpers for
/// <c>NotifyPanel</c> (HUD panel #4, port of <c>qcsrc/client/hud/panel/notify.qc</c> and
/// <c>qcsrc/client/draw.qh</c>). Shared directly by <c>game/hud/NotifyPanel.cs</c> and headless unit tests.
/// </summary>
public static class NotifyPanelLayout
{
    /// <summary>Simple 2D rectangle (origin X/Y + width/height) in pixel space.</summary>
    public readonly record struct RectF(float X, float Y, float W, float H);

    /// <summary>
    /// Aspect-preserving centered fit inside a target box — port of QC <c>drawpic_aspect</c>
    /// (<c>client/draw.qh:57-75</c>). Preserves <paramref name="imgW"/>/<paramref name="imgH"/> without
    /// stretching; centers horizontally when the box is wider than the image and vertically when taller.
    /// </summary>
    public static RectF FitAspect(float boxX, float boxY, float boxW, float boxH, float imgW, float imgH)
    {
        if (!(boxW > 0f) || !(boxH > 0f) || !float.IsFinite(boxW) || !float.IsFinite(boxH)
            || !float.IsFinite(boxX) || !float.IsFinite(boxY))
            return new RectF(boxX, boxY, 0f, 0f);

        if (!(imgW > 0f) || !(imgH > 0f) || !float.IsFinite(imgW) || !float.IsFinite(imgH))
            return new RectF(boxX, boxY, boxW, boxH);

        float imgAspect = imgW / imgH;
        float boxAspect = boxW / boxH;
        if (boxAspect > imgAspect)
        {
            float drawW = boxH * imgAspect;
            return new RectF(boxX + 0.5f * (boxW - drawW), boxY, drawW, boxH);
        }
        else
        {
            float drawH = boxW / imgAspect;
            return new RectF(boxX, boxY + 0.5f * (boxH - drawH), boxW, drawH);
        }
    }

    /// <summary>
    /// Inset a panel's local rectangle by <c>panel_bg_padding</c> on all four sides (QC <c>notify.qc:92-99</c>).
    /// </summary>
    public static RectF ComputeInsetRect(float panelW, float panelH, float padding)
    {
        float pad = float.IsFinite(padding) && padding > 0f ? padding : 0f;
        return new RectF(pad, pad, panelW - 2f * pad, panelH - 2f * pad);
    }

    /// <summary>
    /// Closed AABB overlap test (QC <c>boxesoverlap</c>). Returns false if either rectangle is empty/invalid.
    /// </summary>
    public static bool BoxesOverlap(RectF a, RectF b)
    {
        if (!(a.W > 0f) || !(a.H > 0f) || !(b.W > 0f) || !(b.H > 0f))
            return false;
        return a.X <= b.X + b.W && a.X + a.W >= b.X
            && a.Y <= b.Y + b.H && a.Y + a.H >= b.Y;
    }

    /// <summary>
    /// Scoreboard overlap alpha multiplier — port of QC <c>notify.qc:66-81</c>:
    /// <list type="bullet">
    ///   <item>Not dimmed when configuring or when <paramref name="scoreboardFadeAlpha"/> &lt;= 0.</item>
    ///   <item><c>minalpha = 0</c> when empty (hides panel background under scoreboard).</item>
    ///   <item><c>minalpha = 0.5</c> when non-empty and overlapping <paramref name="scoreboardRect"/>.</item>
    ///   <item><c>minalpha = 1</c> when non-empty and clear of the scoreboard.</item>
    /// </list>
    /// Returns <c>max(minalpha, 1 - scoreboard_fade_alpha)</c>.
    /// </summary>
    public static float ComputeScoreboardAlphaScale(
        float scoreboardFadeAlpha,
        bool hasEntries,
        bool configuring,
        RectF panelRect,
        RectF scoreboardRect)
    {
        if (configuring || !(scoreboardFadeAlpha > 0f) || !float.IsFinite(scoreboardFadeAlpha))
            return 1f;

        float sbFade = System.Math.Clamp(scoreboardFadeAlpha, 0f, 1f);
        float minAlpha = 1f;
        if (!hasEntries)
            minAlpha = 0f;
        else if (BoxesOverlap(panelRect, scoreboardRect))
            minAlpha = 0.5f;

        return MathF.Max(minAlpha, 1f - sbFade);
    }

    /// <summary>
    /// Effective hold duration before fade-out begins — port of QC <c>notify.qc:101-103</c>. During
    /// intermission, <c>fade_start</c> decreases by <paramref name="intermissionElapsed"/> so existing lines
    /// expire and fade out at 2x speed.
    /// </summary>
    public static float ComputeEffectiveHoldTime(float holdTime, bool intermission, float intermissionElapsed)
    {
        float fadeStart = MathF.Max(0f, float.IsFinite(holdTime) ? holdTime : 0f);
        if (intermission && float.IsFinite(intermissionElapsed) && intermissionElapsed > 0f)
            fadeStart -= intermissionElapsed;
        return fadeStart;
    }

    /// <summary>
    /// Per-entry fade alpha (0..1) — port of QC <c>notify.qc:101-104, 156-165</c>.
    /// </summary>
    public static float ComputeEntryAlpha(
        float age,
        float holdTime,
        float fadeTime,
        bool intermission,
        float intermissionElapsed)
    {
        if (!float.IsFinite(age) || age < 0f)
            age = 0f;
        float fadeStart = ComputeEffectiveHoldTime(holdTime, intermission, intermissionElapsed);
        float safeFade = MathF.Max(0f, float.IsFinite(fadeTime) ? fadeTime : 0f);
        if (age < fadeStart)
            return 1f;
        if (safeFade > 0f)
            return System.Math.Clamp((fadeStart + safeFade - age) / safeFade, 0f, 1f);
        return 0f;
    }

    /// <summary>
    /// Decaying sample-row alpha in HUD configure mode — port of QC <c>notify.qc:149</c>:
    /// <c>bound(0, 1.2 - count / entry_count, 1)</c> (using float division matching QuakeC).
    /// </summary>
    public static float ComputeConfigureAlpha(int count, int entryCount)
    {
        if (entryCount <= 0)
            return 0f;
        return System.Math.Clamp(1.2f - (float)count / entryCount, 0f, 1f);
    }
}
