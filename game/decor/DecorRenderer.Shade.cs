using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using VortexArena.Decor;
using VortexArena.Formats.Lighting;
using VortexArena.Game.Vmap;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Decor;

public sealed partial class DecorRenderer
{
    private readonly record struct SunReceiver(MeshInstance3D Node, IReadOnlyList<NVec3> Points,
        IReadOnlyList<NVec3> Normals, IReadOnlyList<int> Indices, bool TwoSided);

    private readonly List<SunReceiver> _sunlit = new();
    private CancellationTokenSource? _shading;

    /// <summary>
    /// Takes the meshes the sun never reaches out of its light, so that their pixels skip its shadow maps. The answer
    /// is the same from every place, and the meshes still throw their shadows.
    /// </summary>
    private void ShadeFromSun(DecorLightingPreviewConfig config)
    {
        _shading?.Cancel();
        if (_document is null || _sunlit.Count == 0) return;
        var travel = config.SunTravelDirectionGodot;
        if (travel.LengthSquared() < .01f) return;
        var toward = -new NVec3(travel.X, -travel.Z, travel.Y);
        // The editor may change the document while the rays run.
        var walls = LightReach.Walls(_document).ToArray();
        var receivers = _sunlit.ToArray();
        var stop = (_shading = new CancellationTokenSource()).Token;
        Task.Run(() =>
        {
            var reach = new LightReach(walls, toward);
            var dark = new bool[receivers.Length];
            Parallel.For(0, receivers.Length, new ParallelOptions
            {
                CancellationToken = stop,
                MaxDegreeOfParallelism = Math.Max(1, System.Environment.ProcessorCount / 2),
            }, i =>
            {
                var r = receivers[i];
                dark[i] = !reach.Any(r.Points, r.TwoSided || r.Normals.Count != r.Points.Count ? null : r.Normals, r.Indices);
            });
            Callable.From(() =>
            {
                if (stop.IsCancellationRequested) return;
                int count = 0;
                for (int i = 0; i < receivers.Length; i++)
                {
                    if (!dark[i] || !GodotObject.IsInstanceValid(receivers[i].Node)) continue;
                    receivers[i].Node.Layers = EditorLighting.ShadedLayerMask;
                    count++;
                }
                GD.Print($"[Decor] the sun reaches {receivers.Length - count} of {receivers.Length} meshes");
            }).CallDeferred();
        }, stop);
    }
}
