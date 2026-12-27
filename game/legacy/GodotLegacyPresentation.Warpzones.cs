// Warpzones in legacy mode: the windows of the level show the live view of where they lead.
//
// The renderer is the native game's (PortalRenderer). It looks for the windows under the level's "Portals" node
// and for the pairs in a WarpzoneManager. Static pairs are worked out from the map file at load time
// (LegacyWarpzones) with zero per-frame QuakeC overhead; moving, ambiguous, or dynamically reconnected warpzones
// and cameras are updated live by querying each submitted CSQC entity's .camera_transform callback (DarkPlaces's
// CL_VM_TransformView contract) when potentially visible.
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Engine.Collision;
using VortexArena.Formats.Bsp;
using VortexArena.Game.Client;
using VortexArena.Legacy.Csqc;
using VortexArena.Legacy.Presentation;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Legacy;

public sealed partial class GodotLegacyPresentation
{
    private LegacyWarpzones? _warpzones;
    private PortalRenderer? _portals;
    private readonly LegacyExitClusters _exitClusters = new();
    private readonly List<LegacyWarpzones.SubmittedWindow> _submittedWarpzones = new();
    private static readonly List<NVec3> s_noExits = new();

    // True for "*N" when the level itself draws it, as a window (see LegacyWarpzones.WindowModels).
    private bool IsWarpzoneWindow(int model) => _portals is not null && _warpzones is { } zones && zones.WindowModels.Contains(model);

    // Called from AddEntityCore only for "*N" brush entities carrying a non-zero .camera_transform.
    private void RecordWarpzoneSubmission(in LegacyRenderEntity entity)
    {
        if (_warpzones is not { Any: true } zones) return;
        if (!BspWarpzoneViews.TryInlineModel(entity.Model, out int model) || !zones.WindowModels.Contains(model)) return;
        int edict = entity.SourceEdict > 0 ? entity.SourceEdict : entity.Edict;
        if (edict <= 0) return;
        _submittedWarpzones.Add(new LegacyWarpzones.SubmittedWindow(edict, model, N(entity.Origin), N(entity.Angles), entity.CameraTransform));
    }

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
        _portals.Setup(_mapRoot, _camera, zones.Zones, model => zones.GetCameraPose(model));
        _note($"warpzones: {zones.Zones.Zones.Count} zones ({zones.DynamicWindowModels.Count} dynamic), {zones.CameraModels.Count} cameras, {bsp.Models.Length} models");
    }

    // Before anything that asks which places are on screen: the water's cameras, the particles, the visibility culls.
    private void TickWarpzones(double delta)
    {
        if (_portals is { } portals && GodotObject.IsInstanceValid(portals) && portals.IsInsideTree())
        {
            if (_warpzones is { } zones && _host is { } host)
            {
                var submitted = CollectionsMarshal.AsSpan(_submittedWarpzones);
                if (zones.NeedsSync(host, submitted))
                {
                    using var _ = Prof.Sample("legacy.warpzones");
                    zones.SyncFromCsqc(host, submitted, IsWarpzonePotentiallyVisible);
                }
            }
            portals.TickFrame(delta);
            if (_exitClusters.Update(DpPvs() is { HasVis: true } pvs ? pvs : null, PortalRenderer.ActiveExitViewsQuake)) _cullStamp++;
        }
        else if (_exitClusters.Update(null, s_noExits)) _cullStamp++;
    }

    private bool IsWarpzonePotentiallyVisible(int model)
    {
        if (_warpzones is not { } zones || !zones.TryGetWorldBounds(model, out NVec3 mins, out NVec3 maxs))
            return true;
        if (DpPvs() is not { HasVis: true } pvs)
            return true;
        int cluster = pvs.LeafCluster(pvs.FindLeaf(N(View.Origin)));
        if (cluster < 0) return true;
        const float Pad = 32f;
        return pvs.BoxAnyClusterVisibleFrom(cluster, mins - new NVec3(Pad), maxs + new NVec3(Pad));
    }

    // Out of the tree at once, not at the end of the frame: leaving it clears what the renderer publishes, which
    // must not happen after the next level's renderer has filled it.
    private void ReleaseWarpzones()
    {
        _warpzones = null;
        _submittedWarpzones.Clear();
        if (_portals is { } portals && GodotObject.IsInstanceValid(portals))
        {
            portals.GetParent()?.RemoveChild(portals);
            portals.QueueFree();
        }
        _portals = null;
        if (_exitClusters.Update(null, s_noExits)) _cullStamp++;
    }
}
