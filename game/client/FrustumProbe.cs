using System;
using System.Collections.Generic;
using System.Text;
using Godot;
using VortexArena.Common.Math;
using VortexArena.Game.Menu;

namespace VortexArena.Game.Client;

/// <summary>
/// <c>r_debug_frustum_probe 1</c>: finds the camera behind Godot's
/// <c>ERROR: Condition "!res" is true. Returning: false</c> at <c>RenderingLightCuller::prepare_camera</c>
/// (rendering_light_culler.cpp:544). Godot prints that error when it cannot compute one of the eight corners of a
/// camera's view frustum, which happens when two of the frustum's planes are close to parallel. It then skips light
/// culling for that render, so the cost is lights culled less well, not a wrong picture. The engine's message
/// names no camera, and on 2026-12-20 the bursts after a map load on solarium and warfare could not be reproduced
/// locally, so this probe exists to be switched on where the error does happen.
///
/// <para>While on, every frame it runs the same corner test (<see cref="FrustumCornerCheck"/>, a copy of
/// Plane::intersect_3's test) over each camera that is current in its viewport, and logs a failing camera's scene
/// path, projection, viewport and planes: the first <see cref="FullReports"/> failures of each camera in full,
/// then one line every <see cref="RepeatEvery"/> failures. Cameras are collected when the probe is switched on
/// and from <see cref="SceneTree.NodeAdded"/> afterwards, so a short-lived camera is seen too.</para>
///
/// <para>Inert at the default 0: one cached cvar compare per frame, no profiler scope, no tree walk. Ticked by
/// ClientWorld's renderer pump outside <c>cw.process</c>, like its other child renderers.</para>
/// </summary>
public partial class FrustumProbe : Node
{
    /// <summary>Failures of one camera reported with every field before the probe switches to periodic counts.</summary>
    private const int FullReports = 10;

    /// <summary>After <see cref="FullReports"/>, one line per this many further failures of the same camera.</summary>
    private const int RepeatEvery = 300;

    private static readonly string[] PlaneNames = { "near", "far", "left", "top", "right", "bottom" };

    private int _cvarVer = int.MinValue;
    private bool _wanted, _on;
    private SceneTree? _tree;
    private readonly HashSet<Camera3D> _cameras = new();
    private readonly List<Camera3D> _gone = new();
    private readonly Dictionary<ulong, int> _failures = new();   // by camera instance id
    private readonly System.Numerics.Vector3[] _normals = new System.Numerics.Vector3[6];
    private long _checks, _failedChecks;

    public override void _Process(double delta) => TickFrame(delta);

    public override void _ExitTree() => SetOn(false);

    public void TickFrame(double delta)
    {
        int cver = MenuState.Cvars.ChangeVersion;
        if (cver == 0 || cver != _cvarVer)
        {
            _cvarVer = cver;
            string s = MenuState.Cvars.GetString("r_debug_frustum_probe");
            _wanted = !string.IsNullOrWhiteSpace(s) && MenuState.Cvars.GetFloat("r_debug_frustum_probe") != 0f;
        }
        if (_wanted != _on) SetOn(_wanted);
        if (!_on) return;

        using var _prof = FrameProfiler.Scope("frustumprobe");
        foreach (Camera3D cam in _cameras)
        {
            if (!IsInstanceValid(cam) || !cam.IsInsideTree())
            {
                _gone.Add(cam);   // NodeAdded brings it back if it re-enters the tree
                continue;
            }
            if (cam.Current) Check(cam);
        }
        if (_gone.Count > 0)
        {
            foreach (Camera3D cam in _gone) _cameras.Remove(cam);
            _gone.Clear();
        }
    }

    private void SetOn(bool on)
    {
        if (on == _on) return;
        _on = on;
        if (on)
        {
            _tree = GetTree();
            _tree.NodeAdded += OnNodeAdded;
            foreach (Node n in _tree.Root.FindChildren("*", "Camera3D", true, false))
                if (n is Camera3D cam) _cameras.Add(cam);
            _checks = _failedChecks = 0;
            _failures.Clear();
            GD.Print($"[frustumprobe] on: watching {_cameras.Count} camera(s) for frusta Godot's light culler cannot use");
        }
        else
        {
            if (_tree is not null && IsInstanceValid(_tree)) _tree.NodeAdded -= OnNodeAdded;
            _tree = null;
            GD.Print($"[frustumprobe] off: {_failedChecks} failing check(s) out of {_checks}, from {_failures.Count} camera(s)");
            _cameras.Clear();
        }
    }

    private void OnNodeAdded(Node node)
    {
        if (node is Camera3D cam) _cameras.Add(cam);
    }

    private void Check(Camera3D cam)
    {
        Godot.Collections.Array<Plane> planes = cam.GetFrustum();
        if (planes.Count < 6) return;
        for (int i = 0; i < 6; i++)
        {
            Vector3 n = planes[i].Normal;
            _normals[i] = new System.Numerics.Vector3(n.X, n.Y, n.Z);
        }
        _checks++;
        int corner = FrustumCornerCheck.FirstDegenerateCorner(_normals, out float denom);
        if (corner < 0) return;

        _failedChecks++;
        ulong id = cam.GetInstanceId();
        _failures.TryGetValue(id, out int count);
        _failures[id] = ++count;
        if (count <= FullReports) GD.Print(Describe(cam, planes, corner, denom, count));
        else if (count % RepeatEvery == 0)
            GD.Print($"[frustumprobe] {cam.GetPath()} still failing: {count} failures so far "
                + $"(corner {FrustumCornerCheck.CornerName(corner)}, denom {denom:G4})");
    }

    /// <summary>The full report for one camera whose frustum has no <paramref name="corner"/>; also used by
    /// <see cref="LightCullerErrorWatch"/>, under its own <paramref name="tag"/>.</summary>
    internal static string Describe(Camera3D cam, Godot.Collections.Array<Plane> planes, int corner, float denom, int count,
        string tag = "[frustumprobe]")
    {
        var sb = new StringBuilder(512);
        sb.Append(tag).Append(' ').Append(cam.GetPath())
          .Append(" has no ").Append(FrustumCornerCheck.CornerName(corner)).Append(" corner (denom ")
          .Append(denom.ToString("G4")).Append(", failure ").Append(count)
          .Append(", frame ").Append(Godot.Engine.GetProcessFrames()).Append(")\n");

        sb.Append("  projection=").Append(cam.Projection)
          .Append(" fov=").Append(cam.Fov.ToString("0.###"))
          .Append(" size=").Append(cam.Size.ToString("0.###"))
          .Append(" near=").Append(cam.Near.ToString("G6"))
          .Append(" far=").Append(cam.Far.ToString("G6"))
          .Append(" offset=").Append(cam.FrustumOffset)
          .Append(" keep=").Append(cam.KeepAspect)
          .Append(" h_offset=").Append(cam.HOffset.ToString("0.###"))
          .Append(" v_offset=").Append(cam.VOffset.ToString("0.###")).Append('\n');

        Viewport vp = cam.GetViewport();
        sb.Append("  viewport=").Append(vp.GetPath()).Append(" visible=").Append(vp.GetVisibleRect().Size);
        if (vp is SubViewport sv)
            sb.Append(" size=").Append(sv.Size).Append(" update=").Append(sv.RenderTargetUpdateMode);
        sb.Append('\n');

        Transform3D t = cam.GlobalTransform;
        sb.Append("  origin=").Append(t.Origin)
          .Append(" forward=").Append(-t.Basis.Z)
          .Append(" basis_det=").Append(t.Basis.Determinant().ToString("G6")).Append('\n');

        sb.Append("  planes:");
        for (int i = 0; i < 6 && i < planes.Count; i++)
        {
            Plane p = planes[i];
            sb.Append(' ').Append(PlaneNames[i]).Append("=(")
              .Append(p.Normal.X.ToString("G6")).Append(", ")
              .Append(p.Normal.Y.ToString("G6")).Append(", ")
              .Append(p.Normal.Z.ToString("G6")).Append(" | ")
              .Append(p.D.ToString("G6")).Append(')');
        }
        return sb.ToString();
    }
}
