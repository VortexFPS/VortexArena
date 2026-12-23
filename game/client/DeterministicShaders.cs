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
/// the tree, walks the materials it draws with (overrides, overlays, mesh surfaces, multimesh meshes, next passes,
/// particle process and draw-pass materials, fog volumes, canvas materials, a world environment's or a camera's sky).
/// A <see cref="ShaderMaterial"/> whose shader (or one of its includes) reads <c>TIME</c> is rewritten in place: the
/// include bodies first, then the shader's own code, which recompiles it against the capture clock. Each shader and
/// include is visited once. Outside a capture nothing is hooked.
///
/// [T65 hardening] Three passes, because a node's materials are not all there when it enters the tree:
/// <list type="number">
///   <item>at <c>NodeAdded</c> (before the node's <c>_Ready</c>);</item>
///   <item>again in <c>RenderingServer.frame_pre_draw</c> of the same frame, for every node that entered during it:
///   a material a script assigns in <c>_Ready</c> or in the same frame's <c>_Process</c> (the common
///   "instantiate, add, then set <c>MaterialOverride</c>" pattern) is adopted before the frame is drawn;</item>
///   <item>a sweep of the whole tree at every replay discontinuity, the capture's seek among them
///   (<see cref="SweepAtDiscontinuity"/>): whatever was assigned later during the warm-up or the rehearsal is adopted
///   before the clip's first frame.</item>
/// </list>
/// What is still missed: a material assigned to a node already in the tree, on a later frame, during the clip itself
/// (until the next discontinuity). The capture log says how many shaders each pass adopted.
///
/// A node entering mid-clip is adopted on the frame it enters, which is the same frame in every render (the capture
/// drive is deterministic), so its first drawn frame already reads the capture clock.
/// </summary>
public static class DeterministicShaders
{
    /// <summary>Profiler scope of the same-frame second look (registered in FrameProfiler.TopLevelNodeScopes; it runs
    /// from <c>RenderingServer.frame_pre_draw</c>, outside any node's _Process).</summary>
    public const string ProfScope = "capture.shaders";

    private static readonly HashSet<ulong> s_seen = new();
    // Include path → whether its body was rewritten. A shader compiled before its include was rewritten (it was loaded
    // before another shader's adoption reached the include) still needs the recompile, so the answer is remembered.
    private static readonly Dictionary<string, bool> s_includes = new();
    // Nodes that entered the tree this frame, looked at again before the frame is drawn.
    private static readonly List<ulong> s_enteredThisFrame = new();
    private static Callable s_preDraw;
    private static bool s_installed;

    /// <summary>Shaders rewritten so far (for the capture log).</summary>
    public static int Adopted { get; private set; }

    /// <summary>Of <see cref="Adopted"/>, the ones only the same-frame second look or a sweep found (material assigned
    /// after the node entered the tree).</summary>
    public static int AdoptedLate { get; private set; }

    /// <summary>Hook the tree in a render child; a no-op otherwise. Called once, by VideoCaptureHook.</summary>
    public static void Install(SceneTree tree)
    {
        if (!PresentationDeterminism.Active || s_installed)
            return;
        s_installed = true;
        tree.NodeAdded += OnNodeAdded;
        s_preDraw = Callable.From(OnFramePreDraw);
        RenderingServer.Singleton.Connect(RenderingServer.SignalName.FramePreDraw, s_preDraw);
    }

    /// <summary>
    /// [T65 hardening] Walk every node in <paramref name="tree"/> and adopt what it draws with now. NetGame calls it at
    /// every replay discontinuity (the capture's seek among them), so a material assigned after its node entered the
    /// tree, during the warm-up or the rehearsal, is on the capture clock before the clip's first frame. No-op outside
    /// a capture.
    /// </summary>
    public static void SweepAtDiscontinuity(SceneTree tree)
    {
        if (!s_installed || !PresentationDeterminism.Active)
            return;
        int before = Adopted;
        var stack = new Stack<Node>();
        stack.Push(tree.Root);
        while (stack.Count > 0)
        {
            Node node = stack.Pop();
            VisitNode(node);
            for (int i = node.GetChildCount() - 1; i >= 0; i--)
                stack.Push(node.GetChild(i));
        }
        AdoptedLate += Adopted - before;
    }

    private static void OnNodeAdded(Node node)
    {
        VisitNode(node);
        s_enteredThisFrame.Add(node.GetInstanceId());
    }

    private static void OnFramePreDraw()
    {
        if (s_enteredThisFrame.Count == 0)
            return;
        using var _ = VortexArena.Common.Diagnostics.Prof.Sample(ProfScope);
        int before = Adopted;
        foreach (ulong id in s_enteredThisFrame)
            if (GodotObject.InstanceFromId(id) is Node node && GodotObject.IsInstanceValid(node) && node.IsInsideTree())
                VisitNode(node);
        s_enteredThisFrame.Clear();
        AdoptedLate += Adopted - before;
    }

    private static void VisitNode(Node node)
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
            case CpuParticles3D cpu:
                Visit(cpu.Mesh);
                break;
            case MeshInstance3D mesh:
                for (int i = 0; i < mesh.GetSurfaceOverrideMaterialCount(); i++)
                    Visit(mesh.GetSurfaceOverrideMaterial(i));
                Visit(mesh.Mesh);
                break;
            case MultiMeshInstance3D multi:
                Visit(multi.Multimesh?.Mesh);
                break;
            case FogVolume fog:
                Visit(fog.Material);
                break;
            case WorldEnvironment env:
                Visit(env.Environment?.Sky?.SkyMaterial);
                break;
            case Camera3D camera:
                Visit(camera.Environment?.Sky?.SkyMaterial);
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
        // [T65 hardening] A rewritten include also makes the shader declare the global at its own top level
        // (CaptureShaderTime.Rewrite(code, declare)): an include pulled in inside a function body cannot declare a
        // uniform there, and the guard then skips the include's copy. The changed code also forces the recompile that
        // makes the rewritten include reach this shader.
        string rewritten = includeChanged ? CaptureShaderTime.ApplyDeclaring(code) : CaptureShaderTime.Apply(code);
        if (ReferenceEquals(rewritten, code) && !includeChanged)
            return;
        // Already declaring (or headerless, which cannot happen for a Shader resource): a trailing newline still
        // forces the recompile.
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
