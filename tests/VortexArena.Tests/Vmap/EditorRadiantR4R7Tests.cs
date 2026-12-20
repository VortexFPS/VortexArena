using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Formats.Vmap;
using Xunit;

namespace VortexArena.Tests.Vmap;

/// <summary>
/// Unit tests for Phase 2 Radiant Workspace panels R4–R7 and O6-B legacy dialog cleanup:
/// <list type="bullet">
///   <item>R4: Top menu bar (9 menus) and compact icon toolbar catalog with live shortcut lookup and hover explanations.</item>
///   <item>R5: Plain-language entity classname/key translations beside raw names, 6-category searchable entity list,
///         entity inspector with mixed-value handling, and undoable Set/Delete/Spawn entity ops.</item>
///   <item>R6: Surface snapshot + mixed-value flags, UV/layer/hide-unseen undoable ops, and searchable
///         directory-grouped material browser with favorites &amp; MRU recents.</item>
///   <item>R7: Complete NetRadiant classic key preset (including Ctrl+Tab, Shift+LMB, 1–9 grid sizes),
///         override-preserving Radiant activation, and self-explaining status line / refusal messages.</item>
///   <item>O6-B: Zero legacy text HUD panels remain on disk and zero <c>_Process</c> overrides in new controls.</item>
/// </list>
/// </summary>
public sealed class EditorRadiantR4R7Tests
{
    private const string SampleEntitiesXml = """
        <?xml version="1.0"?>
        <classes>
          <point name="info_player_deathmatch" color="1 0 1" box="-16 -16 -24 16 16 45">
            Deathmatch spawn point.
            <direction key="angle" name="Facing angle">Direction the player faces on spawn.</direction>
            <targetname key="targetname" name="Target name">Optional name referenced by triggers.</targetname>
          </point>
          <point name="light" color="0.65 0.65 1" box="-8 -8 -8 8 8 8">
            Non-displayed point or spotlight light source.
            <real key="light" name="Light intensity">Brightness of the light (default 300).</real>
            <color key="_color" name="Light color">RGB colour triple in 0..1 range.</color>
            <target key="target" name="Aim target">Point this light at a target_position to make a spotlight.</target>
            <real key="radius" name="Spotlight radius">Beam radius at the target.</real>
            <flag key="LINEAR" name="LINEAR" bit="0">Linear falloff instead of inverse-square.</flag>
            <flag key="NOGRIDLIGHT" name="NOGRIDLIGHT" bit="4">Do not affect the dynamic entity light grid.</flag>
          </point>
          <group name="func_door" color="0 0.5 0.8">
            Sliding door brush entity.
            <real key="wait" name="Wait time">Seconds before the door closes again.</real>
            <real key="speed" name="Move speed">Opening speed in units per second.</real>
            <flag key="START_OPEN" name="START_OPEN" bit="0">Door starts in the open position.</flag>
          </group>
          <group name="trigger_push" color="0.5 0.5 0.5">
            Jump pad launcher volume.
            <target key="target" name="Landing target">Target entity the jump pad launches players toward.</target>
            <real key="speed" name="Push speed">Launch speed override.</real>
          </group>
        </classes>
        """;

    private static VmapBrush MakeBox(
        Vector3 mins,
        Vector3 maxs,
        int id = 1,
        string material = "textures/exx/wall01",
        int contentFlags = 1)
    {
        var b = new VmapBrush { Id = id, ContentFlags = contentFlags };
        void AddFace(Vector3 n, float d) => b.Faces.Add(new VmapFace
        {
            Plane = new VmapPlane(n, d),
            Material = material,
            Projection = VmapTexProjection.AxialFor(n),
            ContentFlags = contentFlags,
        });

        AddFace(new Vector3(1, 0, 0), maxs.X);
        AddFace(new Vector3(-1, 0, 0), -mins.X);
        AddFace(new Vector3(0, 1, 0), maxs.Y);
        AddFace(new Vector3(0, -1, 0), -mins.Y);
        AddFace(new Vector3(0, 0, 1), maxs.Z);
        AddFace(new Vector3(0, 0, -1), -mins.Z);
        b.IsToolBrush = b.ClassifyToolBrush();
        return b;
    }

    // =========================================================================
    //  R4 — Menu Bar & Compact Icon Toolbar Catalog
    // =========================================================================

    [Fact]
    public void R4_MenusContainAllNineTopMenusAndEveryActionHasCommandAndExplanation()
    {
        IReadOnlyList<EditorRadiantMenuSpec> menus = EditorRadiantChromeCatalog.Menus;
        string[] expectedTitles = { "File", "Edit", "View", "Filter", "Modify", "Brush", "Curve", "Textures", "Help" };

        Assert.Equal(expectedTitles, menus.Select(m => m.Title).ToArray());

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int actionableCount = 0;

        foreach (EditorRadiantMenuSpec menu in menus)
        {
            Assert.NotEmpty(menu.Items);
            foreach (EditorRadiantMenuItemSpec item in menu.Items)
            {
                Assert.True(ids.Add(item.Id), $"Duplicate menu item ID '{item.Id}'.");
                if (item.IsSeparator)
                    continue;

                actionableCount++;
                Assert.False(string.IsNullOrWhiteSpace(item.Label), $"Menu item '{item.Id}' missing label.");
                Assert.False(string.IsNullOrWhiteSpace(item.Command), $"Menu item '{item.Id}' missing command.");
                Assert.False(string.IsNullOrWhiteSpace(item.Explanation), $"Menu item '{item.Id}' missing explanation.");
                Assert.True(Enum.IsDefined(item.Icon), $"Menu item '{item.Id}' has invalid icon.");
            }
        }

        Assert.True(actionableCount >= 70, $"Expected rich Radiant menus (>= 70 actions), got {actionableCount}.");
    }

    [Fact]
    public void R4_ToolbarCoversCoreRadiantActionsWithUniqueIdsAndExplanations()
    {
        IReadOnlyList<EditorRadiantToolbarButtonSpec> buttons = EditorRadiantChromeCatalog.ToolbarButtons;
        Assert.InRange(buttons.Count, 28, 40);

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (EditorRadiantToolbarButtonSpec btn in buttons)
        {
            Assert.True(ids.Add(btn.Id), $"Duplicate toolbar button ID '{btn.Id}'.");
            Assert.False(string.IsNullOrWhiteSpace(btn.Group));
            Assert.False(string.IsNullOrWhiteSpace(btn.Label));
            Assert.False(string.IsNullOrWhiteSpace(btn.Command));
            Assert.False(string.IsNullOrWhiteSpace(btn.Explanation));
            Assert.True(Enum.IsDefined(btn.IconId));
        }

        // Verify all explicitly requested toolbar controls exist.
        string[] requiredCommands =
        {
            "editor_save",
            "editor_undo",
            "editor_redo",
            "editor_select copy",
            "editor_select paste",
            "editor_tool Select",
            "editor_mode Move",
            "editor_mode Rotate",
            "editor_mode Scale",
            "editor_tool Clip",
            "editor_tool Edge",
            "editor_tool Vertex",
            "editor_brush_create",
            "editor_csg hollow",
            "editor_csg subtract",
            "editor_csg merge",
            "editor_mirror x",
            "editor_mirror y",
            "editor_mirror z",
            "editor_turn90 z cw",
            "editor_drop_floor",
            "editor_align x center",
            "editor_distribute x",
            "editor_grid_snap_size -",
            "editor_grid_snap_size +",
            "editor_tool Entity",
            "editor_tool Light",
            "editor_patch palette",
            "editor_shape",
            "editor_filter",
            "editor_check_map",
            "editor_hide_unseen",
            "editor_settings",
        };

        foreach (string cmd in requiredCommands)
            Assert.Contains(buttons, b => string.Equals(b.Command, cmd, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void R4_ResolveShortcutPrefersLiveLookupAndFallsBackCleanly()
    {
        string live = EditorRadiantChromeCatalog.ResolveShortcut(
            "editor_save",
            "Ctrl+S",
            cmd => cmd == "editor_save" ? "ctrl+shift+s" : null);
        Assert.Equal("Ctrl+Shift+S", live);

        string fallback = EditorRadiantChromeCatalog.ResolveShortcut(
            "editor_save",
            "Ctrl+S",
            _ => null);
        Assert.Equal("Ctrl+S", fallback);

        string unbound = EditorRadiantChromeCatalog.ResolveShortcut(
            "editor_save",
            "",
            _ => "[--]");
        Assert.Equal(string.Empty, unbound);
    }

    // =========================================================================
    //  R5 — Plain-Language Entity List, Inspector & Undoable Ops
    // =========================================================================

    [Fact]
    public void R5_PlainLanguageTranslationsShowPlainNamesBesideRawClassAndKeyNames()
    {
        Assert.Equal("Deathmatch Spawn (info_player_deathmatch)",
            EditorEntityCatalogModel.FormatClassDisplay("info_player_deathmatch"));
        Assert.Equal("Deathmatch Spawn",
            EditorEntityCatalogModel.FormatClassDisplay("info_player_deathmatch", EditorEntityLabelStyle.Plain));
        Assert.Equal("info_player_deathmatch",
            EditorEntityCatalogModel.FormatClassDisplay("info_player_deathmatch", EditorEntityLabelStyle.Technical));
        Assert.Equal("Devastator Pickup (weapon_devastator)",
            EditorEntityCatalogModel.FormatClassDisplay("weapon_devastator"));
        Assert.Equal("Jump Pad (trigger_push)",
            EditorEntityCatalogModel.FormatClassDisplay("trigger_push"));

        Assert.Equal("Wait before closing (wait)", EditorEntityCatalogModel.FormatKeyDisplay("wait"));
        Assert.Equal("Light brightness (light)", EditorEntityCatalogModel.FormatKeyDisplay("light"));
        Assert.Equal("Aim target (target)", EditorEntityCatalogModel.FormatKeyDisplay("target"));
        Assert.Equal("Target name (targetname)", EditorEntityCatalogModel.FormatKeyDisplay("targetname"));
        Assert.Equal("Facing angle (angle)", EditorEntityCatalogModel.FormatKeyDisplay("angle"));
        Assert.Equal("Push speed (speed)", EditorEntityCatalogModel.FormatKeyDisplay("speed"));
        Assert.Equal("Color RGB (_color)", EditorEntityCatalogModel.FormatKeyDisplay("_color"));
    }

    [Fact]
    public void R5_EntityListGroupsAllSixCategoriesAndFiltersBySearchAndCategory()
    {
        EntityDefs defs = EntityDefs.Parse(SampleEntitiesXml);
        var doc = new VmapDocument();
        doc.Brushes.Add(MakeBox(new Vector3(0, 0, 0), new Vector3(64, 64, 16), id: 1));

        void AddEnt(int id, string cls, Vector3 origin, string? targetName = null, int? ownedBrush = null)
        {
            var e = new VmapEntity { Id = id, ClassName = cls };
            e.Fields["classname"] = cls;
            if (!ownedBrush.HasValue)
                e.Fields["origin"] = $"{origin.X} {origin.Y} {origin.Z}";
            else
                e.BrushIds.Add(ownedBrush.Value);
            if (targetName is not null)
                e.Fields["targetname"] = targetName;
            doc.Entities.Add(e);
        }

        AddEnt(1, "worldspawn", Vector3.Zero);
        AddEnt(2, "info_player_deathmatch", new Vector3(0, 0, 32));
        AddEnt(3, "weapon_vortex", new Vector3(128, 0, 32));
        AddEnt(4, "light", new Vector3(64, 64, 128), targetName: "hall_lamp");
        AddEnt(5, "trigger_push", Vector3.Zero, ownedBrush: 1);
        AddEnt(6, "func_door", Vector3.Zero, targetName: "main_gate", ownedBrush: 1);
        AddEnt(7, "info_notnull", new Vector3(256, 0, 64), targetName: "pad_apex");

        List<EditorEntityListEntry> all = EditorEntityCatalogModel.BuildEntityList(doc, defs);
        Assert.Equal(6, all.Count); // worldspawn excluded by default
        Assert.Equal(EditorEntityCategory.Spawns, all[0].Category);
        Assert.Equal(EditorEntityCategory.ItemsAndWeapons, all[1].Category);
        Assert.Equal(EditorEntityCategory.Lights, all[2].Category);
        Assert.Equal(EditorEntityCategory.TriggersAndJumpPads, all[3].Category);
        Assert.Equal(EditorEntityCategory.Architecture, all[4].Category);
        Assert.Equal(EditorEntityCategory.Other, all[5].Category);

        // Search matches plain-language label ("Jump Pad") as well as targetname ("hall_lamp")
        List<EditorEntityListEntry> padHits = EditorEntityCatalogModel.BuildEntityList(doc, defs, "Jump Pad");
        Assert.Single(padHits);
        Assert.Equal("trigger_push", padHits[0].ClassName);

        List<EditorEntityListEntry> targetHits = EditorEntityCatalogModel.BuildEntityList(doc, defs, "hall_lamp");
        Assert.Single(targetHits);
        Assert.Equal(4, targetHits[0].EntityId);

        // Category filter isolates Lights only
        List<EditorEntityListEntry> lightsOnly = EditorEntityCatalogModel.BuildEntityList(
            doc, defs, categoryFilter: EditorEntityCategory.Lights);
        Assert.Single(lightsOnly);
        Assert.Equal("light", lightsOnly[0].ClassName);
    }

    [Fact]
    public void R5_EntityInspectorAndUndoableSetDeleteSpawnOpsWorkCleanly()
    {
        EntityDefs defs = EntityDefs.Parse(SampleEntitiesXml);
        var doc = new VmapDocument();
        var session = new VmapEditSession(doc);

        // Spawn a light entity via AddObjectsOp
        AddObjectsOp? spawnOp = EditorEntityCatalogModel.BuildSpawnEntityOp(
            "light",
            new Vector3(64, 128, 96),
            new Dictionary<string, string> { ["light"] = "400", ["_color"] = "1 0.8 0.5" });
        Assert.NotNull(spawnOp);
        Assert.True(session.Apply(spawnOp!));
        int lightId = Assert.Single(spawnOp.CreatedEntityIds);

        // Spawn a second light with a different brightness to test mixed-value inspector readout
        AddObjectsOp? spawnOp2 = EditorEntityCatalogModel.BuildSpawnEntityOp(
            "light",
            new Vector3(192, 128, 96),
            new Dictionary<string, string> { ["light"] = "250", ["_color"] = "1 0.8 0.5" });
        Assert.NotNull(spawnOp2);
        Assert.True(session.Apply(spawnOp2!));
        int lightId2 = Assert.Single(spawnOp2.CreatedEntityIds);

        EditorEntityInspectorData multi = EditorEntityCatalogModel.BuildEntityInspector(
            doc, new[] { lightId, lightId2 }, defs);
        Assert.True(multi.HasSelection);
        Assert.Equal(2, multi.EntityCount);
        Assert.Contains("Point Light (light)", multi.HeaderDisplay);
        Assert.Contains("Non-displayed point", multi.Description);

        EditorEntityPropertyRow lightRow = Assert.Single(multi.Properties, p => p.RawKey == "light");
        Assert.True(lightRow.IsMixed);
        Assert.Equal(EditorInspectorModel.MixedLabel, lightRow.Value);
        Assert.Equal("Light brightness (light)", lightRow.DisplayLabel);

        EditorEntityPropertyRow colorRow = Assert.Single(multi.Properties, p => p.RawKey == "_color");
        Assert.False(colorRow.IsMixed);
        Assert.Equal("1 0.8 0.5", colorRow.Value);

        // Unset key from EntityDefs ("radius") is surfaced so mappers can discover it
        EditorEntityPropertyRow radiusRow = Assert.Single(multi.Properties, p => p.RawKey == "radius");
        Assert.False(radiusRow.IsSet);
        Assert.Equal("Spotlight radius (radius)", radiusRow.DisplayLabel);

        // SetEntityKeyOp + Undo
        IVmapOp? setOp = EditorEntityCatalogModel.BuildSetEntityKeyOp(doc, new[] { lightId }, "light", "550");
        Assert.IsType<SetEntityKeyOp>(setOp);
        Assert.True(session.Apply(setOp!));
        Assert.Equal("550", doc.FindEntity(lightId)!.Fields["light"]);

        Assert.True(session.Undo());
        Assert.Equal("400", doc.FindEntity(lightId)!.Fields["light"]);

        // DeleteEntityKeyOp refuses classname, deletes _color, and undoes cleanly
        Assert.Null(EditorEntityCatalogModel.BuildDeleteEntityKeyOp(doc, new[] { lightId }, "classname"));
        IVmapOp? delOp = EditorEntityCatalogModel.BuildDeleteEntityKeyOp(doc, new[] { lightId }, "_color");
        Assert.IsType<DeleteEntityKeyOp>(delOp);
        Assert.True(session.Apply(delOp!));
        Assert.False(doc.FindEntity(lightId)!.Fields.ContainsKey("_color"));

        Assert.True(session.Undo());
        Assert.Equal("1 0.8 0.5", doc.FindEntity(lightId)!.Fields["_color"]);

        // Toggle spawnflag bit 4 (NOGRIDLIGHT = 16) + Undo
        IVmapOp? flagOp = EditorEntityCatalogModel.BuildToggleSpawnflagOp(doc, new[] { lightId }, 16);
        Assert.NotNull(flagOp);
        Assert.True(session.Apply(flagOp!));
        Assert.Equal("16", doc.FindEntity(lightId)!.Fields["spawnflags"]);
        Assert.True(session.Undo());
        Assert.False(doc.FindEntity(lightId)!.Fields.ContainsKey("spawnflags"));
    }

    // =========================================================================
    //  R6 — Surface Inspector Snapshot, Ops & Grouped Material Browser
    // =========================================================================

    [Fact]
    public void R6_SurfaceSnapshotDetectsMixedValuesAndOpsRoundTripThroughUndo()
    {
        var doc = new VmapDocument();
        VmapBrush box = MakeBox(Vector3.Zero, new Vector3(128, 128, 128), id: 1, material: "textures/trak5x/wall_a");
        box.Faces[1].Material = "textures/phillipk2x/trim_b";
        box.Faces[1].Projection = VmapTexAlign.Shift(box.Faces[1].Projection, 0.25f, 0.5f);
        doc.Brushes.Add(box);
        var session = new VmapEditSession(doc);

        // Single-face snapshot has zero mixed flags
        EditorSurfaceSnapshot single = EditorSurfaceModel.BuildSnapshot(
            doc, new[] { VmapSelection.OfFace(1, 0) }, textureLock: true);
        Assert.True(single.HasTargets);
        Assert.Equal(1, single.FaceCount);
        Assert.Equal("textures/trak5x/wall_a", single.Material);
        Assert.False(single.IsMaterialMixed);
        Assert.False(single.IsShiftXMixed);
        Assert.Equal(64f, single.ScaleX, 2);
        Assert.Equal(1, single.LayerCount);

        // Two-face snapshot flags mixed material & shift, while keeping matching scale & layer count unmixed
        EditorSurfaceSnapshot mixed = EditorSurfaceModel.BuildSnapshot(
            doc, new[] { VmapSelection.OfFace(1, 0), VmapSelection.OfFace(1, 1) }, textureLock: false);
        Assert.Equal(2, mixed.FaceCount);
        Assert.True(mixed.IsMaterialMixed);
        Assert.Equal(EditorInspectorModel.MixedLabel, mixed.Material);
        Assert.True(mixed.IsShiftXMixed);
        Assert.False(mixed.IsScaleXMixed);
        Assert.False(mixed.IsLayerCountMixed);
        Assert.False(mixed.TextureLock);

        // Shift, Scale, Rotate, Fit, Axial, Align Edge, Material, Add/Remove Layer ops all apply & undo
        var face0 = new[] { (1, 0) };

        IVmapOp? matOp = EditorSurfaceModel.BuildSetMaterialOp(doc, face0, "textures/exx/floor01");
        Assert.IsType<SetFaceMaterialOp>(matOp);
        Assert.True(session.Apply(matOp!));
        Assert.Equal("textures/exx/floor01", doc.FindBrush(1)!.Faces[0].Material);

        IVmapOp? shiftOp = EditorSurfaceModel.BuildShiftOp(doc, face0, 0.5f, -0.25f, relative: false);
        Assert.IsType<SetFaceProjectionOp>(shiftOp);
        Assert.True(session.Apply(shiftOp!));
        Assert.Equal(0.5f, doc.FindBrush(1)!.Faces[0].Projection.OffsetU, 3);

        IVmapOp? scaleOp = EditorSurfaceModel.BuildScaleOp(doc, face0, 128f, 32f, relative: false);
        Assert.True(session.Apply(scaleOp!));
        Vector2 newScale = VmapTexAlign.ScaleOf(doc.FindBrush(1)!.Faces[0].Projection);
        Assert.Equal(128f, newScale.X, 1);
        Assert.Equal(32f, newScale.Y, 1);

        IVmapOp? rotOp = EditorSurfaceModel.BuildRotateOp(doc, face0, 45f, relative: false);
        Assert.True(session.Apply(rotOp!));
        Assert.Equal(45f, VmapTexTools.CopyFaceTexture(doc.FindBrush(1)!.Faces[0]).RotationDegrees, 1);

        IVmapOp? fitOp = EditorSurfaceModel.BuildFitOp(doc, face0, 2f, 2f);
        Assert.True(session.Apply(fitOp!));

        IVmapOp? alignOp = EditorSurfaceModel.BuildAlignEdgeOp(doc, face0, 0);
        Assert.True(session.Apply(alignOp!));

        IVmapOp? axialOp = EditorSurfaceModel.BuildAxialResetOp(doc, face0, 64f);
        Assert.True(session.Apply(axialOp!));
        Assert.Equal(0f, doc.FindBrush(1)!.Faces[0].Projection.OffsetU, 3);

        // Layer stack add / update / remove (cannot remove base layer 0)
        IVmapOp? addLayer = EditorSurfaceModel.BuildAddLayerOp(doc, face0, "textures/exx/grime01", VmapBlend.Alpha);
        Assert.IsType<SetFaceLayersOp>(addLayer);
        Assert.True(session.Apply(addLayer!));
        Assert.Equal(2, doc.FindBrush(1)!.Faces[0].Layers.Count);

        IVmapOp? updLayer = EditorSurfaceModel.BuildUpdateLayerOp(doc, face0, 1, blend: VmapBlend.Multiply);
        Assert.True(session.Apply(updLayer!));
        Assert.Equal(VmapBlend.Multiply, doc.FindBrush(1)!.Faces[0].Layers[1].Blend);

        Assert.Null(EditorSurfaceModel.BuildRemoveLayerOp(doc, face0, 0));
        IVmapOp? rmLayer = EditorSurfaceModel.BuildRemoveLayerOp(doc, face0, 1);
        Assert.True(session.Apply(rmLayer!));
        Assert.Single(doc.FindBrush(1)!.Faces[0].Layers);

        Assert.True(session.Undo());
        Assert.Equal(2, doc.FindBrush(1)!.Faces[0].Layers.Count);

        // Hide unseen buried faces between two flush adjacent solid boxes
        var docFlush = new VmapDocument();
        docFlush.Brushes.Add(MakeBox(new Vector3(0, 0, 0), new Vector3(64, 64, 64), id: 10));
        docFlush.Brushes.Add(MakeBox(new Vector3(64, 0, 0), new Vector3(128, 64, 64), id: 11));
        var sessionFlush = new VmapEditSession(docFlush);
        (IVmapOp? hideOp, int hiddenCount) = EditorSurfaceModel.BuildHideUnseenOp(docFlush);
        Assert.NotNull(hideOp);
        Assert.Equal(2, hiddenCount);
        Assert.True(sessionFlush.Apply(hideOp!));
        Assert.Equal("common/caulk", docFlush.FindBrush(10)!.Faces[0].Material);
        Assert.Equal("common/caulk", docFlush.FindBrush(11)!.Faces[1].Material);
    }

    [Fact]
    public void R6_MaterialBrowserGroupsFiltersFavoritesAndRecents()
    {
        var browser = new EditorMaterialBrowserModel { MaxRecent = 3 };
        browser.SetMaterials(new[]
        {
            "textures/trak5x/base1a",
            "textures/trak5x/trim2b",
            "textures/phillipk2x/floor01",
            "textures/exx/wall01",
            "textures/common/caulk",
            "textures/common/clip",
        });

        // Tool materials hidden by default in All
        List<EditorMaterialEntry> defaultAll = browser.Filter();
        Assert.Equal(4, defaultAll.Count);
        Assert.DoesNotContain(defaultAll, m => m.Group == "common");

        // Including tool materials exposes common group
        List<EditorMaterialGroupInfo> groupsWithTools = browser.BuildGroups(includeToolMaterials: true);
        Assert.Contains(groupsWithTools, g => g.GroupId == "trak5x" && g.Count == 2);
        Assert.Contains(groupsWithTools, g => g.GroupId == "phillipk2x" && g.Count == 1);
        Assert.Contains(groupsWithTools, g => g.GroupId == "exx" && g.Count == 1);
        Assert.Contains(groupsWithTools, g => g.GroupId == "common" && g.Count == 2);

        // Filtering by directory group + search token
        List<EditorMaterialEntry> trakTrim = browser.Filter("trim", "trak5x");
        Assert.Single(trakTrim);
        Assert.Equal("textures/trak5x/trim2b", trakTrim[0].MaterialPath);

        // Favorites toggle + filter
        Assert.True(browser.ToggleFavorite("textures/phillipk2x/floor01"));
        List<EditorMaterialEntry> favs = browser.Filter(groupId: EditorMaterialBrowserModel.FavoritesGroupId);
        Assert.Single(favs);
        Assert.Equal("textures/phillipk2x/floor01", favs[0].MaterialPath);

        // MRU Recents preserve order and respect cap
        browser.RecordRecent("textures/trak5x/base1a");
        browser.RecordRecent("textures/exx/wall01");
        browser.RecordRecent("textures/phillipk2x/floor01");
        browser.RecordRecent("textures/trak5x/trim2b"); // evicts base1a
        browser.RecordRecent("textures/exx/wall01");    // promotes wall01 to front

        List<EditorMaterialEntry> recents = browser.Filter(groupId: EditorMaterialBrowserModel.RecentGroupId);
        Assert.Equal(new[]
        {
            "textures/exx/wall01",
            "textures/trak5x/trim2b",
            "textures/phillipk2x/floor01",
        }, recents.Select(r => r.MaterialPath).ToArray());
    }

    // =========================================================================
    //  R7 — NetRadiant Key Preset, Override Preservation & Self-Explaining Status
    // =========================================================================

    [Fact]
    public void R7_NetRadiantPresetCoversAllClassicShortcutsWithZeroConflicts()
    {
        Dictionary<EditorWorkspace, Dictionary<string, string>> layers =
            EditorKeyPresets.BuildLayers(EditorKeyPreset.NetRadiantClassic);

        Assert.Empty(EditorKeyPresets.AuditConflicts(layers, EditorKeyPreset.NetRadiantClassic));

        Dictionary<string, string> r = layers[EditorWorkspace.Radiant];
        Assert.Equal("editor_select duplicate", r["space"]);
        Assert.Equal("editor_select deselect", r["escape"]);
        Assert.Equal("editor_select invert", r["i"]);
        Assert.Equal("editor_ortho_axis", r["ctrl+tab"]);
        Assert.Equal("editor_tool Select", r["shift+lmb"]);
        Assert.Equal("editor_tool Clip", r["x"]);
        Assert.Equal("editor_tool Edge", r["e"]);
        Assert.Equal("editor_tool Vertex", r["v"]);
        Assert.Equal("editor_mode Rotate", r["r"]);
        Assert.Equal("editor_shader", r["s"]);
        Assert.Equal("editor_entity", r["n"]);
        Assert.Equal("editor_shader browse", r["t"]);
        Assert.Equal("editor_select delete", r["backspace"]);

        // Grid sizes 1-9 (1u through 256u)
        int expectedSize = 1;
        for (int digit = 1; digit <= 9; digit++)
        {
            Assert.Equal($"editor_grid_snap_size {expectedSize}", r[digit.ToString()]);
            expectedSize *= 2;
        }
    }

    [Fact]
    public void R7_EnteringRadiantActivatesNetRadiantDefaultsWhileRespectingUserOverrides()
    {
        Dictionary<EditorWorkspace, Dictionary<string, string>> layers =
            EditorKeyPresets.BuildLayers(EditorKeyPreset.Vortex);

        Assert.Equal(
            EditorKeyPreset.NetRadiantClassic,
            EditorKeyPresets.EffectivePresetForWorkspace(EditorWorkspace.Radiant, EditorKeyPreset.Vortex));
        Assert.Equal(
            EditorKeyPreset.Vortex,
            EditorKeyPresets.EffectivePresetForWorkspace(EditorWorkspace.Fly, EditorKeyPreset.Vortex));

        // User moved Clip from X to K and explicitly unbound Invert (I)
        var overrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["k"] = "editor_tool Clip",
            ["i"] = null,
        };

        Dictionary<string, string> radiantLayer =
            EditorKeyPresets.ActivateRadiantPresetPreservingOverrides(layers, overrides);

        // User overrides respected
        Assert.Equal("editor_tool Clip", radiantLayer["k"]);
        Assert.False(radiantLayer.ContainsKey("x")); // moved cleanly, not duplicated
        Assert.False(radiantLayer.ContainsKey("i")); // explicit unbind preserved

        // Untouched NetRadiant defaults still active
        Assert.Equal("editor_select duplicate", radiantLayer["space"]);
        Assert.Equal("editor_ortho_axis", radiantLayer["ctrl+tab"]);
        Assert.Equal("editor_grid_snap_size 16", radiantLayer["5"]);
    }

    [Fact]
    public void R7_StatusLinePrioritizesRefusalThenHoverThenDragThenToolState()
    {
        // Refusal beats hover and drag
        EditorRadiantStatusMessage refusal = EditorRadiantStatusModel.Resolve(new EditorRadiantStatusState
        {
            RefusalReason = "Select a brush first to run Hollow.",
            HoveredLabel = "Mirror X",
            HoveredExplanation = "Flips the selection left-to-right about its center.",
            IsDragging = true,
        });
        Assert.Equal("Select a brush first to run Hollow.", refusal.Text);
        Assert.Equal(EditorStatusTone.Warn, refusal.Tone);

        // Hover beats drag and resting tool state
        EditorRadiantStatusMessage hover = EditorRadiantStatusModel.Resolve(new EditorRadiantStatusState
        {
            HoveredLabel = "Mirror X",
            HoveredExplanation = "Flips the selection left-to-right about its center.",
            ActiveTool = EditorTool.Clip,
        });
        Assert.Equal("Hovered: Mirror X — Flips the selection left-to-right about its center.", hover.Text);
        Assert.Equal(EditorStatusTone.Info, hover.Tone);

        // Drag readout
        EditorRadiantStatusMessage drag = EditorRadiantStatusModel.Resolve(new EditorRadiantStatusState
        {
            IsDragging = true,
            DragMode = ToolMode.Move,
            DragDelta = new Vector3(32f, -16f, 0f),
            DragSnapped = true,
        });
        Assert.Contains("+32", drag.Text);
        Assert.Contains("-16", drag.Text);
        Assert.Equal(EditorStatusTone.Good, drag.Tone);

        // Resting tool explanation
        EditorRadiantStatusMessage resting = EditorRadiantStatusModel.Resolve(new EditorRadiantStatusState
        {
            ActiveTool = EditorTool.Clip,
            SelectionCount = 1,
        });
        Assert.Contains("Clip tool", resting.Text);
        Assert.Contains("Enter", resting.Text);

        // Refusal helper messages
        Assert.Contains("Hollow", EditorRadiantStatusModel.ExplainRefusal("hollow", 0, 0, 0, 0)!, StringComparison.OrdinalIgnoreCase);
        Assert.Null(EditorRadiantStatusModel.ExplainRefusal("hollow", 1, 0, 0, 0));
        Assert.Contains("two", EditorRadiantStatusModel.ExplainRefusal("merge", 1, 0, 0, 0)!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("three", EditorRadiantStatusModel.ExplainRefusal("distribute", 2, 0, 0, 0)!, StringComparison.OrdinalIgnoreCase);
    }

    // =========================================================================
    //  O6-B — Zero Legacy Text HUD Panels & Zero _Process in New Controls
    // =========================================================================

    [Fact]
    public void O6B_AllLegacyTextEditorHudPanelsAreDeletedAndNewControlsHaveNoProcess()
    {
        string root = TestPaths.RepoRoot;
        string[] retiredLegacyPanels =
        {
            "game/hud/EditorPanel.cs",
            "game/hud/EditorActionPanel.cs",
            "game/hud/EditorMenuPanel.cs",
            "game/hud/EditorDialogPanel.cs",
        };

        foreach (string rel in retiredLegacyPanels)
            Assert.False(File.Exists(Path.Combine(root, rel)), $"Legacy text HUD panel '{rel}' should be deleted (O6-B).");

        string[] newControlFiles =
        {
            "game/editor/hud/EditorBrowserDialog.cs",
            "game/editor/radiant/EditorRadiantChrome.cs",
            "game/editor/radiant/EditorEntityPanel.cs",
            "game/editor/radiant/EditorSurfacePanel.cs",
            "game/editor/radiant/EditorRadiantStatusBar.cs",
        };

        foreach (string rel in newControlFiles)
        {
            string full = Path.Combine(root, rel);
            Assert.True(File.Exists(full), $"Expected Control file '{rel}' to exist.");
            string src = File.ReadAllText(full);
            Assert.DoesNotContain("override void _Process(", src, StringComparison.Ordinal);
        }
    }
}
