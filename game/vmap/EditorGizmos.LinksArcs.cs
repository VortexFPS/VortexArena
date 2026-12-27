using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Formats.Vmap;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Vmap;

/// <summary>
/// Entity target link arrows and ballistic jump-pad trajectory arc gizmos (backlog T15).
///
/// Links and arcs are cached per <c>(Document, GeometryVersion)</c> so steady frames incur zero link
/// resolution or brush ray-tracing overhead; only the live drag preview arc while re-aiming a pad
/// evaluates dynamically.
/// </summary>
public sealed partial class EditorGizmos
{
    private static readonly Color LinkTriggerColor = new(1f, 0.78f, 0.25f, 0.90f);
    private static readonly Color LinkTeleporterColor = new(0.85f, 0.40f, 1f, 0.92f);
    private static readonly Color LinkJumpPadColor = new(0.25f, 0.92f, 1f, 0.85f);
    private static readonly Color LinkGenericColor = new(1f, 0.55f, 0.90f, 0.85f);

    private static readonly Color JumpPadArcClearColor = new(0.30f, 0.95f, 0.65f, 0.95f);
    private static readonly Color JumpPadArcBlockedColor = new(1f, 0.35f, 0.30f, 0.95f);
    private static readonly Color JumpPadApexColor = new(1f, 0.90f, 0.35f, 0.95f);
    private static readonly Color JumpPadTargetHoverColor = new(1f, 0.95f, 0.40f, 1f);
    private static readonly Color JumpPadPreviewColor = new(1f, 0.65f, 0.20f, 0.95f);

    private VmapDocument? _cachedLinksDoc;
    private int _cachedLinksGeomVersion = -1;
    private uint _cachedLinksBlockVersion;
    private bool _cachedLinksBuilt;
    private bool _cachedArcsBuilt;
    private List<VmapEntityLink> _cachedLinks = new();
    private List<JumpPadArc> _cachedJumpPadArcs = new();

    private void EnsureLinksCache(VmapDocument doc, int geometryVersion, bool wantLinks, bool wantArcs)
    {
        uint blockVersion = doc.Blocks.BlockVersion;
        if (!ReferenceEquals(doc, _cachedLinksDoc))
        {
            _cachedLinksDoc = doc;
            _cachedLinksGeomVersion = geometryVersion;
            _cachedLinksBlockVersion = blockVersion;
            _cachedLinksBuilt = false;
            _cachedArcsBuilt = false;
            // Clear stale arcs/links immediately on document switch so previous-map geometry never bleeds across maps.
            _cachedLinks = new List<VmapEntityLink>();
            _cachedJumpPadArcs = new List<JumpPadArc>();
        }
        else if (geometryVersion != _cachedLinksGeomVersion || blockVersion != _cachedLinksBlockVersion)
        {
            if (geometryVersion != _cachedLinksGeomVersion)
                _cachedLinksBuilt = false;
            _cachedLinksGeomVersion = geometryVersion;
            _cachedLinksBlockVersion = blockVersion;
            _cachedArcsBuilt = false;
        }

        if (wantLinks && !_cachedLinksBuilt)
        {
            _cachedLinks = VmapEntityLinks.GetCachedLinks(doc, geometryVersion);
            _cachedLinksBuilt = true;
        }

        if (wantArcs && !_cachedArcsBuilt)
        {
            if (VmapEntityLinks.TryStepCachedJumpPadArcs(doc, geometryVersion, maxMillis: 1.5, out List<JumpPadArc> arcs))
            {
                _cachedJumpPadArcs = arcs;
                _cachedArcsBuilt = true;
            }
            else if (arcs.Count > 0)
            {
                _cachedJumpPadArcs = arcs;
            }
        }
    }

    private bool DrawEntityLinksAndJumpPads(EditorController c, VmapDocument doc)
    {
        EnsureLinksCache(doc, c.GeometryVersion, c.ShowEntityLinks, c.ShowJumpPadArcs);

        NVec3 eye = c.OverlayCenter;
        float range = MathF.Max(c.OverlayRange, 2048f);
        float rangeSq = range * range;
        bool drew = false;

        // 1) Directed entity target links (excluding jump pads when arcs are already drawn for them).
        if (c.ShowEntityLinks && _cachedLinks.Count > 0)
        {
            for (int i = 0; i < _cachedLinks.Count; i++)
            {
                VmapEntityLink link = _cachedLinks[i];
                if (c.ShowJumpPadArcs && link.LinkKind == EntityLinkKind.JumpPad)
                    continue;

                if ((link.SourcePos - eye).LengthSquared() > rangeSq
                    && (link.TargetPos - eye).LengthSquared() > rangeSq)
                {
                    continue;
                }

                Color color = link.LinkKind switch
                {
                    EntityLinkKind.Trigger => LinkTriggerColor,
                    EntityLinkKind.Teleporter => LinkTeleporterColor,
                    EntityLinkKind.JumpPad => LinkJumpPadColor,
                    _ => LinkGenericColor,
                };

                DrawLinkArrow(link.SourcePos, link.TargetPos, color);
                drew = true;
            }
        }

        // 2) Exact ballistic jump-pad arcs, apex markers, and landing rings.
        if (c.ShowJumpPadArcs)
        {
            for (int i = 0; i < _cachedJumpPadArcs.Count; i++)
            {
                JumpPadArc arc = _cachedJumpPadArcs[i];
                if ((arc.StartPos - eye).LengthSquared() > rangeSq
                    && (arc.LandingPos - eye).LengthSquared() > rangeSq)
                {
                    continue;
                }

                bool blocked = arc.HitsCeiling || arc.MissesTarget;
                Color arcColor = blocked ? JumpPadArcBlockedColor : JumpPadArcClearColor;
                DrawArcPolyline(arc.Points, arcColor);

                // Apex cross marker
                DrawCross(arc.Apex, VertexMarker * 1.4f, JumpPadApexColor);

                // Landing ring + target cross
                bool isHoveredHandle = c.JumpPadTargetHandle is { } h
                    && (h.Tip - arc.TargetPos).LengthSquared() < 1f
                    && c.HoverJumpPadTarget;
                Color ringColor = isHoveredHandle ? JumpPadTargetHoverColor : arcColor;
                float ringRadius = isHoveredHandle ? 22f : 18f;

                DrawRing(arc.LandingPos, NVec3.UnitZ, ringRadius, ringColor);
                DrawCross(arc.LandingPos, VertexMarker * 1.6f, ringColor);

                // If blocked before TargetPos, also draw a dashed indicator to the intended target so
                // the mapper immediately sees why the pad missed.
                if (blocked && (arc.TargetPos - arc.LandingPos).LengthSquared() > 16f)
                {
                    DrawDashedLine(arc.LandingPos, arc.TargetPos, JumpPadArcBlockedColor, dashLength: 10f, gapLength: 8f);
                    DrawRing(arc.TargetPos, NVec3.UnitZ, 16f, isHoveredHandle ? JumpPadTargetHoverColor : LinkJumpPadColor);
                }

                drew = true;
            }

            // 3) Live preview arc while dragging a jump pad's landing target handle.
            if (c.IsDraggingJumpPadTarget && doc.FindEntity(c.DraggingJumpPadId) is { } dragPad)
            {
                NVec3 startPos = VmapEntityLinks.GetEntityPosition(doc, dragPad);
                NVec3 previewTarget = c.DraggingJumpPadPreviewPos;
                float ht = KeyFloat(dragPad, "height", 0f);
                (NVec3 vel, float tFlight) = VmapEntityLinks.CalculateJumpPadVelocity(startPos, previewTarget, ht);

                if (tFlight > 1e-4f)
                {
                    const int steps = 28;
                    NVec3 prev = startPos;
                    for (int s = 1; s <= steps; s++)
                    {
                        float t = tFlight * s / steps;
                        NVec3 next = s == steps
                            ? previewTarget
                            : startPos + vel * t + new NVec3(0f, 0f, -0.5f * VmapEntityLinks.DefaultGravity * t * t);
                        Line(prev, next, JumpPadPreviewColor);
                        prev = next;
                    }
                }
                else
                {
                    Line(startPos, previewTarget, JumpPadPreviewColor);
                }

                DrawRing(previewTarget, NVec3.UnitZ, 22f, JumpPadPreviewColor);
                DrawCross(previewTarget, VertexMarker * 2f, JumpPadPreviewColor);
                drew = true;
            }
            else if (c.JumpPadTargetHandle is { } activeHandle)
            {
                Color handleColor = c.HoverJumpPadTarget ? JumpPadTargetHoverColor : LinkJumpPadColor;
                DrawRing(activeHandle.Tip, NVec3.UnitZ, activeHandle.Radius, handleColor);
                drew = true;
            }
        }

        return drew;
    }

    private void DrawArcPolyline(NVec3[] points, Color color)
    {
        if (points.Length < 2)
            return;
        for (int i = 0; i + 1 < points.Length; i++)
            Line(points[i], points[i + 1], color);
    }

    private void DrawLinkArrow(NVec3 from, NVec3 to, Color color)
    {
        NVec3 diff = to - from;
        float len = diff.Length();
        if (len < 1e-3f)
            return;

        Line(from, to, color);

        NVec3 dir = diff / len;
        (NVec3 u, NVec3 v) = Perpendiculars(dir);
        float head = Math.Clamp(len * 0.12f, 8f, 20f);
        // Place chevron near the target end (and midpoint for long links) so direction reads from any angle.
        NVec3 tip = to - dir * MathF.Min(12f, len * 0.25f);
        NVec3 baseP = tip - dir * head;
        Line(tip, baseP + u * (head * 0.45f), color);
        Line(tip, baseP - u * (head * 0.45f), color);
        Line(tip, baseP + v * (head * 0.45f), color);
        Line(tip, baseP - v * (head * 0.45f), color);
        DrawCross(to, VertexMarker * 1.2f, color);
    }
}
