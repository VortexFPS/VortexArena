namespace VortexArena.Formats.Vmap;

/// <summary>
/// One searchable command entry shown in the map editor's <c>F1</c> Command Finder (backlog H8, mockup 3B).
/// </summary>
public sealed record EditorCommandEntry(
    string Id,
    string Title,
    string Category,
    string Description,
    string Command,
    EditorIconId Icon,
    string Keywords = "");

/// <summary>
/// Godot-free command catalog and ranked fuzzy/substring matcher for the map editor's Command Finder
/// (backlog H8, overhaul plan §5, mockup 3B).
///
/// Populates all 14 <see cref="EditorTool"/> entries, all 5 <see cref="EditorWorkspace"/> entries,
/// and all core <c>editor_*</c> commands and toggles, while allowing callers to pass dynamically
/// extended catalogs into <see cref="Search(IReadOnlyList{EditorCommandEntry}, string?, int)"/>.
/// </summary>
public static class EditorCommandFinderModel
{
    private static readonly IReadOnlyList<EditorCommandEntry> CachedCatalog = BuildCatalog();

    /// <summary>Default read-only catalog built once from all tools, workspaces, and core editor commands.</summary>
    public static IReadOnlyList<EditorCommandEntry> DefaultCatalog => CachedCatalog;

    /// <summary>Build a fresh mutable catalog containing all 14 tools, all 5 workspaces, and all core <c>editor_*</c> commands.</summary>
    public static List<EditorCommandEntry> BuildCatalog()
    {
        var list = new List<EditorCommandEntry>(96);

        // ---- 1. All 14 tools (sourced directly from EditorToolRailModel so labels/icons/commands stay unified) ----
        IReadOnlyList<EditorToolMeta> tools = EditorToolRailModel.All;
        for (int i = 0; i < tools.Count; i++)
        {
            EditorToolMeta meta = tools[i];
            string extraKw = ExtraToolKeywords(meta.Tool);
            list.Add(new EditorCommandEntry(
                Id: $"tool.{meta.TechnicalName.ToLowerInvariant()}",
                Title: $"{meta.DisplayName} Tool",
                Category: "Tool",
                Description: meta.Description,
                Command: meta.Command,
                Icon: meta.Icon,
                Keywords: $"{meta.DisplayName} {meta.TechnicalName} tool {extraKw}".Trim()));
        }

        // ---- 2. All 5 workspaces (sourced directly from EditorWorkspaceInfo) ----
        IReadOnlyList<EditorWorkspaceDescriptor> workspaces = EditorWorkspaceInfo.Descriptors;
        for (int i = 0; i < workspaces.Count; i++)
        {
            EditorWorkspaceDescriptor ws = workspaces[i];
            list.Add(new EditorCommandEntry(
                Id: $"workspace.{ws.Token}",
                Title: $"{ws.Label} Workspace",
                Category: "Workspace",
                Description: ws.Description,
                Command: ws.Command,
                Icon: ws.Icon,
                Keywords: $"{ws.Label} {ws.Token} workspace {ws.DefaultKey}"));
        }

        // ---- 3. Core editor_* commands & toggles ----
        AddCoreCommands(list);

        return list;
    }

    /// <summary>Search <see cref="DefaultCatalog"/> for <paramref name="query"/>.</summary>
    public static IReadOnlyList<EditorCommandEntry> Search(string? query, int maxResults = 24)
        => Search(CachedCatalog, query, maxResults);

    /// <summary>
    /// Filter and rank <paramref name="entries"/> against <paramref name="query"/>.
    ///
    /// Empty/whitespace queries return the first <paramref name="maxResults"/> entries in catalog order.
    /// Non-empty queries require every whitespace-separated token to match at least one field, ranking
    /// exact matches &gt; title prefix &gt; command prefix &gt; title word-prefix &gt; title substring &gt;
    /// command/keyword match &gt; description match.
    /// </summary>
    public static IReadOnlyList<EditorCommandEntry> Search(
        IReadOnlyList<EditorCommandEntry> entries,
        string? query,
        int maxResults = 24)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (maxResults <= 0 || entries.Count == 0)
            return Array.Empty<EditorCommandEntry>();

        string trimmed = query?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            int take = Math.Min(maxResults, entries.Count);
            var top = new EditorCommandEntry[take];
            for (int i = 0; i < take; i++)
                top[i] = entries[i];
            return top;
        }

        string[] tokens = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var scored = new List<ScoredEntry>(Math.Min(entries.Count, 32));

        for (int i = 0; i < entries.Count; i++)
        {
            EditorCommandEntry entry = entries[i];
            int score = ScoreEntry(entry, trimmed, tokens);
            if (score > 0)
                scored.Add(new ScoredEntry(entry, score, i));
        }

        if (scored.Count == 0)
            return Array.Empty<EditorCommandEntry>();

        scored.Sort(static (a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0) return cmp;
            cmp = a.Entry.Title.Length.CompareTo(b.Entry.Title.Length);
            if (cmp != 0) return cmp;
            return a.CatalogIndex.CompareTo(b.CatalogIndex);
        });

        int resultCount = Math.Min(maxResults, scored.Count);
        var results = new EditorCommandEntry[resultCount];
        for (int i = 0; i < resultCount; i++)
            results[i] = scored[i].Entry;
        return results;
    }

    private static int ScoreEntry(EditorCommandEntry entry, string fullQuery, string[] tokens)
    {
        int totalScore = 0;

        // Require every query token to match somewhere in the entry (AND semantics).
        for (int i = 0; i < tokens.Length; i++)
        {
            int tokenScore = ScoreToken(entry, tokens[i]);
            if (tokenScore <= 0)
                return 0;
            totalScore += tokenScore;
        }

        // Full-query phrase bonuses rank exact/prefix title & command matches cleanly at the top.
        totalScore += MatchField(entry.Title, fullQuery, exact: 1000, prefix: 700, wordPrefix: 500, substring: 340);
        totalScore += MatchField(entry.Command, fullQuery, exact: 950, prefix: 600, wordPrefix: 440, substring: 280);
        totalScore += MatchField(entry.Id, fullQuery, exact: 900, prefix: 480, wordPrefix: 320, substring: 180);
        totalScore += MatchField(entry.Category, fullQuery, exact: 260, prefix: 220, wordPrefix: 180, substring: 120);
        totalScore += MatchField(entry.Keywords, fullQuery, exact: 280, prefix: 220, wordPrefix: 180, substring: 120);
        totalScore += MatchField(entry.Description, fullQuery, exact: 140, prefix: 120, wordPrefix: 90, substring: 50);

        return totalScore;
    }

    private static int ScoreToken(EditorCommandEntry entry, string token)
    {
        int best = 0;
        best = Math.Max(best, MatchField(entry.Title, token, exact: 420, prefix: 320, wordPrefix: 240, substring: 160));
        best = Math.Max(best, MatchField(entry.Command, token, exact: 360, prefix: 260, wordPrefix: 200, substring: 130));
        best = Math.Max(best, MatchField(entry.Id, token, exact: 300, prefix: 220, wordPrefix: 160, substring: 100));
        best = Math.Max(best, MatchField(entry.Category, token, exact: 180, prefix: 150, wordPrefix: 120, substring: 80));
        best = Math.Max(best, MatchField(entry.Keywords, token, exact: 200, prefix: 160, wordPrefix: 130, substring: 85));
        best = Math.Max(best, MatchField(entry.Description, token, exact: 90, prefix: 75, wordPrefix: 60, substring: 30));
        return best;
    }

    private static int MatchField(string? field, string query, int exact, int prefix, int wordPrefix, int substring)
    {
        if (string.IsNullOrEmpty(field) || string.IsNullOrEmpty(query))
            return 0;

        if (field.Equals(query, StringComparison.OrdinalIgnoreCase))
            return exact;

        if (field.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            return prefix;

        int idx = field.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return 0;

        // Check whether any occurrence begins on a word boundary (space, '_', '-', '/', '.', ':', etc.).
        int searchAt = idx;
        while (searchAt >= 0)
        {
            if (searchAt == 0 || IsWordSeparator(field[searchAt - 1]))
                return wordPrefix;
            searchAt = field.IndexOf(query, searchAt + 1, StringComparison.OrdinalIgnoreCase);
        }

        return substring;
    }

    private static bool IsWordSeparator(char c)
        => !char.IsLetterOrDigit(c);

    private static string ExtraToolKeywords(EditorTool tool) => tool switch
    {
        EditorTool.None => "inspect look fly view clear",
        EditorTool.Select => "pick click object",
        EditorTool.Brush => "block solid cube geometry",
        EditorTool.Face => "side plane extrude",
        EditorTool.Edge => "bevel chamfer border",
        EditorTool.Vertex => "corner point slope wedge",
        EditorTool.Patch => "curve bezier arch cylinder",
        EditorTool.Shader => "texture material surface uv",
        EditorTool.Entity => "spawn pickup item trigger jumppad teleporter",
        EditorTool.Light => "lamp sun glow illumination",
        EditorTool.Paint => "blend terrain weight layer",
        EditorTool.Waypoint => "bot path navigation ai node",
        EditorTool.Clip => "cut slice split plane",
        EditorTool.Measure => "ruler distance angle jump reachability",
        _ => string.Empty,
    };

    private static void AddCoreCommands(List<EditorCommandEntry> list)
    {
        void Add(string id, string title, string category, string desc, string cmd, EditorIconId icon, string kw = "")
            => list.Add(new EditorCommandEntry(id, title, category, desc, cmd, icon, kw));

        // ---- Edit & History ----
        Add("edit.mode_cycle", "Cycle Tool Mode", "Edit", "Step to the next mode offered by the active tool.", "editor_mode", EditorIconId.ModeMove, "mode next switch");
        Add("edit.undo", "Undo", "Edit", "Revert the most recent map edit.", "editor_undo", EditorIconId.ActionUndo, "ctrl+z revert back");
        Add("edit.redo", "Redo", "Edit", "Re-apply the most recently undone map edit.", "editor_redo", EditorIconId.ActionRedo, "ctrl+y forward");
        Add("edit.find_replace", "Find & Replace", "Edit", "Find and replace textures across the map or selection, or locate entities by class, key, or value.", "editor_find_replace", EditorIconId.ActionSearch, "texture material swap replace entity search");
        Add("edit.history", "Show Edit History", "Edit", "Print the undo/redo history journal to the console.", "editor_history", EditorIconId.ActionUndo, "journal branches log");
        Add("edit.extrude", "Extrude Face", "Edit", "Sweep the selected face outward into a new solid brush.", "editor_extrude", EditorIconId.ToolFace, "pull push face");
        Add("edit.bevel", "Bevel Edge", "Edit", "Chamfer the selected edge with an angled plane.", "editor_bevel", EditorIconId.ToolEdge, "chamfer corner edge");
        Add("edit.snap_grid", "Snap Vertices to Grid", "Edit", "Snap selected corners onto the nearest alignment grid point.", "editor_snap_grid", EditorIconId.ActionSnap, "vertex align grid");

        // ---- Selection ----
        Add("sel.undo", "Undo Selection", "Selection", "Restore the previous selection without undoing geometry edits.", "editor_undo_sel", EditorIconId.ActionUndo, "selection history misclick back");
        Add("sel.redo", "Redo Selection", "Selection", "Re-apply the most recently undone selection.", "editor_redo_sel", EditorIconId.ActionRedo, "selection history forward");
        Add("sel.deselect", "Deselect All", "Selection", "Clear the current selection.", "editor_select deselect", EditorIconId.Close, "clear none unselect");
        Add("sel.copy", "Copy Selection", "Selection", "Copy selected brushes, curves, or entities to the clipboard.", "editor_select copy", EditorIconId.ActionCopy, "clipboard");
        Add("sel.paste", "Paste Clipboard", "Selection", "Enter paste mode to place a ghost copy at the crosshair.", "editor_select paste", EditorIconId.ModePaste, "clipboard place");
        Add("sel.duplicate", "Duplicate Selection", "Selection", "Copy the selection and enter placement mode immediately.", "editor_select duplicate", EditorIconId.ActionCopy, "clone copy paste");
        Add("sel.delete", "Delete Selection", "Selection", "Delete every selected brush, curve, or entity.", "editor_select delete", EditorIconId.ActionDelete, "remove trash erase");
        Add("sel.invert", "Invert Selection", "Selection", "Swap the selection to everything currently unselected.", "editor_select invert", EditorIconId.ToolSelect, "flip opposite");
        Add("sel.all_shader", "Select All of Same Texture", "Selection", "Select every face sharing the selected texture.", "editor_select all_shader", EditorIconId.ToolShader, "material shader matching");

        // ---- CSG ----
        Add("csg.subtract", "CSG: Subtract", "CSG", "Carve the selected cutter brush out of everything it overlaps.", "editor_csg subtract", EditorIconId.ToolClip, "carve cut boolean");
        Add("csg.hollow", "CSG: Hollow Brush", "CSG", "Hollow selected brushes with walls inside at the current grid thickness.", "editor_csg hollow", EditorIconId.ToolBrush, "shell walls box");
        Add("csg.room", "CSG: Make Room", "CSG", "Wrap selected volume with outside walls so the interior is empty.", "editor_csg room", EditorIconId.WorkspaceBlocks, "walls hollow box");
        Add("csg.merge", "CSG: Merge Brushes", "CSG", "Fuse two or more brushes into one solid when their union is convex.", "editor_csg merge", EditorIconId.ModeCreate, "union combine join");

        // ---- Clip ----
        Add("clip.keep", "Clip: Cycle Kept Side", "Clip", "Cycle whether Clip keeps the back, front, or both halves.", "editor_clip keep", EditorIconId.ToolClip, "cut side half");
        Add("clip.apply", "Clip: Apply Cut", "Clip", "Commit the pending cutting plane across the selection.", "editor_clip apply", EditorIconId.StatusOk, "cut slice enter");
        Add("clip.cancel", "Clip: Clear Cut Points", "Clip", "Clear placed cutting plane points without cutting.", "editor_clip cancel", EditorIconId.Close, "cut clear reset");

        // ---- Create ----
        Add("create.brush", "Create New Brush", "Create", "Spawn a new solid brush at the crosshair.", "editor_brush_create", EditorIconId.ToolBrush, "new block box add");
        Add("shape.builder", "Open Shape Builder", "Shape", "Open the interactive Shape Builder card with live preview and player fit checks.", "editor_shape", EditorIconId.ToolBrush, "shape builder parametric generator primitive");
        Add("shape.box", "Shape: Box", "Shape", "Build a parametric axis-aligned box brush.", "editor_shape box", EditorIconId.ToolBrush, "shape cube block primitive");
        Add("shape.ramp", "Shape: Ramp", "Shape", "Build a sloped wedge ramp with live walkability angle check.", "editor_shape ramp", EditorIconId.ToolBrush, "shape wedge slope incline");
        Add("shape.cylinder", "Shape: Cylinder / Prism", "Shape", "Build a multi-sided prism or cylindrical column (3–32 sides).", "editor_shape cylinder", EditorIconId.ToolBrush, "shape cylinder prism pillar column");
        Add("shape.cone", "Shape: Cone / Pyramid", "Shape", "Build a pyramid, cone, or truncated frustum (3–32 sides).", "editor_shape cone", EditorIconId.ToolBrush, "shape cone pyramid frustum spire");
        Add("shape.sphere", "Shape: Sphere", "Shape", "Build a faceted convex sphere from latitude lathe bands.", "editor_shape sphere", EditorIconId.ToolBrush, "shape sphere ball dome");
        Add("shape.arch", "Shape: Arch", "Shape", "Build a segmented archway with opening width, height, and clearance check.", "editor_shape arch", EditorIconId.ToolPatch, "shape arch archway portal span");
        Add("shape.straight_stairs", "Shape: Straight Stairs", "Shape", "Build straight multi-brush steps with automatic 31u step-height walkability check.", "editor_shape straight_stairs", EditorIconId.WorkspaceBlocks, "shape stairs steps flight staircase");
        Add("shape.spiral_stairs", "Shape: Spiral Stairs", "Shape", "Build spiraling wedge steps around an optional center pillar.", "editor_shape spiral_stairs", EditorIconId.WorkspaceBlocks, "shape spiral stairs helical steps");
        Add("shape.hollow_room", "Shape: Hollow Room", "Shape", "Build a 6-slab non-overlapping hollow room with exact interior or exterior bounds.", "editor_shape hollow_room", EditorIconId.WorkspaceBlocks, "shape hollow room shell box chamber");
        Add("shape.cut_opening", "Shape: Cut Doorway / Window", "Shape", "Carve a doorway or window through intersecting walls with an optional 3- or 4-sided frame.", "editor_shape cut_opening", EditorIconId.ToolClip, "shape cut opening doorway window frame carve");
        Add("create.entity", "Place Entity Palette", "Create", "Open the entity palette to place spawns, items, or triggers.", "editor_entity palette", EditorIconId.ToolEntity, "spawn pickup trigger");
        Add("create.entity_keys", "Entity Properties", "Create", "Inspect and edit keys and spawnflags on the selected entity.", "editor_entity keys", EditorIconId.ActionSettings, "inspector keyvalue");
        Add("create.entity_dissolve", "Dissolve Brush Entity", "Create", "Return a brush entity's geometry back to worldspawn.", "editor_entity dissolve", EditorIconId.ToolBrush, "worldspawn ungroup");
        Add("create.light", "Place Light", "Create", "Place a new point light fixture at the crosshair.", "editor_light create", EditorIconId.ToolLight, "lamp illumination");
        Add("create.light_dialog", "Light Properties", "Create", "Open the light intensity, colour, and falloff dialog.", "editor_light dialog", EditorIconId.ToolLight, "lamp color radius");
        Add("create.light_aim", "Aim Light at Crosshair", "Create", "Create a target point at the crosshair and aim the selected light at it.", "editor_light aim", EditorIconId.ToolMeasure, "spotlight target");
        Add("create.patch", "Create Curve / Patch", "Create", "Open the curve creation palette (arch, cylinder, bevel, cone).", "editor_patch palette", EditorIconId.ToolPatch, "bezier mesh arch");
        Add("create.patch_modify", "Modify Curve / Patch", "Create", "Open the curve modification dialog (matrix, thicken, cap).", "editor_patch modify", EditorIconId.ActionSettings, "bezier rows columns");

        // ---- Surface / Shader ----
        Add("shader.browse", "Browse Textures", "Surface", "Open the material and texture browser grid.", "editor_shader browse", EditorIconId.ActionSearch, "material texture shader picker");
        Add("shader.pick", "Pick Texture", "Surface", "Sample the texture and UV projection from the aimed face.", "editor_shader pick", EditorIconId.ToolShader, "eyedropper sample material");
        Add("shader.apply", "Apply Picked Texture", "Surface", "Apply the sampled texture onto selected or aimed faces.", "editor_shader apply", EditorIconId.ModePaste, "paint material shader");
        Add("shader.fit", "Fit Texture to Face", "Surface", "Stretch one texture tile cleanly across the face.", "editor_shader fit", EditorIconId.ModeScale, "uv stretch align");
        Add("shader.natural", "Natural Texture Scale", "Surface", "Reset texture scale to its natural texel density.", "editor_shader natural", EditorIconId.ToolFace, "uv reset scale");
        Add("shader.axial", "Axial Texture Projection", "Surface", "Reset texture alignment to world-axis box projection.", "editor_shader axial", EditorIconId.ActionGrid, "uv box projection");
        Add("shader.flags", "Edit Surface Flags", "Surface", "Inspect and edit surface and content flags on selected faces.", "editor_shader flags", EditorIconId.ActionSettings, "nodraw slick ladder clip");
        Add("shader.texlock", "Toggle Texture Lock", "Surface", "Keep textures locked to geometry while moving, turning, or scaling.", "toggle cl_editor_texture_lock", EditorIconId.ToolShader, "uv lock");

        // ---- Visibility & Groups ----
        Add("vis.hide", "Hide Selection", "Visibility", "Temporarily hide the selected objects from view and picking.", "editor_hide", EditorIconId.ActionHide, "invisible conceal");
        Add("vis.isolate", "Isolate Selection", "Visibility", "Hide everything except the current selection.", "editor_hide unselected", EditorIconId.ActionHide, "solo focus");
        Add("vis.show", "Show All Hidden", "Visibility", "Reveal every object hidden with Hide or Isolate.", "editor_hide show", EditorIconId.ActionShowAll, "unhide reveal");
        Add("vis.region", "Region to Selection", "Visibility", "Clip the editor view to the bounding box of the selection.", "editor_region", EditorIconId.ToolClip, "bounds filter");
        Add("vis.region_off", "Clear Region Filter", "Visibility", "Remove the active region filter and show the entire map.", "editor_region off", EditorIconId.ActionShowAll, "unregion whole map");
        Add("vis.ungroup", "Ungroup Selection", "Visibility", "Remove selected objects from their named groups.", "editor_group off", EditorIconId.Close, "dissolve group");
        Add("vis.list_groups", "List Groups", "Visibility", "List all named object groups in the console.", "editor_group list", EditorIconId.ActionSearch, "groups");

        // ---- Grid & Snap ----
        Add("grid.toggle", "Toggle World Grid", "Grid & Snap", "Show or hide the drawn world reference grid.", "editor_grid", EditorIconId.ActionGrid, "show hide reference");
        Add("grid.drawn_up", "Increase Drawn Grid Size", "Grid & Snap", "Step the drawn world grid up to the next power of two.", "editor_grid_size +", EditorIconId.ActionGrid, "coarser bigger");
        Add("grid.drawn_down", "Decrease Drawn Grid Size", "Grid & Snap", "Step the drawn world grid down to the previous power of two.", "editor_grid_size -", EditorIconId.ActionGrid, "finer smaller");
        Add("grid.snap_toggle", "Toggle Align to Grid", "Grid & Snap", "Turn alignment-grid snapping on or off for edits.", "editor_grid_snap", EditorIconId.ActionSnap, "align grid");
        Add("grid.snap_up", "Increase Align Grid Step", "Grid & Snap", "Double the alignment grid snap step size.", "editor_grid_snap_size +", EditorIconId.ActionSnap, "step coarser bigger");
        Add("grid.snap_down", "Decrease Align Grid Step", "Grid & Snap", "Halve the alignment grid snap step size.", "editor_grid_snap_size -", EditorIconId.ActionSnap, "step finer smaller");
        Add("snap.geom_toggle", "Toggle Geometry Snap", "Grid & Snap", "Snap drags to nearby vertices, edges, and faces.", "editor_snap", EditorIconId.ActionSnap, "magnet vertex edge face");
        Add("snap.dist_up", "Increase Geometry Snap Distance", "Grid & Snap", "Widen the magnetic geometry-snap capture radius.", "editor_snap_dist +", EditorIconId.ActionSnap, "radius");
        Add("snap.dist_down", "Decrease Geometry Snap Distance", "Grid & Snap", "Tighten the magnetic geometry-snap capture radius.", "editor_snap_dist -", EditorIconId.ActionSnap, "radius");

        // ---- View & Camera ----
        Add("view.ortho", "Toggle Orthographic View", "View", "Switch between 3D free-fly and 2D orthographic elevation view.", "editor_ortho", EditorIconId.WorkspaceRadiant, "2d flat top front side");
        Add("view.ortho_axis", "Cycle Ortho Axis", "View", "Cycle the orthographic projection axis (XY / XZ / YZ).", "editor_ortho_axis", EditorIconId.ModeRotate, "top front side 2d");
        Add("view.wire", "Cycle Wireframe Overlay", "View", "Cycle wireframe overlay opacity across map geometry.", "editor_wire", EditorIconId.ActionGrid, "wireframe edges");
        Add("view.fly_up", "Increase Fly Speed", "View", "Step the free-fly camera speed higher.", "editor_flyspeed +", EditorIconId.WorkspaceFly, "camera faster");
        Add("view.fly_down", "Decrease Fly Speed", "View", "Step the free-fly camera speed lower.", "editor_flyspeed -", EditorIconId.WorkspaceFly, "camera slower");
        Add("view.frame", "Frame Selection", "View", "Fly the camera to frame the current selection.", "editor_camera frame", EditorIconId.CursorLook, "focus zoom goto");
        Add("view.goto_pos", "Go to World Coordinates", "View", "Fly the camera to explicit X Y Z world coordinates (editor_goto_pos <x> <y> <z>).", "editor_goto_pos 0 0 64", EditorIconId.WorkspaceFly, "teleport coordinates position fly");
        Add("view.cam_save1", "Save Camera Bookmark 1", "View", "Save the current camera position and angle to slot 1.", "editor_camera save 1", EditorIconId.ActionSave, "bookmark slot");
        Add("view.cam_go1", "Go to Camera Bookmark 1", "View", "Jump the camera to saved slot 1.", "editor_camera go 1", EditorIconId.WorkspaceFly, "bookmark slot jump");
        Add("view.cam_save2", "Save Camera Bookmark 2", "View", "Save the current camera position and angle to slot 2.", "editor_camera save 2", EditorIconId.ActionSave, "bookmark slot");
        Add("view.cam_go2", "Go to Camera Bookmark 2", "View", "Jump the camera to saved slot 2.", "editor_camera go 2", EditorIconId.WorkspaceFly, "bookmark slot jump");
        Add("view.vertices", "Toggle Vertex Overlay", "View", "Draw brush corner markers near the camera.", "toggle cl_editor_show_vertices", EditorIconId.ToolVertex, "corners overlay");
        Add("view.collision", "Toggle Collision Overlay", "View", "Draw invisible clip and collision volumes.", "toggle cl_editor_show_collision", EditorIconId.ToolBrush, "clip volumes");
        Add("view.tool_brushes", "Toggle Tool Brushes", "View", "Show or hide hint, clip, skip, and caulk brushes.", "toggle cl_editor_show_tool_brushes", EditorIconId.ToolBrush, "caulk hint clip trigger");

        // ---- Lighting ----
        Add("light.rebake", "Recompute Lightmaps", "Lighting", "Run a full lightmap bake with traced shadows, dirt, and bounce.", "editor_rebake", EditorIconId.ToolLight, "bake shadows gi");
        Add("light.bake_atlas", "Bake Lightmap Atlas", "Lighting", "Bake crisp per-face RGBA8 lightmap and deluxemap atlas textures sampled via UV2.", "editor_bake_atlas", EditorIconId.ToolLight, "atlas uv2 luxel deluxe");
        Add("light.bake_occluders", "Bake Occluders (P4)", "Lighting", "Bake static Godot occlusion-culling geometry into P6 baked.vcache for faster gameplay rendering.", "editor_bake_occluders", EditorIconId.ActionHide, "occluder visibility culling vcache p4 p6");
        Add("light.toggle", "Toggle Lighting Preview", "Lighting", "Switch between lit preview and fullbright flat shading.", "toggle cl_editor_lighting", EditorIconId.ToolLight, "fullbright");
        Add("light.shadows", "Toggle Traced Shadows in Bake", "Lighting", "Enable or disable ray-traced shadows during lightmap bakes.", "toggle cl_editor_bake_shadows", EditorIconId.ToolLight, "raytrace");
        Add("light.bounce", "Toggle Bounce Light", "Lighting", "Enable or disable radiosity bounce passes in lightmap bakes.", "toggle cl_editor_bake_bounce", EditorIconId.ToolLight, "radiosity gi");
        Add("light.ssao", "Toggle Ambient Occlusion", "Lighting", "Toggle screen-space ambient occlusion in the editor viewport.", "toggle cl_editor_ssao", EditorIconId.ToolLight, "ao ssao");
        Add("light.bsp", "Compare Original BSP", "Lighting", "Flip between live edited geometry and the original compiled BSP.", "editor_show_bsp", EditorIconId.StatusWarning, "original ground truth");
        Add("light.ent_occlude", "Toggle Entity Occlusion", "Lighting", "Cull entity helper boxes that stand behind solid walls.", "toggle cl_editor_entity_occlusion", EditorIconId.ActionHide, "walls xray");

        // ---- Blocks Workspace (K4–K8) ----
        Add("blocks.palette", "Block Palette", "Blocks", "Open the block material, shape, gameplay piece, and saved build palette.", "editor_block_palette", EditorIconId.WorkspaceBlocks, "blocks e palette materials shapes builds");
        Add("blocks.rotate", "Turn Block Piece 90°", "Blocks", "Rotate the active block shape, gameplay piece, or saved build stamp 90 degrees.", "editor_block_rotate", EditorIconId.ModeRotate, "blocks r turn rotate");
        Add("blocks.flip", "Flip Block Top / Bottom", "Blocks", "Toggle upper-half slab or inverted block orientation (Shift+R).", "editor_block_rotate flip", EditorIconId.ModeRotate, "blocks slab flip invert top");
        Add("blocks.fly", "Toggle Walk / Fly in Blocks", "Blocks", "Toggle between flying and walking mode in the Blocks workspace.", "editor_block_fly", EditorIconId.WorkspaceFly, "blocks f fly walk");
        Add("blocks.size_16", "Block Size: 16u (Fine)", "Blocks", "Switch the block layer cell size to 16 Quake units.", "editor_block_size 16", EditorIconId.ActionGrid, "blocks size 16 fine");
        Add("blocks.size_32", "Block Size: 32u (Standard)", "Blocks", "Switch the block layer cell size to 32 Quake units.", "editor_block_size 32", EditorIconId.ActionGrid, "blocks size 32 standard");
        Add("blocks.size_64", "Block Size: 64u (Large)", "Blocks", "Switch the block layer cell size to 64 Quake units.", "editor_block_size 64", EditorIconId.ActionGrid, "blocks size 64 large");
        Add("blocks.fill_solid", "Fill Mode: Solid", "Blocks", "Fill every block inside a dragged Hold-RMB box.", "editor_block_fillmode solid", EditorIconId.WorkspaceBlocks, "blocks fill solid");
        Add("blocks.fill_hollow", "Fill Mode: Hollow", "Blocks", "Fill only the six outer walls of a dragged Hold-RMB box.", "editor_block_fillmode hollow", EditorIconId.WorkspaceBlocks, "blocks fill hollow room");
        Add("blocks.fill_frame", "Fill Mode: Frame", "Blocks", "Fill only the twelve structural edges of a dragged Hold-RMB box.", "editor_block_fillmode frame", EditorIconId.WorkspaceBlocks, "blocks fill frame cage");
        Add("blocks.convert", "Convert Blocks to Brushes", "Blocks", "Merge blocks into minimal convex map brushes in one undo step.", "editor_block_convert", EditorIconId.ToolBrush, "blocks convert brushes merge k7");
        Add("blocks.save_build", "Save Build Stamp (.vbuild)", "Blocks", "Save the recent fill box or block build as a reusable .vbuild stamp.", "editor_block_save_build custom_build", EditorIconId.ActionSave, "blocks save build stamp prefab vbuild");

        // ---- Decorate Workspace (D10, D15, D16, D3, D21) ----
        Add("decor.open", "Open Decorate Workspace", "Decorate", "Decorate the map with a style, then move, add or remove single pieces with the mouse.", "editor_decorate", EditorIconId.WorkspaceDecorate, "decorate style theme understand refine finish f8");
        Add("decor.edit", "Edit Decorations by Hand", "Decorate", "Click, drag, add, erase and paint the generated decorations: vines, plants, props, lamps.", "editor_decorate edit", EditorIconId.ToolSelect, "decorate edit vines ivy plants props move remove delete add erase paint brush");
        Add("decor.detection", "Fix Room Detection", "Decorate", "Correct what the decorator thinks a room, wall or doorway is. Only for a map that was read wrong.", "editor_decorate understand", EditorIconId.WorkspaceDecorate, "decorate understand detection rooms walls classify");
        Add("decor.style_editor", "Open Style Editor (Make Your Own Style)", "Decorate", "Clone or create a custom .vtheme procedural decoration style pack with live preview.", "editor_style_editor", EditorIconId.ModeCreate, "decorate style theme editor custom vtheme make your own d21");
        Add("decor.reroll", "Decorate: Re-roll Style Seed", "Decorate", "Try a fresh deterministic seed roll for the active decoration style or selected room.", "editor_decor_reroll", EditorIconId.WorkspaceDecorate, "decorate roll seed shuffle r");
        Add("decor.compare", "Decorate: Compare Original Map", "Decorate", "Compare the decorated view against the original undecorated map geometry.", "editor_decor_compare", EditorIconId.ActionShowAll, "decorate compare original before after split c v");
        Add("decor.pin", "Decorate: Pin Selected Piece", "Decorate", "Pin or unpin the selected decoration pieces so they survive seed re-rolls and style switches.", "editor_decor_pin", EditorIconId.ActionSnap, "decorate pin lock piece p");

        // ---- Sky & Weather ----
        Add("atmosphere.sky", "Sky & Weather: Choose a Sky", "Map", "Give the map a procedural sky and adjust its sun, clouds, landscape and planets.", "editor_atmosphere sky", EditorIconId.SkyWeather, "skybox sky sun clouds mountains island planet space nebula ring night day");
        Add("atmosphere.weather", "Sky & Weather: Choose the Weather", "Map", "Add rain, snow, ash, fog or a storm to the map.", "editor_atmosphere weather", EditorIconId.SkyWeather, "weather rain snow ash fog storm lightning puddles wind acid dust");
        Add("atmosphere.time", "Sky & Weather: Weather over Time", "Map", "Let the weather of the map change in a loop.", "editor_atmosphere time", EditorIconId.SkyWeather, "weather cycle change dynamic storm loop");

        // ---- Map & Playtest ----
        Add("map.import", "Browse and Import…", "Map", "Choose a Radiant .map file and open an editable copy.", "editor_import", EditorIconId.ActionSearch, "file open browse import map radiant");
        Add("map.check", "Check Map Problems", "Map", "Run the live map checker and toggle the clickable Problems panel.", "editor_check_map", EditorIconId.StatusWarning, "problems checker leaks spawns steps doorways lights jumppads");
        Add("map.save", "Save Map", "Map", "Save the current .vmap document to disk.", "editor_save", EditorIconId.ActionSave, "write disk ctrl+s");
        Add("map.playtest", "Toggle Playtest", "Map", "Drop into live gameplay on the edited map or return to editing.", "editor_playtest", EditorIconId.WorkspacePlay, "play test spawn");
        Add("map.bots", "Add Playtest Bots (2)", "Map", "Spawn 2 bots for testing flow and item timing in playtest.", "editor_bots 2", EditorIconId.ToolWaypoint, "ai bots");
        Add("map.info", "Map Info", "Map", "Print or inspect the map's title, author, and gametype metadata.", "editor_mapinfo", EditorIconId.ActionSettings, "metadata title author");
        Add("map.prefab_save", "Save Selection as Prefab", "Map", "Save the current selection as a reusable prefab.", "editor_prefab save prefab1", EditorIconId.ActionSave, "template");
        Add("map.prefab_place", "Place Prefab", "Map", "Load and place a saved prefab into the map.", "editor_prefab place prefab1", EditorIconId.ModePaste, "template");
        Add("map.measure_clear", "Clear Measure Points", "Map", "Remove all placed ruler and reachability measurement points.", "editor_measure clear", EditorIconId.ToolMeasure, "ruler reset");

        // ---- HUD & Settings ----
        Add("hud.cursor", "Toggle Cursor Mode", "HUD", "Free the mouse pointer to click HUD panels, or return to mouse-look.", "editor_cursor", EditorIconId.CursorFree, "tab pointer mouse");
        Add("hud.wheel", "Open Tool Wheel", "HUD", "Open the radial tool and mode wheel.", "editor_wheel", EditorIconId.ToolSelect, "radial q");
        Add("hud.menu", "Open Context Menu", "HUD", "Open the contextual right-click menu at the crosshair.", "editor_menu", EditorIconId.ActionSettings, "right click popup");
        Add("hud.hints_reset", "Reset Learned Hints", "HUD", "Restore all faded contextual hints back to full visibility.", "editor_hints_reset", EditorIconId.StatusOk, "tutorial help strip");
        Add("hud.binds_reset", "Reset Editor Keybinds", "HUD", "Restore all editor-layer keybindings back to shipped defaults.", "editor_bind reset", EditorIconId.ActionSettings, "keys defaults");
        Add("hud.rail_desc", "Toggle Tool Rail Descriptions", "HUD", "Show or hide the one-line tool callout beside the left tool rail.", "toggle cl_editor_rail_desc", EditorIconId.ActionSettings, "callout help");
        Add("hud.wheel_toggle", "Setting: Tool Wheel Toggle Mode", "Settings", "Toggle whether Q opens the tool wheel as hold-to-open or press-to-toggle.", "toggle cl_editor_wheel_toggle", EditorIconId.ActionSettings, "cl_editor_wheel_toggle hold radial");
        Add("hud.cursor_hold", "Setting: Hold Tab for Cursor Mode", "Settings", "Toggle whether Tab frees the cursor only while held instead of toggling.", "toggle cl_editor_cursor_hold", EditorIconId.ActionSettings, "cl_editor_cursor_hold tab");
        Add("hud.settings", "Editor Settings", "Settings", "Open the map editor settings dialog.", "editor_settings", EditorIconId.ActionSettings, "preferences options config f10");
    }

    private readonly record struct ScoredEntry(EditorCommandEntry Entry, int Score, int CatalogIndex);
}
