// Port of common/mutators/mutator/damagetext/cl_damagetext.qc (the CSQC DamageText draw class) +
// damagetext.qh. The server producer is DamagetextMutator (VortexArena.Common); this is the client draw.

using System.Collections.Generic;
using Godot;
using VortexArena.Game.Text;   // DpText: DarkPlaces-accurate text (font slots, baked outline, colour lift)
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Game.Hud;   // HudText (drawcolorcodedstring2) + HudPanel.HudFont (Xonotic HUD font)
using VortexArena.Net;

namespace VortexArena.Game.Client;

/// <summary>
/// Floating damage numbers (client draw) — port of the CSQC <c>DamageText</c> class in
/// common/mutators/mutator/damagetext/cl_damagetext.qc. The server sends a <see cref="DamageNumberWire"/> per hit
/// (the actual health/armor removed + the pre-split potential + the DTFLAG_* flags) to those who may see it; this
/// layer draws the number at the victim's location, fading/shrinking/moving it over its lifetime per the ~30
/// <c>cl_damagetext_*</c> cvars. The numbers of the player's own shots appear before the server confirms them
/// (<see cref="Predict"/>).
///
/// The number-formatting + size math is in <see cref="DamageTextFormat"/> (a pure, Godot-free helper) so it's
/// unit-testable; this node is the thin Godot draw wrapper. World-space numbers project through the host's
/// <see cref="Camera3D"/> (QC project_3d_to_2d); when the target's location isn't known the QC version falls
/// back to a 2D screen position, which here is the simple "no camera / behind camera" path.
///
/// Faithful to QC: the friendlyfire filter (cl_damagetext_friendlyfire 0/1/2), grouping/accumulation by
/// server target index (DTFLAG_STOP_ACCUMULATION + the accumulate alpha/lifetime gates), the
/// <c>cl_damagetext_format</c> token replacement, the size mapping (map_bound_ranges over potential), the
/// per-frame fade (alpha_lifetime), shrink (2d_size_lifetime) and move (velocity_world placed along the view
/// basis forward/right/up like QC, plus velocity_screen), and the 2D-vs-3D placement heuristics: a number
/// switches to a fixed 2D screen position (with the <c>cl_damagetext_2d_overlap_offset</c> stagger and the 2D
/// fade/shrink lifetimes) when the local view is playing/following a player and the victim is either within
/// <c>cl_damagetext_2d_close_range</c> of the view origin or off-screen (<c>cl_damagetext_2d_out_of_view</c>),
/// otherwise it's a world number projected through the camera. The label is drawn with color codes honoured
/// (<see cref="HudText.Parse"/> = QC <c>drawcolorcodedstring2</c>) in the Xonotic HUD font
/// (<see cref="HudPanel.HudFont"/>); per-weapon color and the verbose/hide-redundant format variants via cvars.
/// </summary>
public partial class DamageTextLayer : Control
{
    /// <summary>The host's 3D camera, for projecting world hit positions to screen (QC project_3d_to_2d).</summary>
    public Camera3D? Camera { get; set; }

    private sealed class Item
    {
        public int Group;            // QC m_group (the target's network id) — accumulation key
        public bool SpawnParity;     // which life of the target's it counts
        public Vector3 WorldPos;     // QC origin (world) when 3D
        public bool ScreenCoords;    // QC m_screen_coords
        public Vector2 ScreenPos;    // QC origin (screen) when 2D
        public float HitTime;        // QC hit_time
        public float Health, Armor, Potential; // QC m_healthdamage/m_armordamage/m_potential_damage (×PRECISION)
        public readonly List<(int Id, float Amount)> Predicted = new(0); // not confirmed yet (×PRECISION)
        public int DeathTypeColorKey; // for per-weapon color (the weapon RegistryId, or -1)
        public bool FriendlyFire;    // QC m_friendlyfire
        public float Alpha;          // QC alpha (initial)
        public float FadeRate;       // QC fade_rate
        public float ShrinkRate;     // QC m_shrink_rate
        public float Size;           // QC m_size
        public string Text = "";     // QC text

        // Cached parsed color-coded runs & measured width at the constant size_max cell (0 allocs per draw frame).
        public string? CachedText;
        public Color CachedBaseRgb;
        public int CachedCell;
        public List<HudText.Run>? CachedRuns;
        public float CachedCellWidth;
    }

    private readonly List<Item> _items = new();
    private const float TakeBackTime = 0.15f; // how fast a number the server did not confirm fades out
    private int _screenCount; // QC DamageText_screen_count (stagger for 2D overlap)

    public override void _Ready()
    {
        // The HUD must NEVER eat mouse input (QC hud_cursormode off) — a full-rect Control defaults to
        // MouseFilter.Stop, which would consume mouse-look motion + fire clicks in the GUI layer before they
        // reach NetGame/PlayerController._UnhandledInput. Mirror every other HUD Control (HudManager:194,
        // ViewEffects:109) and pass input straight through.
        MouseFilter = MouseFilterEnum.Ignore;
    }

    /// <summary>[T76] Drop every floating damage number (replay ClearTransients, spec §7).</summary>
    public void Clear()
    {
        if (_items.Count == 0)
            return;
        _items.Clear();
        _screenCount = 0;
        QueueRedraw();
    }

    public override void _Process(double delta) => TickFrame(delta);

    internal void TickFrame(double delta)
    {
        using var _scope = FrameProfiler.Scope("damagetext"); // [profiling] §18: out of proc:other
        // (perf 2026-08-03) Nothing to prune or draw with no live items — skip the config read + prune loop,
        // matching the early-out EffectSystem and DecalSplats already use. Damage text is bursty, so the
        // empty case is the common one.
        if (_items.Count == 0)
            return;
        // Prune dead items (alpha/size/lifetime expired) without allocating a closure, and request a redraw.
        float now = Now();
        var cfg = DamageTextConfig.Read();
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            Item it = _items[i];
            float since = now - it.HitTime;
            float a = it.Alpha - since * it.FadeRate;
            float s = it.Size - since * it.ShrinkRate * it.Size;
            bool hasLifetime = cfg.Lifetime < 0f || since < cfg.Lifetime;
            if (a <= 0f || s <= 0f || !hasLifetime)
            {
                if (_screenCount > 0) --_screenCount; // QC DESTRUCTOR: --DamageText_screen_count
                _items.RemoveAt(i);
            }
        }
        QueueRedraw();
    }

    /// <summary>
    /// Show a damage number the server sent (QC NET_HANDLE(damagetext) → NEW(DamageText)).
    /// <paramref name="worldPos"/> is the victim's place in Godot's world; <paramref name="spawnParity"/> tells this
    /// life of theirs from the next. <paramref name="canUse2d"/> mirrors QC <c>spectatee_status != -1</c> (the local
    /// view is playing or following a player, so it has a meaningful view origin); when false the 2D heuristics are
    /// skipped (a free-fly observer always gets a world number).
    ///
    /// <para><paramref name="predicted"/> is the predicted number this one stands for, 0 for none. The server's
    /// amounts then take its place without a new number appearing.</para>
    /// </summary>
    public void Add(in DamageNumberWire number, int predicted, Vector3 worldPos, bool spawnParity, bool canUse2d)
    {
        var cfg = DamageTextConfig.Read();
        if (cfg.Enabled == 0) return;

        // QC the wire splits health/armor/potential per the BIG_*/NO_* flags; the server already gave us the
        // un-multiplied amounts, so just scale by the precision multiplier to match the QC stored fields.
        float health = number.Health * DamageTextWire.PrecisionMultiplier;
        float armor = number.Armor * DamageTextWire.PrecisionMultiplier;
        float potential = number.Potential * DamageTextWire.PrecisionMultiplier;

        // Friendly-fire filter (QC: 0 never; 1 only when >0 damage; 2 always).
        bool friendlyFire = (number.Flags & DamageTextWire.FlagSameTeam) != 0;
        if (friendlyFire)
        {
            if (cfg.FriendlyFire == 0) return;
            if (cfg.FriendlyFire == 1 && health == 0f && armor == 0f) return;
        }

        Item? item = predicted != 0 ? RemovePrediction(predicted) : null;
        item ??= Place(number.Target, spawnParity, (number.Flags & DamageTextWire.FlagStopAccumulation) != 0,
            friendlyFire, worldPos, number.Weapon, canUse2d, cfg);
        item.Health += health;
        item.Armor += armor;
        item.Potential += potential;
        Retext(item, cfg);
    }

    /// <summary>
    /// Show a number for a hit of the player's own that the server has not confirmed yet, or add to it when the
    /// same shot hit more than once. See <see cref="Add"/> for the rest.
    /// </summary>
    public void Predict(in PredictedHitLedger.Number number, Vector3 worldPos, bool spawnParity, bool canUse2d)
    {
        var cfg = DamageTextConfig.Read();
        if (cfg.Enabled == 0) return;

        float amount = number.Amount * DamageTextWire.PrecisionMultiplier;
        Item item = RemovePrediction(number.Id, out float before)
            ?? Place(number.Target, spawnParity, false, false, worldPos, number.Weapon, canUse2d, cfg);
        item.Predicted.Add((number.Id, before + amount));
        Retext(item, cfg);
    }

    /// <summary>The server did not confirm a predicted number: take the amount off, and fade out what has none left.</summary>
    public void TakeBack(int predicted)
    {
        if (RemovePrediction(predicted) is not { } item)
            return;
        if (item.Potential > 0f || item.Predicted.Count > 0)
        {
            Retext(item, DamageTextConfig.Read());
            return;
        }
        item.Group = 0;
        float since = Now() - item.HitTime;
        float alpha = item.Alpha - since * item.FadeRate;
        if (alpha <= 0f)
            return;
        item.FadeRate = alpha / TakeBackTime;
        item.Alpha = alpha + since * item.FadeRate;
    }

    private Item? RemovePrediction(int id) => RemovePrediction(id, out _);

    private Item? RemovePrediction(int id, out float amount)
    {
        foreach (Item it in _items)
            for (int i = 0; i < it.Predicted.Count; i++)
                if (it.Predicted[i].Id == id)
                {
                    amount = it.Predicted[i].Amount;
                    it.Predicted.RemoveAt(i);
                    return it;
                }
        amount = 0f;
        return null;
    }

    /// <summary>
    /// The number a new hit goes to: the one the target has already when the accumulation gates allow, else a new
    /// one. Applies the 2D-vs-3D placement heuristics (close-range / out-of-view) and starts its time afresh.
    /// </summary>
    private Item Place(int target, bool spawnParity, bool stopAccumulation, bool friendlyFire, Vector3 worldPos,
        int weapon, bool canUse2d, in DamageTextConfig cfg)
    {
        float now = Now();
        float alphaThreshold = cfg.AccumulateAlphaRel * cfg.AlphaStart;

        // 2D-vs-3D placement heuristic (QC cl_damagetext.qc:253-256). can_use_3d is true whenever we know the
        // victim's world origin (we always do here). too_close: the victim is within close_range of the view
        // origin (numbers right in your face read better pinned to the screen). prefer_in_view: out_of_view is
        // enabled and the victim doesn't project onto the visible screen rect. prefer_2d requires a meaningful
        // view origin (canUse2d == QC spectatee_status != -1) AND 2d enabled AND (too_close || prefer_in_view).
        bool tooClose = false, preferInView = false;
        if (Camera is not null)
        {
            // QC close_range is in Quake units; the view-origin delta here is in Godot metres, so compare against
            // the converted range (Coords inch→metre is the engine-wide 0.0254 used throughout this layer).
            float closeRangeM = cfg.CloseRange2d * 0.0254f;
            tooClose = worldPos.DistanceTo(Camera.GlobalPosition) < closeRangeM;
            if (cfg.OutOfView2d)
                preferInView = !ProjectedOnScreen(worldPos);
        }
        // QC: if can_use_3d && !prefer_2d → world coords; else if 2d && spectatee_status != -1 → screen coords
        // (with the overlap stagger).
        bool is2d = canUse2d && cfg.Use2d && (tooClose || preferInView);
        Vector2 screenPos = default;
        if (is2d)
        {
            Vector2 vp = ViewportSize(); // QC vid_conwidth/height * 2d_pos
            screenPos = new Vector2(vp.X * cfg.Pos2d.X, vp.Y * cfg.Pos2d.Y);
        }

        // Accumulate onto an existing number for this target if the gates allow (QC IL_EACH g_damagetext).
        // QC updateDT calls DamageText_update only — it does NOT re-run the CONSTRUCTOR, so an existing
        // number keeps its original fade/shrink rates; only its position/amounts/alpha are refreshed.
        Item? item = null;
        foreach (Item it in _items)
        {
            if (it.Group != target) continue;
            float curAlpha = it.Alpha - (now - it.HitTime) * it.FadeRate;
            bool disown = stopAccumulation || it.SpawnParity != spawnParity
                || curAlpha < alphaThreshold
                || (cfg.AccumulateLifetime >= 0f && (now - it.HitTime) > cfg.AccumulateLifetime);
            if (disown) it.Group = 0; // QC disowns; a fresh number is spawned below
            else item = it;
            break;
        }
        if (item is null)
        {
            item = new Item { Group = target, SpawnParity = spawnParity, FriendlyFire = friendlyFire };
            // QC spawnnewDT: a 2D number gets an overlap stagger so simultaneous hits don't stack on one another.
            if (is2d)
                screenPos += new Vector2(cfg.OverlapOffset2d.X, cfg.OverlapOffset2d.Y) * _screenCount;
            ++_screenCount;
            ApplyPlacement(item, is2d, cfg);
            _items.Add(item);
        }

        // The position is in the world for a 3D number or on the screen for a 2D one (QC setorigin to whichever).
        item.DeathTypeColorKey = weapon;
        item.HitTime = now;
        item.WorldPos = worldPos;
        item.ScreenPos = screenPos;
        item.ScreenCoords = is2d;
        item.Alpha = is2d ? cfg.Alpha2dStart : cfg.AlphaStart;
        return item;
    }

    // QC CONSTRUCTOR fade/shrink rate selection: a 2D (screen-coords) number fades over 2d_alpha_lifetime and
    // shrinks over 2d_size_lifetime; a 3D (world) number fades over alpha_lifetime and never shrinks.
    private static void ApplyPlacement(Item it, bool screenCoords, in DamageTextConfig cfg)
    {
        if (screenCoords)
        {
            it.FadeRate = cfg.Alpha2dLifetime > 0f ? 1f / cfg.Alpha2dLifetime : 0f;
            it.ShrinkRate = cfg.Size2dLifetime > 0f ? 1f / cfg.Size2dLifetime : 0f;
        }
        else
        {
            it.FadeRate = cfg.AlphaLifetime > 0f ? 1f / cfg.AlphaLifetime : 0f;
            it.ShrinkRate = 0f;
        }
    }

    // QC projected_on_screen: the world point projects to a 2D point inside the visible screen rect (and in
    // front of the camera). Used by the out-of-view heuristic to prefer a 2D number when the victim is off-screen.
    private bool ProjectedOnScreen(Vector3 worldG)
    {
        if (Camera is null || Camera.IsPositionBehind(worldG)) return false;
        Vector2 p = ViewMirror.Unproject(Camera, worldG);
        Vector2 v = ViewportSize();
        return p.X >= 0f && p.Y >= 0f && p.X <= v.X && p.Y <= v.Y;
    }

    private Vector2 ViewportSize() => GetViewportRect().Size;

    /// <summary>Rebuild the label and size from the amounts (the rest of QC DamageText_update). How a predicted
    /// amount splits into health and armor is not known, so it counts as health.</summary>
    private static void Retext(Item it, in DamageTextConfig cfg)
    {
        float predicted = 0f;
        foreach (var part in it.Predicted)
            predicted += part.Amount;
        it.Text = DamageTextFormat.Build(cfg.Format, cfg.FormatVerbose, cfg.FormatHideRedundant,
            it.Health + predicted, it.Armor, it.Potential + predicted);
        it.Size = DamageTextFormat.MapSize((it.Potential + predicted) / DamageTextWire.PrecisionMultiplier,
            cfg.SizeMinDamage, cfg.SizeMaxDamage, cfg.SizeMin, cfg.SizeMax);
    }

    public override void _Draw()
    {
        float now = Now();
        var cfg = DamageTextConfig.Read();
        Vector2 viewport = GetViewportRect().Size;

        foreach (Item it in _items)
        {
            float since = now - it.HitTime;
            float size = it.Size - since * it.ShrinkRate * it.Size;
            float alpha = it.Alpha - since * it.FadeRate;
            if (alpha <= 0f || size <= 0f) continue;

            // Resolve screen position (QC: world → project_3d_to_2d, or the 2D screen path).
            Vector2 pos;
            if (it.ScreenCoords || Camera is null)
            {
                // QC m_screen_coords path: the stored screen origin (cl_damagetext_2d_pos + overlap stagger),
                // drifting by 2d_velocity over its lifetime. A null camera still falls back to screen-center.
                Vector2 origin = it.ScreenCoords
                    ? it.ScreenPos
                    : new Vector2(viewport.X * cfg.Pos2d.X, viewport.Y * cfg.Pos2d.Y);
                pos = origin + new Vector2(cfg.Velocity2d.X, cfg.Velocity2d.Y) * since;
            }
            else
            {
                // QC world_offset = since*velocity_world + offset_world, then placed along the VIEW BASIS:
                //   world_pos = origin + world_offset.x*forward + world_offset.y*right + world_offset.z*up
                // (cl_damagetext.qc:42-50). velocity_world/offset_world are in Quake units, so convert QU→m
                // (0.0254) when building the metre-space offset. The camera basis gives the same forward/right/up
                // QC reads from view_angles: -Z is forward, +X is right, +Y is up.
                Vector3 wo = cfg.OffsetWorld + cfg.VelocityWorld * since;
                Basis b = Camera.GlobalTransform.Basis;
                Vector3 forward = -b.Z, right = b.X, up = b.Y;
                Vector3 worldPosM = it.WorldPos
                    + (wo.X * forward + wo.Y * right + wo.Z * up) * 0.0254f;
                if (Camera.IsPositionBehind(worldPosM)) continue;
                Vector2 projected = ViewMirror.Unproject(Camera, worldPosM);
                pos = projected + new Vector2(cfg.VelocityScreen.X, cfg.VelocityScreen.Y) * since
                    + new Vector2(cfg.OffsetScreen.X, cfg.OffsetScreen.Y);
            }

            Color rgb = it.FriendlyFire ? cfg.FriendlyFireColor : cfg.Color;
            if (cfg.ColorPerWeapon && it.DeathTypeColorKey >= 0)
            {
                Weapon? w = VortexArena.Common.Framework.Registry<Weapon>.ById(it.DeathTypeColorKey);
                if (w is not null) rgb = new Color(w.Color.X, w.Color.Y, w.Color.Z);
            }
            rgb.A = alpha;

            // QC drawcolorcodedstring2(screen_pos, text, ..., rgb, alpha): the base color (per-weapon / friendly-
            // fire / cl_damagetext_color) tints the leading uncolored run and supplies alpha, while inline ^N /
            // ^xRGB codes in cl_damagetext_format override the RGB of the runs that follow. Render in the Xonotic
            // HUD font (Xolonium), not the Godot fallback, matching the QC hud font cell. Center horizontally by
            // the full (decolorized) string width, as QC does (screen_pos.x -= stringwidth*0.5).
            //
            // QC drawfontscale crisp-cell scaling (cl_damagetext.qc:56,91-97): the string is rendered into a FIXED
            // size_max-sized font cell and the whole cell is scaled by drawfontscale = size/size_max (a continuous,
            // sub-pixel factor), anchored at the cell's TOP-LEFT. The y is offset by
            //   screen_pos.y += size/2;                  (line 56, both 2D and 3D)
            //   screen_pos.y -= drawfontscale.x*size/2;  (line 93, = (size/size_max)*size/2)
            // -> net y += (size/2)*(1 - size/size_max). Reproduce this faithfully: rasterize each run at the constant
            // integer size_max cell, then apply a continuous size/size_max scale about the text's top-left anchor via
            // a draw transform. This keeps the shrink animation smooth (the prior direct (int)size draw stair-stepped
            // the font size by whole pixels and never had a real size_max cell). The cell-top anchor is converted to
            // Godot's DrawString baseline anchor by adding the cell ascent (same as the ShowNamesLayer sibling).
            float sizeMax = cfg.SizeMax > 0f ? cfg.SizeMax : 1f;
            int cell = Mathf.Max(1, Mathf.RoundToInt(sizeMax)); // QC size_max font cell (constant rasterization size)
            float scale = size / sizeMax;                       // QC drawfontscale.x (continuous)
            float topY = pos.Y + (size * 0.5f) * (1f - scale);  // QC screen_pos.y after lines 56+93
            var baseRgb = new Color(rgb.R, rgb.G, rgb.B, 1f);
            List<HudText.Run> runs;
            float cellWidth;
            if (it.CachedRuns is not null
                && it.CachedCell == cell
                && it.CachedBaseRgb == baseRgb
                && string.Equals(it.CachedText, it.Text, System.StringComparison.Ordinal))
            {
                runs = it.CachedRuns;
                cellWidth = it.CachedCellWidth;
            }
            else
            {
                runs = HudText.Parse(it.Text, baseRgb);
                // QC centers by the rendered (scaled) width: stringwidth at the cell, times drawfontscale.
                cellWidth = 0f;
                for (int ri = 0; ri < runs.Count; ri++)
                    cellWidth += DpText.Measure(DpText.Hud, runs[ri].Text, cell);
                it.CachedText = it.Text;
                it.CachedBaseRgb = baseRgb;
                it.CachedCell = cell;
                it.CachedRuns = runs;
                it.CachedCellWidth = cellWidth;
            }
            float anchorX = pos.X - (cellWidth * scale) * 0.5f; // QC screen_pos.x -= stringwidth*0.5 (scaled)
            // Scale the size_max cell about (anchorX, topY) so the visible glyphs are `size` px (= cell*scale) and the
            // shrink is continuous — the QC drawfontscale path, not a per-frame integer re-rasterize.
            // DrawQ_String_Scale: the font map is chosen for the size_max cell and the glyphs are then scaled by
            // drawfontscale (sw, sh) - which is what DpText's font scale is.
            float rx = anchorX;
            for (int ri = 0; ri < runs.Count; ri++)
            {
                HudText.Run run = runs[ri];
                var rc = new Color(run.Color.R, run.Color.G, run.Color.B, alpha);
                rx += DpText.Draw(this, DpText.Hud, new Vector2(rx, topY), run.Text, cell, rc, default, scale, scale);
            }
        }
    }

    // Not Api.Clock: only a server's simulation moves that one. On a client of another server it stands still, so a
    // number would never fade and every later hit on the same player would be added to it.
    private static float Now() => ClientRenderTime.Clock;
}
