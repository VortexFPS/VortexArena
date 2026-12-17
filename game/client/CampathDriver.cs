// Camera paths (T75) — the per-frame tick of camera-path authoring in a native replay.
//
// Design note. Two things about a camera path happen every rendered frame and must see the pose the camera host
// (CameraDirectorHost) has just presented: the flight recorder (`campath_record`) samples it, and a first-person
// Follow shot hides the body the camera sits inside. This node runs them. It is added to the tree right after the
// host, so it processes after it, and it is its own profiler line ("campath", registered in
// FrameProfiler.TopLevelNodeScopes) rather than a nested scope inside "camhost". Everything with a decision in it is
// Godot-free (VortexArena.Net.Cinematic); NetGame.Campath.cs supplies the tick.
using System;
using Godot;
using VortexArena.Common.Diagnostics;

namespace VortexArena.Game.Client;

/// <summary>[T75] Runs <see cref="Tick"/> once per frame after the camera host, under the "campath" profiler scope.</summary>
public sealed partial class CampathDriver : Node
{
    /// <summary>Profiler scope name (registered in FrameProfiler.TopLevelNodeScopes).</summary>
    public const string ProfScope = "campath";

    /// <summary>The frame's work (NetGame.CampathFrame).</summary>
    public Action? Tick { get; set; }

    public override void _Process(double delta)
    {
        using var _prof = Prof.Sample(ProfScope);
        Tick?.Invoke();
    }
}
