using System;
using VortexArena.Common.Services;

namespace VortexArena.Legacy.Presentation;

/// <summary>
/// Godot-free layout calculation for the legacy chat history area (<c>con_chat*</c>) and the engine
/// chat input box (<c>ChatPrompt</c>) so the input box anchors directly below the legacy chat lines
/// and never overlaps them at any viewport size, virtual console size, or <c>con_chatsize</c>.
/// </summary>
public readonly record struct LegacyChatLayoutResult(
    bool Valid,
    float AreaXCon,
    float AreaTopCon,
    float AreaWidthCon,
    float LineSizeCon,
    float LinesBottomCon,
    int MaxLines,
    float PromptXPx,
    float PromptYPx,
    float PromptWidthPx,
    float PromptHeightPx);

public static class LegacyChatLayout
{
    /// <summary>Minimum vertical pixel gap between the newest chat line and the top edge of the input box.</summary>
    public const float PromptGapPx = 6f;

    /// <summary>Minimum pixel margin from the viewport edges for the chat input box.</summary>
    public const float ViewportMarginPx = 6f;

    /// <summary>
    /// Compute both the legacy chat-line drawing bounds (in virtual console coordinates) and the
    /// chat-prompt anchor rectangle (in viewport pixels) from the session's <c>con_chat*</c> cvars.
    /// </summary>
    public static LegacyChatLayoutResult Compute(
        ICvarService? cvars,
        float conWidth,
        float conHeight,
        float viewportWidth,
        float viewportHeight,
        float promptFontPx,
        bool promptOpen)
    {
        if (cvars is null || !(conWidth > 0f) || !(conHeight > 0f) || !(viewportWidth > 0f) || !(viewportHeight > 0f))
            return default;

        int count = Math.Clamp((int)cvars.GetFloat("con_chat"), 0, 64);
        float size = cvars.GetFloat("con_chatsize");
        if (!float.IsFinite(size) || !(size > 0f) || size > 256f) size = 8f;

        float widthFrac = cvars.GetFloat("con_chatwidth");
        if (!float.IsFinite(widthFrac) || !(widthFrac > 0f) || widthFrac > 1f) widthFrac = 1f;
        float widthCon = widthFrac * conWidth;

        float xCon, topCon;
        bool useRect = cvars.GetFloat("con_chatrect") != 0f;
        if (useRect)
        {
            xCon = cvars.GetFloat("con_chatrect_x") * conWidth;
            topCon = cvars.GetFloat("con_chatrect_y") * conHeight;
        }
        else
        {
            int position = (int)cvars.GetFloat("con_chatpos");
            xCon = 0f;
            topCon = position < 0 ? conHeight - (-position - 1 + count + 1) * size : 0f;
        }

        if (!float.IsFinite(xCon) || !float.IsFinite(topCon))
            return default;

        float scaleX = viewportWidth / conWidth;
        float scaleY = viewportHeight / conHeight;

        float areaBottomCon = topCon + count * size;
        float effectiveFontPx = float.IsFinite(promptFontPx) && promptFontPx > 0f
            ? promptFontPx
            : Math.Clamp(MathF.Round(size * scaleY), 8f, 64f);
        float boxH = MathF.Round(effectiveFontPx + 10f);

        float promptX = MathF.Round(Math.Clamp(xCon * scaleX, 4f, MathF.Max(4f, viewportWidth - 240f)));
        float promptW = MathF.Round(Math.Clamp(widthCon * scaleX, 240f, MathF.Max(240f, viewportWidth - promptX - 8f)));
        // Anchor the prompt at the bottom of the chat rectangle (when con_chat > 0), or near the bottom-left.
        float rawBottomPx = count > 0 ? areaBottomCon * scaleY : viewportHeight * 0.89f;
        float promptY = MathF.Round(Math.Clamp(rawBottomPx - boxH, ViewportMarginPx, MathF.Max(ViewportMarginPx, viewportHeight - boxH - ViewportMarginPx)));

        float linesBottomCon = areaBottomCon;
        int maxLines = count;
        if (promptOpen && count > 0)
        {
            // Strictly reserve space above the rounded prompt box (plus gap) so lines never render behind it.
            float maxBottomPx = promptY - PromptGapPx;
            float clampedBottomCon = maxBottomPx / scaleY;
            if (clampedBottomCon < linesBottomCon)
                linesBottomCon = clampedBottomCon;
            float availableCon = linesBottomCon - topCon;
            maxLines = availableCon >= size * 0.5f
                ? Math.Min(count, Math.Max(0, (int)MathF.Floor(availableCon / size)))
                : 0;
        }

        return new LegacyChatLayoutResult(
            Valid: true,
            AreaXCon: xCon,
            AreaTopCon: topCon,
            AreaWidthCon: widthCon,
            LineSizeCon: size,
            LinesBottomCon: linesBottomCon,
            MaxLines: maxLines,
            PromptXPx: promptX,
            PromptYPx: promptY,
            PromptWidthPx: promptW,
            PromptHeightPx: boxH);
    }
}
