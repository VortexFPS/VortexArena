using System;
using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Input;
using VortexArena.Game.Menu.Vortex;

namespace VortexArena.Game.Hud;

/// <summary>Live player-side availability of one radial wheel slot (ownership, equipped flag, ammo).</summary>
public readonly record struct WheelSlotState(
    bool Owned,
    bool Equipped,
    bool HasAmmo,
    float AmmoFraction,
    int AmmoCount,
    bool ShowAmmo,
    bool UnlimitedAmmo)
{
    public static WheelSlotState EditorPreview => new(
        Owned: true,
        Equipped: false,
        HasAmmo: true,
        AmmoFraction: 0.72f,
        AmmoCount: 0,
        ShowAmmo: false,
        UnlimitedAmmo: false);
}

/// <summary>Parameters for a single immediate-mode draw pass of the radial weapon wheel.</summary>
public struct WheelRenderParams
{
    public Vector2 Center;
    public float OuterRadius;
    public float InnerRadius;
    public WeaponWheelConfig Config;
    public int LayerIndex;
    public int HoveredSlot;
    public int SelectedSlot;
    public int DragSourceSlot;
    public Vector2 PointerOffset;
    public bool ShowPointer;
    public float OpenProgress;
    public float Alpha;
    public WeaponWheelDisplay Display;
    public WeaponWheelUnownedStyle UnownedStyle;
    public bool ShowAmmoBar;
    public bool EditorMode;
    public Func<WheelSlot, WheelSlotState>? ResolveState;
    public float[]? SlotHoverAnims;
    public string? BottomHint;
}

/// <summary>
/// Shared high-fidelity immediate-mode renderer for the multi-layer radial weapon wheel. Used by BOTH the live
/// in-game <see cref="WeaponWheelOverlay"/> and the interactive menu <see cref="VortexArena.Game.Menu.Vortex.WeaponWheelEditor"/>
/// so the editor is a 1:1 visual recreation of what you see in a match.
/// </summary>
public static class WeaponWheelRenderer
{
    private const int ArcStepsPerWedge = 22;

    public static void Draw(CanvasItem canvas, in WheelRenderParams p)
    {
        if (p.Config is null || p.Config.Layers.Count == 0)
            return;

        float open = WeaponWheelMath.EaseOutCubic(Mathf.Clamp(p.OpenProgress, 0f, 1f));
        float alpha = Mathf.Clamp(p.Alpha, 0f, 1f) * open;
        if (alpha <= 0.005f)
            return;

        int layerIndex = Math.Clamp(p.LayerIndex, 0, p.Config.Layers.Count - 1);
        WheelLayer layer = p.Config.Layers[layerIndex];
        int slotCount = layer.Slots.Count;
        if (slotCount <= 0)
            return;

        // Subtle zoom-in from 88% -> 100% during the 90ms open animation.
        float animScale = Mathf.Lerp(0.88f, 1f, open);
        float outerR = p.OuterRadius * animScale;
        float innerR = Mathf.Clamp(p.InnerRadius * animScale, outerR * 0.22f, outerR * 0.62f);
        Vector2 center = p.Center;

        Color accent = Vx.Blue;
        Color highlight = Vx.Cyan;
        Color panelDark = new(Vx.Ink.R, Vx.Ink.G, Vx.Ink.B, 0.84f * alpha);

        // 1. Soft dark halo behind the entire wheel so it stays crisp over bright skyboxes or explosions.
        DrawDisc(canvas, center, outerR * 1.11f, new Color(0.01f, 0.02f, 0.04f, 0.34f * alpha), 64);
        DrawRingOutline(canvas, center, outerR * 1.035f, new Color(accent.R, accent.G, accent.B, 0.16f * alpha), 1.5f, 72);

        // 2. Angular gap shrinks slightly with more slots so 12-slot wheels stay spacious.
        float gapRad = Mathf.DegToRad(slotCount >= 10 ? 2.2f : 2.8f);

        // 3. Draw every fixed-position slice.
        for (int i = 0; i < slotCount; i++)
        {
            WheelSlot slot = layer.Slots[i];
            float hoverAnim = p.SlotHoverAnims is not null && i < p.SlotHoverAnims.Length
                ? Mathf.Clamp(p.SlotHoverAnims[i], 0f, 1f)
                : (i == p.HoveredSlot ? 1f : 0f);
            bool isSelected = p.EditorMode && i == p.SelectedSlot;
            bool isDragSource = p.EditorMode && i == p.DragSourceSlot;

            WheelSlotState state = p.ResolveState is not null
                ? p.ResolveState(slot)
                : WheelSlotState.EditorPreview;

            bool hideUnowned = !p.EditorMode
                && slot.Kind == WheelSlotKind.Weapon
                && !state.Owned
                && p.UnownedStyle == WeaponWheelUnownedStyle.Hide;

            DrawSlice(canvas, center, innerR, outerR, i, slotCount, gapRad, slot, state, p.Config,
                hoverAnim, isSelected, isDragSource, hideUnowned, alpha, p.Display, p.UnownedStyle,
                p.ShowAmmoBar, p.EditorMode, panelDark, accent, highlight);
        }

        // 4. Center hub + directional pointer arc + hovered detail readout.
        DrawCenterHub(canvas, center, innerR, outerR, layer, layerIndex, p, alpha, accent, highlight);

        // 5. Layer indicator pills above the wheel when multiple layers exist.
        if (p.Config.Layers.Count > 1 && !p.EditorMode)
            DrawLayerPills(canvas, center, outerR, p.Config, layerIndex, alpha, accent, highlight);
    }

    private static void DrawSlice(
        CanvasItem canvas,
        Vector2 center,
        float innerR,
        float outerR,
        int index,
        int slotCount,
        float gapRad,
        WheelSlot slot,
        WheelSlotState state,
        WeaponWheelConfig config,
        float hoverAnim,
        bool isSelected,
        bool isDragSource,
        bool hideUnowned,
        float alpha,
        WeaponWheelDisplay display,
        WeaponWheelUnownedStyle unownedStyle,
        bool showAmmoBar,
        bool editorMode,
        Color panelDark,
        Color accent,
        Color highlight)
    {
        (float startAngle, float endAngle) = WeaponWheelMath.SlotArc(index, slotCount, gapRad);
        float midAngle = (startAngle + endAngle) * 0.5f;

        float lift = (hoverAnim * 0.068f + (isSelected ? 0.045f : 0f)) * outerR;
        float rIn = innerR + 3f;
        float rOut = outerR + lift;

        Weapon? weapon = slot.Kind == WheelSlotKind.Weapon ? Weapons.ByName(slot.Value) : null;
        Color sliceAccent = ResolveSlotAccent(slot, weapon, accent, highlight);

        // Background fill — darker when empty/hidden, tinted glow when hovered/selected/equipped.
        Color fill;
        if (slot.IsEmpty || hideUnowned)
        {
            fill = new Color(panelDark.R, panelDark.G, panelDark.B, (0.46f + 0.16f * hoverAnim) * alpha);
        }
        else if (isDragSource)
        {
            fill = new Color(accent.R * 0.35f, accent.G * 0.35f, accent.B * 0.35f, 0.72f * alpha);
        }
        else
        {
            float boost = MathF.Max(hoverAnim, isSelected ? 0.85f : 0f);
            bool dimmed = !editorMode && slot.Kind == WheelSlotKind.Weapon && !state.Owned && unownedStyle == WeaponWheelUnownedStyle.Dim;
            float tintMix = dimmed ? 0.04f + 0.10f * boost : (state.Equipped ? 0.16f : 0.06f) + 0.28f * boost;
            float baseA = dimmed ? 0.58f + 0.16f * boost : 0.76f + 0.18f * boost;
            fill = new Color(
                Mathf.Lerp(panelDark.R, sliceAccent.R, tintMix),
                Mathf.Lerp(panelDark.G, sliceAccent.G, tintMix),
                Mathf.Lerp(panelDark.B, sliceAccent.B, tintMix),
                Mathf.Clamp(baseA * alpha, 0f, 1f));
        }

        // Draw the filled annular wedge.
        DrawAnnularWedge(canvas, center, rIn, rOut, startAngle, endAngle, fill);

        // Subtle brighter outer band when hovered or selected for crisp tactile depth.
        float activeGlow = MathF.Max(hoverAnim, isSelected ? 0.9f : 0f);
        if (activeGlow > 0.02f && (!slot.IsEmpty || editorMode))
        {
            float rimThick = Mathf.Max(3.5f, outerR * 0.028f);
            Color rimCol = new(
                Mathf.Lerp(sliceAccent.R, 1f, 0.25f),
                Mathf.Lerp(sliceAccent.G, 1f, 0.25f),
                Mathf.Lerp(sliceAccent.B, 1f, 0.25f),
                0.92f * activeGlow * alpha);
            DrawAnnularWedge(canvas, center, rOut - rimThick, rOut, startAngle, endAngle, rimCol);
        }

        // Equipped weapon inner indicator arc.
        if (!editorMode && state.Equipped && !hideUnowned)
        {
            float eqThick = Mathf.Max(3f, outerR * 0.022f);
            DrawAnnularWedge(canvas, center, rIn, rIn + eqThick, startAngle, endAngle,
                new Color(highlight.R, highlight.G, highlight.B, 0.92f * alpha));
        }

        // Optional outer radial ammo bar along the rim of owned weapon slices.
        if (!editorMode && showAmmoBar && slot.Kind == WheelSlotKind.Weapon && state.Owned && state.ShowAmmo && !hideUnowned)
        {
            float frac = Mathf.Clamp(state.AmmoFraction, 0f, 1f);
            float barOut = rOut - (activeGlow > 0.05f ? Mathf.Max(5f, outerR * 0.038f) : 2f);
            float barIn = barOut - Mathf.Max(3f, outerR * 0.022f);
            float padArc = Mathf.DegToRad(2.2f);
            float a0 = startAngle + padArc;
            float a1 = endAngle - padArc;
            if (a1 > a0)
            {
                DrawAnnularWedge(canvas, center, barIn, barOut, a0, a1, new Color(0f, 0f, 0f, 0.42f * alpha));
                if (frac > 0.005f)
                {
                    Color ammoCol = state.UnlimitedAmmo
                        ? new Color(highlight.R, highlight.G, highlight.B, 0.9f * alpha)
                        : frac > 0.35f
                            ? new Color(0.28f, 0.92f, 0.56f, 0.9f * alpha)
                            : frac > 0.12f
                                ? new Color(1f, 0.75f, 0.25f, 0.92f * alpha)
                                : new Color(1f, 0.34f, 0.28f, 0.95f * alpha);
                    DrawAnnularWedge(canvas, center, barIn, barOut, a0, Mathf.Lerp(a0, a1, frac), ammoCol);
                }
            }
        }

        // Crisp anti-aliased wedge border.
        Color borderCol = isSelected
            ? new Color(highlight.R, highlight.G, highlight.B, 0.95f * alpha)
            : activeGlow > 0.05f
                ? new Color(Mathf.Lerp(0.7f, sliceAccent.R, 0.55f), Mathf.Lerp(0.8f, sliceAccent.G, 0.55f), Mathf.Lerp(0.9f, sliceAccent.B, 0.55f), (0.35f + 0.6f * activeGlow) * alpha)
                : new Color(0.82f, 0.90f, 0.98f, (slot.IsEmpty || hideUnowned ? 0.12f : 0.22f) * alpha);
        DrawAnnularOutline(canvas, center, rIn, rOut, startAngle, endAngle, borderCol, isSelected ? 2.2f : 1.25f);

        // Compute content anchor at the geometric visual centroid of the slice.
        float midR = Mathf.Lerp(rIn, rOut, 0.52f);
        Vector2 pos = center + new Vector2(MathF.Cos(midAngle), MathF.Sin(midAngle)) * midR;
        float chord = 2f * midR * MathF.Sin((endAngle - startAngle) * 0.5f);
        float radialSpan = rOut - rIn;
        float contentW = Mathf.Clamp(chord * 0.86f, 44f, radialSpan * 1.24f);
        float contentH = radialSpan * 0.66f;

        // Editor slot index badge in the inner corner so fixed positions are immediately countable.
        if (editorMode)
        {
            float badgeR = rIn + Mathf.Max(13f, radialSpan * 0.13f);
            Vector2 badgePos = center + new Vector2(MathF.Cos(midAngle), MathF.Sin(midAngle)) * badgeR;
            DrawCenteredString(canvas, badgePos, (index + 1).ToString(), Vx.Face.Semi,
                Math.Clamp((int)(outerR * 0.055f), 10, 14),
                new Color(Vx.Muted.R, Vx.Muted.G, Vx.Muted.B, (isSelected ? 0.95f : 0.65f) * alpha));
        }

        if (slot.IsEmpty || hideUnowned)
        {
            if (editorMode)
            {
                DrawCenteredString(canvas, pos, "+", Vx.Face.Display,
                    Math.Clamp((int)(outerR * 0.10f), 14, 24),
                    new Color(Vx.Muted.R, Vx.Muted.G, Vx.Muted.B, (0.35f + 0.45f * hoverAnim) * alpha));
            }
            return;
        }

        // Draw content by slot kind.
        switch (slot.Kind)
        {
            case WheelSlotKind.Weapon:
                DrawWeaponSlotContent(canvas, pos, contentW, contentH, outerR, slot.Value, weapon, state,
                    hoverAnim, isSelected, alpha, display, unownedStyle, editorMode, sliceAccent);
                break;

            case WheelSlotKind.Layer:
                DrawLayerSlotContent(canvas, pos, contentW, contentH, outerR, slot.TargetLayerIndex, config,
                    hoverAnim, isSelected, alpha, highlight);
                break;

            case WheelSlotKind.SpecialLast:
            case WheelSlotKind.SpecialBest:
                DrawSpecialSlotContent(canvas, pos, contentW, contentH, outerR, slot.Kind, hoverAnim, alpha);
                break;
        }
    }

    private static void DrawWeaponSlotContent(
        CanvasItem canvas,
        Vector2 pos,
        float contentW,
        float contentH,
        float outerR,
        string netName,
        Weapon? weapon,
        WheelSlotState state,
        float hoverAnim,
        bool isSelected,
        float alpha,
        WeaponWheelDisplay display,
        WeaponWheelUnownedStyle unownedStyle,
        bool editorMode,
        Color sliceAccent)
    {
        bool owned = editorMode || state.Owned;
        float contentAlpha = owned
            ? (state.HasAmmo || editorMode ? 1f : 0.58f) * alpha
            : (unownedStyle == WeaponWheelUnownedStyle.Full ? 0.85f : 0.32f + 0.16f * hoverAnim) * alpha;

        Texture2D? icon = weapon is not null ? WeaponHud.Icon(weapon) : null;
        string name = ShortWeaponName(weapon, netName);

        bool showIcon = display != WeaponWheelDisplay.NameOnly;
        bool showName = display != WeaponWheelDisplay.IconOnly || icon is null;
        bool showAmmo = display == WeaponWheelDisplay.IconNameAmmo && !editorMode && owned && state.ShowAmmo;

        int nameFs = Math.Clamp((int)(outerR * (display == WeaponWheelDisplay.NameOnly ? 0.068f : 0.054f)), 10, 17);
        int ammoFs = Math.Clamp((int)(outerR * 0.048f), 9, 14);

        float iconPop = 1f + 0.08f * hoverAnim;

        if (showIcon && icon is not null)
        {
            float maxW = contentW * (showName ? 0.84f : 0.94f) * iconPop;
            float maxH = contentH * (showName ? (showAmmo ? 0.48f : 0.56f) : 0.78f) * iconPop;
            Vector2 ts = icon.GetSize();
            if (ts.X > 0f && ts.Y > 0f)
            {
                float fit = Mathf.Min(maxW / ts.X, maxH / ts.Y);
                Vector2 sz = ts * fit;
                float yOffset = showName ? -(showAmmo ? contentH * 0.17f : contentH * 0.13f) : 0f;
                Vector2 topLeft = new(pos.X - sz.X * 0.5f, pos.Y + yOffset - sz.Y * 0.5f);

                Color tint = owned
                    ? (state.HasAmmo || editorMode
                        ? new Color(1f, 1f, 1f, contentAlpha)
                        : new Color(1f, 0.72f, 0.72f, contentAlpha))
                    : new Color(0.62f, 0.68f, 0.75f, contentAlpha);

                // Crisp drop shadow beneath icon for legibility on light slices.
                canvas.DrawTextureRect(icon, new Rect2(topLeft + new Vector2(1.5f, 2f), sz), false,
                    new Color(0f, 0f, 0f, 0.45f * contentAlpha));
                canvas.DrawTextureRect(icon, new Rect2(topLeft, sz), false, tint);
            }
        }
        else if (showIcon && icon is null)
        {
            // Clean colored emblem fallback when art isn't mounted (e.g. headless or custom weapon).
            float pillW = Mathf.Min(contentW * 0.55f, 36f);
            float pillH = Mathf.Min(contentH * 0.25f, 16f);
            Vector2 pillPos = new(pos.X - pillW * 0.5f, pos.Y - (showName ? contentH * 0.22f : 0f) - pillH * 0.5f);
            canvas.DrawRect(new Rect2(pillPos, new Vector2(pillW, pillH)), new Color(sliceAccent.R, sliceAccent.G, sliceAccent.B, 0.75f * contentAlpha));
        }

        if (showName)
        {
            float nameY = showIcon
                ? pos.Y + (showAmmo ? contentH * 0.16f : contentH * 0.24f)
                : pos.Y;
            Color textCol = (hoverAnim > 0.35f || isSelected)
                ? new Color(1f, 1f, 1f, contentAlpha)
                : new Color(Vx.Frost.R, Vx.Frost.G, Vx.Frost.B, 0.94f * contentAlpha);
            DrawFittedString(canvas, new Vector2(pos.X, nameY), name, Vx.Face.Semi, nameFs, contentW * 1.06f, textCol);
        }

        if (showAmmo)
        {
            string ammoTxt = state.UnlimitedAmmo ? "∞" : state.AmmoCount.ToString();
            Color ammoCol = state.HasAmmo
                ? new Color(Vx.Cyan.R, Vx.Cyan.G, Vx.Cyan.B, 0.95f * alpha)
                : new Color(Vx.Red.R, Vx.Red.G, Vx.Red.B, 0.95f * alpha);
            DrawCenteredString(canvas, new Vector2(pos.X, pos.Y + contentH * 0.38f), ammoTxt, Vx.Face.Bold, ammoFs, ammoCol);
        }
    }

    private static void DrawLayerSlotContent(
        CanvasItem canvas,
        Vector2 pos,
        float contentW,
        float contentH,
        float outerR,
        int targetLayerIndex,
        WeaponWheelConfig config,
        float hoverAnim,
        bool isSelected,
        float alpha,
        Color highlight)
    {
        string targetName = targetLayerIndex >= 0 && targetLayerIndex < config.Layers.Count
            ? config.Layers[targetLayerIndex].Name
            : $"Layer {targetLayerIndex + 1}";

        // Draw crisp stacked-layers / concentric arcs emblem above label.
        Vector2 glyphCenter = pos + new Vector2(0f, -contentH * 0.16f);
        float s = Mathf.Clamp(outerR * 0.062f, 10f, 18f) * (1f + 0.08f * hoverAnim);
        Color glyphCol = new(
            Mathf.Lerp(highlight.R, 1f, hoverAnim * 0.4f),
            Mathf.Lerp(highlight.G, 1f, hoverAnim * 0.4f),
            Mathf.Lerp(highlight.B, 1f, hoverAnim * 0.4f),
            0.95f * alpha);

        // Two stacked diamond/layer chevrons — instantly readable as "switch layer".
        Vector2[] topDiamond =
        {
            glyphCenter + new Vector2(0f, -s * 0.85f),
            glyphCenter + new Vector2(s * 1.15f, -s * 0.25f),
            glyphCenter + new Vector2(0f, s * 0.35f),
            glyphCenter + new Vector2(-s * 1.15f, -s * 0.25f),
            glyphCenter + new Vector2(0f, -s * 0.85f),
        };
        canvas.DrawColoredPolygon(topDiamond[..4], new Color(glyphCol.R, glyphCol.G, glyphCol.B, 0.26f * alpha));
        canvas.DrawPolyline(topDiamond, glyphCol, 1.8f, true);

        Vector2[] lowerLine =
        {
            glyphCenter + new Vector2(-s * 1.10f, s * 0.22f),
            glyphCenter + new Vector2(0f, s * 0.82f),
            glyphCenter + new Vector2(s * 1.10f, s * 0.22f),
        };
        canvas.DrawPolyline(lowerLine, new Color(glyphCol.R, glyphCol.G, glyphCol.B, 0.72f * alpha), 1.8f, true);

        int nameFs = Math.Clamp((int)(outerR * 0.056f), 10, 17);
        int tagFs = Math.Clamp((int)(outerR * 0.042f), 9, 13);

        DrawFittedString(canvas, pos + new Vector2(0f, contentH * 0.18f), targetName, Vx.Face.Bold, nameFs,
            contentW * 1.06f, new Color(1f, 1f, 1f, (0.90f + 0.10f * hoverAnim) * alpha));
        DrawCenteredString(canvas, pos + new Vector2(0f, contentH * 0.37f), $"LAYER {targetLayerIndex + 1}", Vx.Face.Semi, tagFs,
            new Color(highlight.R, highlight.G, highlight.B, (isSelected || hoverAnim > 0.3f ? 0.98f : 0.78f) * alpha));
    }

    private static void DrawSpecialSlotContent(
        CanvasItem canvas,
        Vector2 pos,
        float contentW,
        float contentH,
        float outerR,
        WheelSlotKind kind,
        float hoverAnim,
        float alpha)
    {
        bool isLast = kind == WheelSlotKind.SpecialLast;
        Color col = isLast ? Vx.Amber : Vx.Green;
        string title = isLast ? "Last" : "Best";
        string sub = "WEAPON";

        Vector2 glyphCenter = pos + new Vector2(0f, -contentH * 0.16f);
        float s = Mathf.Clamp(outerR * 0.055f, 9f, 16f) * (1f + 0.08f * hoverAnim);
        Color drawCol = new(col.R, col.G, col.B, 0.95f * alpha);

        if (isLast)
        {
            // Circular swap arrow glyph.
            DrawArcStroke(canvas, glyphCenter, s * 0.85f, -MathF.PI * 0.75f, MathF.PI * 0.55f, drawCol, 2.2f, 14);
            Vector2 tip = glyphCenter + new Vector2(MathF.Cos(-MathF.PI * 0.75f), MathF.Sin(-MathF.PI * 0.75f)) * (s * 0.85f);
            canvas.DrawPolyline(new[] { tip + new Vector2(0f, s * 0.45f), tip, tip + new Vector2(s * 0.45f, 0f) }, drawCol, 2f, true);
        }
        else
        {
            // Five-point star glyph for Best Weapon.
            var pts = new Vector2[11];
            for (int i = 0; i <= 10; i++)
            {
                float a = -MathF.PI * 0.5f + i * MathF.PI / 5f;
                float r = (i % 2 == 0) ? s : s * 0.46f;
                pts[i] = glyphCenter + new Vector2(MathF.Cos(a), MathF.Sin(a)) * r;
            }
            canvas.DrawColoredPolygon(pts[..10], new Color(drawCol.R, drawCol.G, drawCol.B, 0.30f * alpha));
            canvas.DrawPolyline(pts, drawCol, 1.7f, true);
        }

        int nameFs = Math.Clamp((int)(outerR * 0.058f), 11, 18);
        int subFs = Math.Clamp((int)(outerR * 0.040f), 9, 12);
        DrawFittedString(canvas, pos + new Vector2(0f, contentH * 0.17f), title, Vx.Face.Bold, nameFs, contentW,
            new Color(1f, 1f, 1f, 0.95f * alpha));
        DrawCenteredString(canvas, pos + new Vector2(0f, contentH * 0.36f), sub, Vx.Face.Semi, subFs,
            new Color(col.R, col.G, col.B, 0.85f * alpha));
    }

    private static void DrawCenterHub(
        CanvasItem canvas,
        Vector2 center,
        float innerR,
        float outerR,
        WheelLayer layer,
        int layerIndex,
        in WheelRenderParams p,
        float alpha,
        Color accent,
        Color highlight)
    {
        float hubR = innerR * 0.93f;
        DrawDisc(canvas, center, hubR, new Color(Vx.Ink.R * 0.85f, Vx.Ink.G * 0.85f, Vx.Ink.B * 0.85f, 0.90f * alpha), 56);
        DrawRingOutline(canvas, center, hubR, new Color(accent.R, accent.G, accent.B, 0.42f * alpha), 1.8f, 56);

        // Directional pointer arc + glowing nub hugging the hub rim.
        if (p.ShowPointer && p.PointerOffset.LengthSquared() > 16f)
        {
            float pAngle = MathF.Atan2(p.PointerOffset.Y, p.PointerOffset.X);
            float pDist = p.PointerOffset.Length();
            bool active = p.HoveredSlot >= 0;
            Color ptrCol = active
                ? new Color(highlight.R, highlight.G, highlight.B, 0.95f * alpha)
                : new Color(Vx.Muted.R, Vx.Muted.G, Vx.Muted.B, 0.55f * alpha);

            if (active)
            {
                DrawArcStroke(canvas, center, hubR + 2f, pAngle - 0.34f, pAngle + 0.34f, ptrCol, 3.2f, 16);
                // Crisp directional chevron sitting just outside the hub pointing toward the highlighted slice.
                Vector2 dir = new(MathF.Cos(pAngle), MathF.Sin(pAngle));
                Vector2 perp = new(-dir.Y, dir.X);
                Vector2 tip = center + dir * (hubR + 10f);
                Vector2 baseL = center + dir * (hubR + 2f) + perp * 5.5f;
                Vector2 baseR = center + dir * (hubR + 2f) - perp * 5.5f;
                canvas.DrawColoredPolygon(new[] { tip, baseL, baseR }, ptrCol);
            }

            // Subtle inner pointer dot inside hub when moving inside the cancel zone.
            float clampedDot = Mathf.Min(pDist, hubR * 0.72f);
            Vector2 dotPos = center + new Vector2(MathF.Cos(pAngle), MathF.Sin(pAngle)) * clampedDot;
            if (!active)
                DrawDisc(canvas, dotPos, 3.5f, new Color(Vx.Frost.R, Vx.Frost.G, Vx.Frost.B, 0.55f * alpha), 12);
        }

        // Hub readout: focus slot is hovered slot in gameplay, or hovered/selected slot in editor.
        int focusIdx = p.HoveredSlot >= 0 ? p.HoveredSlot : (p.EditorMode ? p.SelectedSlot : -1);
        WheelSlot focusSlot = focusIdx >= 0 && focusIdx < layer.Slots.Count ? layer.Slots[focusIdx] : WheelSlot.Empty;

        int titleFs = Math.Clamp((int)(hubR * 0.24f), 12, 22);
        int subFs = Math.Clamp((int)(hubR * 0.165f), 10, 15);
        int hintFs = Math.Clamp((int)(hubR * 0.135f), 9, 12);
        float maxTextW = hubR * 1.66f;

        if (!focusSlot.IsEmpty)
        {
            if (focusSlot.Kind == WheelSlotKind.Weapon)
            {
                Weapon? w = Weapons.ByName(focusSlot.Value);
                WheelSlotState st = p.ResolveState is not null ? p.ResolveState(focusSlot) : WheelSlotState.EditorPreview;
                bool hidden = !p.EditorMode && !st.Owned && p.UnownedStyle == WeaponWheelUnownedStyle.Hide;
                if (hidden)
                {
                    DrawHubIdle(canvas, center, hubR, layer.Name, layerIndex, p.Config.Layers.Count, p.EditorMode, p.BottomHint, alpha, titleFs, subFs, hintFs, maxTextW);
                    return;
                }

                Texture2D? icon = w is not null ? WeaponHud.Icon(w) : null;
                if (icon is not null)
                {
                    Vector2 ts = icon.GetSize();
                    if (ts.X > 0f && ts.Y > 0f)
                    {
                        float fit = Mathf.Min((hubR * 1.05f) / ts.X, (hubR * 0.44f) / ts.Y);
                        Vector2 sz = ts * fit;
                        Color tint = (p.EditorMode || st.Owned) ? new Color(1f, 1f, 1f, alpha) : new Color(0.55f, 0.6f, 0.68f, 0.65f * alpha);
                        canvas.DrawTextureRect(icon, new Rect2(center + new Vector2(-sz.X * 0.5f, -hubR * 0.52f), sz), false, tint);
                    }
                }

                string fullName = w is not null && !string.IsNullOrEmpty(w.DisplayName) ? w.DisplayName : focusSlot.Value;
                DrawFittedString(canvas, center + new Vector2(0f, hubR * 0.14f), fullName, Vx.Face.Display, titleFs, maxTextW,
                    new Color(1f, 1f, 1f, alpha));

                string status;
                Color statusCol;
                if (p.EditorMode)
                {
                    status = $"SLICE {focusIdx + 1}";
                    statusCol = new Color(highlight.R, highlight.G, highlight.B, 0.9f * alpha);
                }
                else if (!st.Owned)
                {
                    status = "NOT OWNED";
                    statusCol = new Color(Vx.Muted.R, Vx.Muted.G, Vx.Muted.B, 0.85f * alpha);
                }
                else if (!st.HasAmmo)
                {
                    status = "OUT OF AMMO";
                    statusCol = new Color(Vx.Red.R, Vx.Red.G, Vx.Red.B, 0.95f * alpha);
                }
                else if (st.Equipped)
                {
                    status = st.ShowAmmo && !st.UnlimitedAmmo ? $"EQUIPPED  •  {st.AmmoCount}" : "EQUIPPED";
                    statusCol = new Color(highlight.R, highlight.G, highlight.B, 0.95f * alpha);
                }
                else if (st.ShowAmmo)
                {
                    status = st.UnlimitedAmmo ? "UNLIMITED AMMO" : $"{st.AmmoCount} {AmmoLabel(w)}";
                    statusCol = new Color(Vx.Green.R, Vx.Green.G, Vx.Green.B, 0.95f * alpha);
                }
                else
                {
                    status = "READY";
                    statusCol = new Color(Vx.Green.R, Vx.Green.G, Vx.Green.B, 0.92f * alpha);
                }

                DrawFittedString(canvas, center + new Vector2(0f, hubR * 0.42f), status, Vx.Face.Semi, subFs, maxTextW, statusCol);
            }
            else if (focusSlot.Kind == WheelSlotKind.Layer)
            {
                int target = focusSlot.TargetLayerIndex;
                string targetName = target >= 0 && target < p.Config.Layers.Count ? p.Config.Layers[target].Name : $"Layer {target + 1}";
                DrawCenteredString(canvas, center + new Vector2(0f, -hubR * 0.30f), p.EditorMode ? "LAYER SWITCH" : "SWITCH LAYER",
                    Vx.Face.Semi, subFs, new Color(highlight.R, highlight.G, highlight.B, 0.9f * alpha));
                DrawFittedString(canvas, center + new Vector2(0f, hubR * 0.04f), targetName, Vx.Face.Display, titleFs, maxTextW,
                    new Color(1f, 1f, 1f, alpha));
                DrawCenteredString(canvas, center + new Vector2(0f, hubR * 0.38f),
                    p.EditorMode ? "DOUBLE-CLICK TO EDIT" : "CLICK OR RELEASE",
                    Vx.Face.Semi, hintFs, new Color(Vx.Muted.R, Vx.Muted.G, Vx.Muted.B, 0.85f * alpha));
            }
            else
            {
                bool isLast = focusSlot.Kind == WheelSlotKind.SpecialLast;
                DrawFittedString(canvas, center + new Vector2(0f, -hubR * 0.04f), isLast ? "Last Weapon" : "Best Weapon",
                    Vx.Face.Display, titleFs, maxTextW, new Color(1f, 1f, 1f, alpha));
                DrawCenteredString(canvas, center + new Vector2(0f, hubR * 0.30f),
                    isLast ? "PREVIOUSLY HELD" : "HIGHEST PRIORITY",
                    Vx.Face.Semi, subFs, new Color((isLast ? Vx.Amber : Vx.Green).R, (isLast ? Vx.Amber : Vx.Green).G, (isLast ? Vx.Amber : Vx.Green).B, 0.92f * alpha));
            }
        }
        else
        {
            DrawHubIdle(canvas, center, hubR, layer.Name, layerIndex, p.Config.Layers.Count, p.EditorMode, p.BottomHint, alpha, titleFs, subFs, hintFs, maxTextW);
        }
    }

    private static void DrawHubIdle(
        CanvasItem canvas,
        Vector2 center,
        float hubR,
        string layerName,
        int layerIndex,
        int layerCount,
        bool editorMode,
        string? bottomHint,
        float alpha,
        int titleFs,
        int subFs,
        int hintFs,
        float maxTextW)
    {
        if (layerCount > 1)
        {
            DrawCenteredString(canvas, center + new Vector2(0f, -hubR * 0.34f), $"LAYER {layerIndex + 1} OF {layerCount}",
                Vx.Face.Semi, hintFs, new Color(Vx.Cyan.R, Vx.Cyan.G, Vx.Cyan.B, 0.82f * alpha));
        }
        DrawFittedString(canvas, center + new Vector2(0f, -hubR * 0.02f), layerName, Vx.Face.Display, titleFs, maxTextW,
            new Color(Vx.Frost.R, Vx.Frost.G, Vx.Frost.B, 0.95f * alpha));
        string sub = editorMode ? "CLICK SLICE TO EDIT" : "CANCEL";
        DrawCenteredString(canvas, center + new Vector2(0f, hubR * 0.28f), sub, Vx.Face.Semi, subFs,
            new Color(Vx.Muted.R, Vx.Muted.G, Vx.Muted.B, 0.78f * alpha));
        if (!string.IsNullOrEmpty(bottomHint))
        {
            DrawFittedString(canvas, center + new Vector2(0f, hubR * 0.56f), bottomHint, Vx.Face.Body, hintFs, maxTextW,
                new Color(Vx.Muted.R, Vx.Muted.G, Vx.Muted.B, 0.65f * alpha));
        }
    }

    private static void DrawLayerPills(
        CanvasItem canvas,
        Vector2 center,
        float outerR,
        WeaponWheelConfig config,
        int activeLayer,
        float alpha,
        Color accent,
        Color highlight)
    {
        int count = config.Layers.Count;
        int fs = Math.Clamp((int)(outerR * 0.056f), 11, 16);
        float pillH = fs + 12f;
        float gap = 8f;
        Font font = Vx.Get(Vx.Face.Semi);

        float totalW = 0f;
        var widths = new float[count];
        var labels = new string[count];
        for (int i = 0; i < count; i++)
        {
            labels[i] = $"{i + 1}  {config.Layers[i].Name}";
            widths[i] = font.GetStringSize(labels[i], HorizontalAlignment.Left, -1, fs).X + 20f;
            totalW += widths[i];
            if (i > 0) totalW += gap;
        }

        float x = center.X - totalW * 0.5f;
        float y = center.Y - outerR - pillH - 22f;

        for (int i = 0; i < count; i++)
        {
            bool active = i == activeLayer;
            var rect = new Rect2(Mathf.Round(x), Mathf.Round(y), Mathf.Round(widths[i]), Mathf.Round(pillH));
            Color bg = active
                ? new Color(accent.R, accent.G, accent.B, 0.90f * alpha)
                : new Color(Vx.Ink.R, Vx.Ink.G, Vx.Ink.B, 0.78f * alpha);
            canvas.DrawRect(rect, bg);
            canvas.DrawRect(rect.Grow(-0.5f),
                active ? new Color(highlight.R, highlight.G, highlight.B, alpha) : new Color(0.75f, 0.84f, 0.94f, 0.25f * alpha),
                false, 1.2f);
            Color ink = active ? new Color(Vx.OnBlue.R, Vx.OnBlue.G, Vx.OnBlue.B, alpha) : new Color(Vx.ChipText.R, Vx.ChipText.G, Vx.ChipText.B, 0.85f * alpha);
            DrawCenteredString(canvas, rect.GetCenter(), labels[i], Vx.Face.Semi, fs, ink);
            x += widths[i] + gap;
        }
    }

    // ------------------------------------------------------------------------------------------ geometry helpers

    private static Color ResolveSlotAccent(WheelSlot slot, Weapon? weapon, Color accent, Color highlight) => slot.Kind switch
    {
        WheelSlotKind.Weapon when weapon is not null => BrightenColor(WeaponHud.ColorOf(weapon)),
        WheelSlotKind.Layer => highlight,
        WheelSlotKind.SpecialLast => Vx.Amber,
        WheelSlotKind.SpecialBest => Vx.Green,
        _ => accent,
    };

    private static Color BrightenColor(Color c)
    {
        // Keep dark weapon colors (like machinegun or blaster) vivid enough for UI highlights.
        float lum = c.R * 0.299f + c.G * 0.587f + c.B * 0.114f;
        if (lum < 0.35f)
            return new Color(Mathf.Lerp(c.R, 1f, 0.35f), Mathf.Lerp(c.G, 1f, 0.35f), Mathf.Lerp(c.B, 1f, 0.35f), 1f);
        return new Color(c.R, c.G, c.B, 1f);
    }

    private static string ShortWeaponName(Weapon? w, string netName)
    {
        string name = w is not null && !string.IsNullOrEmpty(w.DisplayName) ? w.DisplayName : netName;
        return name switch
        {
            "MachineGun" => "MachineGun",
            "Heavy Laser Assault Cannon" => "HLAC",
            "Overkill MachineGun" => "OK MG",
            "Overkill Shotgun" => "OK Shotgun",
            "Overkill Heavy Machine Gun" => "OK HMG",
            "Overkill Rocket Propelled Chainsaw" => "OK RPC",
            "Overkill Nex" => "OK Nex",
            "Grappling Hook" => "Hook",
            "Mine Layer" => "Mine Layer",
            _ => name,
        };
    }

    private static string AmmoLabel(Weapon? w) => w is null ? "AMMO" : WeaponHud.AmmoType(w) switch
    {
        ResourceType.Shells => "SHELLS",
        ResourceType.Bullets => "BULLETS",
        ResourceType.Rockets => "ROCKETS",
        ResourceType.Cells => "CELLS",
        ResourceType.Fuel => "FUEL",
        _ => "AMMO",
    };

    private static void DrawAnnularWedge(CanvasItem canvas, Vector2 center, float rIn, float rOut, float startAngle, float endAngle, Color fill)
    {
        if (fill.A <= 0.002f || rOut <= rIn)
            return;
        int steps = ArcStepsPerWedge;
        var pts = new Vector2[(steps + 1) * 2];
        for (int i = 0; i <= steps; i++)
        {
            float t = i / (float)steps;
            float a = Mathf.Lerp(startAngle, endAngle, t);
            pts[i] = center + new Vector2(MathF.Cos(a), MathF.Sin(a)) * rOut;
        }
        for (int i = 0; i <= steps; i++)
        {
            float t = 1f - i / (float)steps;
            float a = Mathf.Lerp(startAngle, endAngle, t);
            pts[steps + 1 + i] = center + new Vector2(MathF.Cos(a), MathF.Sin(a)) * rIn;
        }
        canvas.DrawColoredPolygon(pts, fill);
    }

    private static void DrawAnnularOutline(CanvasItem canvas, Vector2 center, float rIn, float rOut, float startAngle, float endAngle, Color col, float width)
    {
        if (col.A <= 0.002f || rOut <= rIn)
            return;
        int steps = ArcStepsPerWedge;
        var pts = new Vector2[(steps + 1) * 2 + 1];
        for (int i = 0; i <= steps; i++)
        {
            float t = i / (float)steps;
            float a = Mathf.Lerp(startAngle, endAngle, t);
            pts[i] = center + new Vector2(MathF.Cos(a), MathF.Sin(a)) * rOut;
        }
        for (int i = 0; i <= steps; i++)
        {
            float t = 1f - i / (float)steps;
            float a = Mathf.Lerp(startAngle, endAngle, t);
            pts[steps + 1 + i] = center + new Vector2(MathF.Cos(a), MathF.Sin(a)) * rIn;
        }
        pts[^1] = pts[0];
        canvas.DrawPolyline(pts, col, width, true);
    }

    private static void DrawDisc(CanvasItem canvas, Vector2 center, float radius, Color fill, int segments)
    {
        if (fill.A <= 0.002f || radius <= 0.5f)
            return;
        var pts = new Vector2[segments];
        for (int i = 0; i < segments; i++)
        {
            float a = i * WeaponWheelMath.TwoPi / segments;
            pts[i] = center + new Vector2(MathF.Cos(a), MathF.Sin(a)) * radius;
        }
        canvas.DrawColoredPolygon(pts, fill);
    }

    private static void DrawRingOutline(CanvasItem canvas, Vector2 center, float radius, Color col, float width, int segments)
    {
        if (col.A <= 0.002f || radius <= 0.5f)
            return;
        var pts = new Vector2[segments + 1];
        for (int i = 0; i <= segments; i++)
        {
            float a = i * WeaponWheelMath.TwoPi / segments;
            pts[i] = center + new Vector2(MathF.Cos(a), MathF.Sin(a)) * radius;
        }
        canvas.DrawPolyline(pts, col, width, true);
    }

    private static void DrawArcStroke(CanvasItem canvas, Vector2 center, float radius, float startAngle, float endAngle, Color col, float width, int steps)
    {
        if (col.A <= 0.002f || radius <= 0.5f)
            return;
        var pts = new Vector2[steps + 1];
        for (int i = 0; i <= steps; i++)
        {
            float a = Mathf.Lerp(startAngle, endAngle, i / (float)steps);
            pts[i] = center + new Vector2(MathF.Cos(a), MathF.Sin(a)) * radius;
        }
        canvas.DrawPolyline(pts, col, width, true);
    }

    private static void DrawCenteredString(CanvasItem canvas, Vector2 center, string text, Vx.Face face, int fontSize, Color color)
    {
        if (string.IsNullOrEmpty(text) || color.A <= 0.005f)
            return;
        Font font = Vx.Get(face);
        Vector2 size = font.GetStringSize(text, HorizontalAlignment.Left, -1, fontSize);
        float x = Mathf.Round(center.X - size.X * 0.5f);
        float baseline = Mathf.Round(center.Y + fontSize * 0.34f);
        canvas.DrawString(font, new Vector2(x + 1f, baseline + 1f), text, HorizontalAlignment.Left, -1, fontSize,
            new Color(0f, 0f, 0f, 0.55f * color.A));
        canvas.DrawString(font, new Vector2(x, baseline), text, HorizontalAlignment.Left, -1, fontSize, color);
    }

    private static void DrawFittedString(CanvasItem canvas, Vector2 center, string text, Vx.Face face, int fontSize, float maxWidth, Color color)
    {
        if (string.IsNullOrEmpty(text) || maxWidth <= 8f || color.A <= 0.005f)
            return;
        Font font = Vx.Get(face);
        int fs = fontSize;
        int minFs = Math.Max(9, fontSize - 3);
        while (fs > minFs && font.GetStringSize(text, HorizontalAlignment.Left, -1, fs).X > maxWidth)
            fs--;

        string shown = text;
        if (font.GetStringSize(shown, HorizontalAlignment.Left, -1, fs).X > maxWidth)
        {
            int lo = 1, hi = text.Length;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (font.GetStringSize(text[..mid].TrimEnd() + "…", HorizontalAlignment.Left, -1, fs).X <= maxWidth)
                    lo = mid;
                else
                    hi = mid - 1;
            }
            shown = text[..lo].TrimEnd() + "…";
        }
        DrawCenteredString(canvas, center, shown, face, fs, color);
    }
}
