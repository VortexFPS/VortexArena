using System.Collections.Generic;
using Godot;
using VortexArena.Common.Presentation;

namespace VortexArena.Game.Client;

/// <summary>
/// [T65] The shader clock for shaders this game does not generate (planning/specs/video-capture.md §11.7). Every
/// shader the game builds from C# goes through <see cref="CaptureShaderTime.Apply"/> where it is created; a shader
/// that arrives as a resource (a <c>.gdshader</c> or <c>.tres</c> loaded with a scene, a material on an imported
/// model, a sky material) and the <c>ShaderInclude</c> bodies it pulls in would still read Godot's <c>TIME</c>,
/// which counts every frame since the process started and so differs between two renders of one clip.
///
/// In a render child, <see cref="Install"/> hooks <see cref="SceneTree.NodeAdded"/> and, for every node that enters
/// the tree, walks the materials it draws with (overrides, overlays, mesh surfaces, next passes, particle process
/// and draw-pass materials, canvas materials, a world environment's sky). A <see cref="ShaderMaterial"/> whose shader
/// (or one of its includes) reads <c>TIME</c> is rewritten in place: the include bodies first, then the shader's own
/// code, which recompiles it against the capture clock. Each shader and include is visited once. Outside a capture
/// nothing is hooked.
///
/// A node entering mid-clip is adopted on the frame it enters, which is the same frame in every render (the capture
/// drive is deterministic), so its first drawn frame already reads the capture clock.
/// </summary>
public static class DeterministicShaders
{
    private static readonly HashSet<ulong> s_seen = new();
    // Include path → whether its body was rewritten. A shader compiled before its include was rewritten (it was loaded
    // before another shader's adoption reached the include) still needs the recompile, so the answer is remembered.
    private static readonly Dictionary<string, bool> s_includes = new();

    /// <summary>Shaders rewritten so far (for the capture log).</summary>
    public static int Adopted { get; private set; }

    /// <summary>Hook the tree in a render child; a no-op otherwise. Called once, by VideoCaptureHook.</summary>
    public static void Install(SceneTree tree)
    {
        if (!PresentationDeterminism.Active)
            return;
        tree.NodeAdded += OnNodeAdded;
    }

    private static void OnNodeAdded(Node node)
    {
        switch (node)
        {
            case GpuParticles3D gpu:
                Visit(gpu.ProcessMaterial);
                Visit(gpu.DrawPass1);
                Visit(gpu.DrawPass2);
                Visit(gpu.DrawPass3);
                Visit(gpu.DrawPass4);
                break;
            case MeshInstance3D mesh:
                for (int i = 0; i < mesh.GetSurfaceOverrideMaterialCount(); i++)
                    Visit(mesh.GetSurfaceOverrideMaterial(i));
                Visit(mesh.Mesh);
                break;
            case WorldEnvironment env:
                Visit(env.Environment?.Sky?.SkyMaterial);
                break;
            case CanvasItem canvas:
                Visit(canvas.Material);
                break;
        }
        if (node is GeometryInstance3D geometry)
        {
            Visit(geometry.MaterialOverride);
            Visit(geometry.MaterialOverlay);
        }
    }

    private static void Visit(Mesh? mesh)
    {
        if (mesh is null)
            return;
        for (int i = 0; i < mesh.GetSurfaceCount(); i++)
            Visit(mesh.SurfaceGetMaterial(i));
    }

    private static void Visit(Material? material)
    {
        // Next-pass chains are short; the depth cap only guards a (malformed) cycle.
        for (int depth = 0; material is not null && depth < 8; depth++, material = material.NextPass)
            if (material is ShaderMaterial { Shader: { } shader })
                Adopt(shader);
    }

    /// <summary>Rewrite <paramref name="shader"/> (and its includes) to read the capture clock, once.</summary>
    public static void Adopt(Shader shader)
    {
        if (!s_seen.Add(shader.GetInstanceId()))
            return;
        string code = shader.Code ?? "";
        bool includeChanged = AdoptIncludes(code, 0);
        string rewritten = CaptureShaderTime.Apply(code);
        if (ReferenceEquals(rewritten, code) && !includeChanged)
            return;
        // A rewritten include only reaches a shader when the shader recompiles; a trailing newline forces that even
        // when the shader's own code had no TIME to replace.
        shader.Code = ReferenceEquals(rewritten, code) ? code + "\n" : rewritten;
        Adopted++;
    }

    private static bool AdoptIncludes(string code, int depth)
    {
        if (depth >= 8)
            return false;
        bool changed = false;
        foreach (string path in CaptureShaderTime.IncludePaths(code))
        {
            if (!path.StartsWith("res://", System.StringComparison.Ordinal))
                continue;
            if (s_includes.TryGetValue(path, out bool done))
            {
                changed |= done;
                continue;
            }
            s_includes[path] = false; // a cycle stops here
            if (ResourceLoader.Load(path) is not ShaderInclude include)
                continue;
            string body = include.Code ?? "";
            bool mine = AdoptIncludes(body, depth + 1);
            string rewritten = CaptureShaderTime.ApplyInclude(body);
            if (!ReferenceEquals(rewritten, body))
            {
                include.Code = rewritten;
                mine = true;
            }
            s_includes[path] = mine;
            changed |= mine;
        }
        return changed;
    }
}
