using System;
using Godot;
using VortexArena.Formats.Vmap;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Vmap;

/// <summary>
/// 3D Blocks workspace gizmos (backlog K4, K5 &amp; K6, overhaul plan §8 mockup 5):
/// <list type="bullet">
///   <item>Translucent amber wireframe + soft face wash for the single-block ghost or multi-block
///         Hold-RMB Fill box (distinguishing <see cref="BlockFillMode.Solid"/>, <see cref="BlockFillMode.Hollow"/>,
///         and <see cref="BlockFillMode.Frame"/>), plus anchor marker at <c>FillStartCell</c>.</item>
///   <item>Coral-red wireframe + wash for Hold-LMB Box Break drags and refused placements.</item>
///   <item>Footprint &amp; cell preview for K5 <see cref="VmapSavedBuild"/> stamps before clicking.</item>
///   <item>Live ballistic jump-pad trajectory arc preview during K6 two-click jump-pad aiming, plus
///         violet link line during two-click teleporter placement.</item>
/// </list>
/// </summary>
public sealed partial class EditorGizmos
{
    private static readonly Color BlockGhostAmber = new(1f, 0.62f, 0.14f, 0.95f);
    private static readonly Color BlockGhostRefused = new(1f, 0.34f, 0.38f, 0.95f);
    private static readonly Color BlockHitOutline = new(0.85f, 0.92f, 1f, 0.65f);
    private static readonly Color BlockBreakRed = new(1f, 0.36f, 0.32f, 0.95f);
    private static readonly Color BlockStampCyan = new(0.32f, 0.88f, 1f, 0.92f);
    private static readonly Color BlockStartAnchor = new(1f, 0.92f, 0.45f, 1f);

    private bool DrawBlocksWorkspaceGhost(EditorController c, VmapDocument doc)
    {
        if (!c.BlocksWorkspaceActive)
            return false;

        BlockBuildToolState state = c.Blocks;
        BlocksAimResult aim = c.BlocksAim;
        VmapBlockLayer blocks = doc.Blocks;
        int bs = blocks.BlockSize;
        bool drew = false;

        // 1) Two-click Jump Pad / Teleporter live preview (K6)
        if (state.PendingTwoClick is { } pending)
        {
            DrawRing(pending.PadOrigin, NVec3.UnitZ, MathF.Max(14f, bs * 0.45f), BlockGhostAmber);
            DrawCross(pending.PadOrigin, VertexMarker * 1.4f, BlockGhostAmber);
            drew = true;

            if (pending.Mode == BlocksPlacementMode.TwoClickJumpPad && c.PendingJumpPadPreviewArc is { } arc)
            {
                bool blocked = arc.HitsCeiling || arc.MissesTarget;
                Color arcColor = blocked ? JumpPadArcBlockedColor : JumpPadArcClearColor;
                DrawArcPolyline(arc.Points, arcColor);
                DrawCross(arc.Apex, VertexMarker * 1.6f, JumpPadApexColor);
                DrawRing(arc.LandingPos, NVec3.UnitZ, 20f, arcColor);
                DrawCross(arc.LandingPos, VertexMarker * 1.6f, arcColor);
                if (blocked && (arc.TargetPos - arc.LandingPos).LengthSquared() > 16f)
                {
                    DrawDashedLine(arc.LandingPos, arc.TargetPos, JumpPadArcBlockedColor, 10f, 8f);
                    DrawRing(arc.TargetPos, NVec3.UnitZ, 16f, BlockGhostAmber);
                }
            }
            else if (pending.Mode == BlocksPlacementMode.TwoClickTeleporter && aim.HasHit)
            {
                NVec3 dstPos = blocks.CellToWorldCenter(aim.PlaceCell);
                DrawDashedLine(pending.PadOrigin, dstPos, LinkTeleporterColor, 12f, 8f);
                DrawAabb(blocks.CellToWorldMin(aim.PlaceCell), blocks.CellToWorldMax(aim.PlaceCell), LinkTeleporterColor);
                DrawRing(dstPos, NVec3.UnitZ, MathF.Max(14f, bs * 0.45f), LinkTeleporterColor);
            }

            return drew;
        }

        if (!aim.HasHit)
            return false;

        // 2) Active Hold-RMB Fill or Hold-LMB Box Break drag ghost (K4)
        if (aim.IsDragActive)
        {
            NVec3 boxMin = blocks.CellToWorldMin(aim.BoxMin);
            NVec3 boxMax = blocks.CellToWorldMax(aim.BoxMax);

            Color wire = aim.DragMode == BlocksDragMode.BreakBox
                ? BlockBreakRed
                : (aim.CanPlace ? BlockGhostAmber : BlockGhostRefused);

            DrawAabb(boxMin, boxMax, wire);
            FillAabb(boxMin, boxMax, new Color(wire.R, wire.G, wire.B, 0.14f));

            // Visual inner cue for Hollow / Frame fill modes so wheel cycling reads immediately in 3D.
            if (aim.DragMode == BlocksDragMode.PlaceFill && state.ActiveFillMode == BlockFillMode.Hollow
                && aim.BoxWidthCells >= 3 && aim.BoxDepthCells >= 3 && aim.BoxHeightCells >= 3)
            {
                var inset = new NVec3(bs, bs, bs);
                DrawAabb(boxMin + inset, boxMax - inset, new Color(wire.R, wire.G, wire.B, 0.45f));
            }
            else if (aim.DragMode == BlocksDragMode.PlaceFill && state.ActiveFillMode == BlockFillMode.Frame)
            {
                // Highlight the 4 vertical corner posts distinctly for Frame mode.
                DrawAabb(boxMin, boxMin + new NVec3(bs, bs, boxMax.Z - boxMin.Z), new Color(wire.R, wire.G, wire.B, 0.65f));
            }

            // "started here" anchor marker (Mockup 5)
            if (state.FillStartCell is { } anchor)
            {
                NVec3 anchorCenter = blocks.CellToWorldCenter(anchor);
                DrawCross(anchorCenter, MathF.Max(6f, bs * 0.22f), BlockStartAnchor);
                DrawRing(anchorCenter, NVec3.UnitZ, MathF.Max(8f, bs * 0.30f), BlockStartAnchor);
            }

            return true;
        }

        // 3) Resting aim: subtle outline on the aimed block (break target) + translucent ghost on PlaceCell
        if (aim.HitKind == BlocksHitKind.Block && aim.CanBreak)
        {
            NVec3 hitMin = blocks.CellToWorldMin(aim.HitCell);
            NVec3 hitMax = blocks.CellToWorldMax(aim.HitCell);
            DrawAabb(hitMin, hitMax, BlockHitOutline);
            drew = true;
        }

        if (state.ActiveSlot.Kind == BlocksSlotKind.SavedBuild
            && state.FindSavedBuild(state.ActiveSlot.ItemId) is { } stamp)
        {
            BlockCoord rotSize = stamp.RotatedSize(state.ActiveRotation);
            NVec3 sMin = blocks.CellToWorldMin(aim.PlaceCell);
            NVec3 sMax = blocks.CellToWorldMin(aim.PlaceCell + rotSize);
            Color wire = aim.CanPlace ? BlockStampCyan : BlockGhostRefused;
            DrawAabb(sMin, sMax, wire);
            FillAabb(sMin, sMax, new Color(wire.R, wire.G, wire.B, 0.12f));

            // Preview individual cells for compact stamps (<= 64 cells) so placement aligns precisely.
            int cap = Math.Min(stamp.Cells.Count, 64);
            for (int i = 0; i < cap; i++)
            {
                SavedBuildCell rc = VmapSavedBuild.RotateCell(stamp.Cells[i], stamp.Size.X, stamp.Size.Y, state.ActiveRotation);
                var cc = new BlockCoord(aim.PlaceCell.X + rc.Dx, aim.PlaceCell.Y + rc.Dy, aim.PlaceCell.Z + rc.Dz);
                DrawAabb(blocks.CellToWorldMin(cc), blocks.CellToWorldMax(cc), new Color(wire.R, wire.G, wire.B, 0.45f));
            }
            return true;
        }

        NVec3 placeMin = blocks.CellToWorldMin(aim.PlaceCell);
        NVec3 placeMax = blocks.CellToWorldMax(aim.PlaceCell);

        // Adjust vertical preview bounds for half-height slabs so top/bottom slab reads clearly before placing.
        if (state.ActiveSlot.Kind == BlocksSlotKind.Material && state.ActiveShape == BlockShape.Slab)
        {
            bool topHalf = (state.ActiveFlags & BlockCell.FlagTopHalf) != 0;
            float midZ = (placeMin.Z + placeMax.Z) * 0.5f;
            if (topHalf) placeMin = new NVec3(placeMin.X, placeMin.Y, midZ);
            else placeMax = new NVec3(placeMax.X, placeMax.Y, midZ);
        }

        Color ghostWire = aim.CanPlace ? BlockGhostAmber : BlockGhostRefused;
        DrawAabb(placeMin, placeMax, ghostWire);
        FillAabb(placeMin, placeMax, new Color(ghostWire.R, ghostWire.G, ghostWire.B, 0.15f));

        // Facing arrow for oriented shapes or gameplay spawns/teleporters.
        bool showArrow = (state.ActiveSlot.Kind == BlocksSlotKind.Material
                          && state.ActiveShape is BlockShape.Ramp or BlockShape.Stairs or BlockShape.Arch)
            || state.ActiveSlot.Kind == BlocksSlotKind.GameplayPiece;
        if (showArrow)
        {
            NVec3 dir = (state.ActiveRotation & 3) switch
            {
                1 => NVec3.UnitY,
                2 => -NVec3.UnitX,
                3 => -NVec3.UnitY,
                _ => NVec3.UnitX,
            };
            NVec3 center = (placeMin + placeMax) * 0.5f;
            DrawArrow(center, dir, bs * 0.45f, BlockStartAnchor);
        }

        return true;
    }

    private void FillAabb(NVec3 mins, NVec3 maxs, Color color)
    {
        Vector3 p000 = Coords.ToGodot(new NVec3(mins.X, mins.Y, mins.Z));
        Vector3 p100 = Coords.ToGodot(new NVec3(maxs.X, mins.Y, mins.Z));
        Vector3 p110 = Coords.ToGodot(new NVec3(maxs.X, maxs.Y, mins.Z));
        Vector3 p010 = Coords.ToGodot(new NVec3(mins.X, maxs.Y, mins.Z));

        Vector3 p001 = Coords.ToGodot(new NVec3(mins.X, mins.Y, maxs.Z));
        Vector3 p101 = Coords.ToGodot(new NVec3(maxs.X, mins.Y, maxs.Z));
        Vector3 p111 = Coords.ToGodot(new NVec3(maxs.X, maxs.Y, maxs.Z));
        Vector3 p011 = Coords.ToGodot(new NVec3(mins.X, maxs.Y, maxs.Z));

        FillQuad(p001, p101, p111, p011, color); // +Z top
        FillQuad(p000, p010, p110, p100, color); // -Z bottom
        FillQuad(p000, p100, p101, p001, color); // -Y
        FillQuad(p010, p011, p111, p110, color); // +Y
        FillQuad(p000, p001, p011, p010, color); // -X
        FillQuad(p100, p110, p111, p101, color); // +X
    }

    private void FillQuad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Color color)
    {
        _fills.Add((a, b, c, color));
        _fills.Add((a, c, d, color));
    }
}
