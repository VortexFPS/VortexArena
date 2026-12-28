using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using VortexArena.Formats.Vfs;

namespace VortexArena.Game.Loaders.Models;

/// <summary>
/// The <c>--check-models</c> self-test: builds every shipped <c>.md3</c> the way the game does and reports the
/// ones that come back with nothing to draw. It exists because the unit tests cannot reach the Godot-side model
/// builders, and a load-time optimisation once skipped building one-frame models altogether: every parser test
/// passed while most held weapons were invisible. Runs headless; <c>ci/ci.sh</c> calls it.
/// </summary>
public static class ModelMeshCheck
{
    /// <summary>Returns the process exit code: 0 when every model with geometry built a mesh.</summary>
    public static int Run(VirtualFileSystem? vfs)
    {
        if (vfs is null)
        {
            GD.Print("[ModelCheck] FAIL: no game data mounted");
            return 1;
        }

        var assets = new AssetLoader(vfs);
        int single = 0, total = 0;
        var empty = new List<string>();
        foreach (string path in vfs.Find("models/", "md3").Distinct().OrderBy(p => p, StringComparer.Ordinal))
        {
            Node3D? node = assets.LoadModel(path);
            // Tag-only models (h_*.md3 hands and the like) have no triangles in the file and are meant to be empty.
            if (node is Md3Morph morph && morph.HasDrawableSurface)
            {
                total++;
                if (morph.FrameCount <= 1)
                    single++;
                if (morph.MeshInstance.Mesh is not { } mesh || mesh.GetSurfaceCount() == 0)
                    empty.Add($"{path} ({morph.FrameCount} frame{(morph.FrameCount == 1 ? "" : "s")})");
            }
            node?.Free();
        }

        foreach (string e in empty)
            GD.Print($"[ModelCheck] no mesh: {e}");
        // Finding no one-frame model means the check looked at nothing useful, so that is a failure too.
        bool ok = empty.Count == 0 && single > 0;
        GD.Print($"[ModelCheck] {(ok ? "PASS" : "FAIL")}: {total} md3 models ({single} with one frame), {empty.Count} without a mesh");
        return ok ? 0 : 1;
    }
}
