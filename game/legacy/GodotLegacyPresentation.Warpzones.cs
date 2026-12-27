// Warpzones in legacy mode: the windows of the level show the live view of where they lead.
//
// The renderer is the native game's (PortalRenderer). It looks for the windows under the level's "Portals" node
// and for the pairs in a WarpzoneManager; legacy mode has no entities of the native game to take the pairs from,
// so they are worked out from the map file (LegacyWarpzones). Without it a window kept its placeholder, a
// dark sheet: the shader (dp_camera) names no picture of its own.
using System.Collections.Generic;
using Godot;
using VortexArena.Formats.Bsp;
using VortexArena.Game.Client;
using VortexArena.Legacy.Presentation;

namespace VortexArena.Game.Legacy;

public sealed partial class GodotLegacyPresentation
{
    private LegacyWarpzones? _warpzones;
    private PortalRenderer? _portals;
    private readonly LegacyExitClusters _exitClusters = new();
    private static readonly List<System.Numerics.Vector3> s_noExits = new();

    // True for "*N" when the level itself draws it, as a window (see LegacyWarpzones.WindowModels).
    private bool IsWarpzoneWindow(int model) => _portals is not null && _warpzones is { } zones && zones.WindowModels.Contains(model);

    // The level is built and in the scene: its windows are given their views.
    private void AttachWarpzones(BspData bsp, LegacyWarpzones zones)
    {
        ReleaseWarpzones();
        if (_mapRoot is null || !zones.Any) return;
        _warpzones = zones;
        _portals = new PortalRenderer { Name = "PortalRenderer" };
        _sceneRoot.AddChild(_portals);
        // Driven by AdvanceParticles, once the program has placed the camera, and not a second time by the tree.
        _portals.SetProcess(false);
        _portals.Setup(_mapRoot, _camera, zones.Zones, model => zones.Cameras.GetValueOrDefault(model));
        _note($"warpzones: {zones.Zones.Zones.Count} linked, {zones.Cameras.Count} fixed cameras, {bsp.Models.Length} models");
    }

    // Before anything that asks which places are on screen: the water's cameras, the particles, the visibility culls.
    private void TickWarpzones(double delta)
    {
        if (_portals is { } portals && GodotObject.IsInstanceValid(portals) && portals.IsInsideTree())
        {
            portals.TickFrame(delta);
            if (_exitClusters.Update(DpPvs() is { HasVis: true } pvs ? pvs : null, PortalRenderer.ActiveExitViewsQuake)) _cullStamp++;
        }
        else if (_exitClusters.Update(null, s_noExits)) _cullStamp++;
    }

    // Out of the tree at once, not at the end of the frame: leaving it clears what the renderer publishes, which
    // must not happen after the next level's renderer has filled it.
    private void ReleaseWarpzones()
    {
        _warpzones = null;
        if (_portals is { } portals && GodotObject.IsInstanceValid(portals))
        {
            portals.GetParent()?.RemoveChild(portals);
            portals.QueueFree();
        }
        _portals = null;
        if (_exitClusters.Update(null, s_noExits)) _cullStamp++;
    }
}
