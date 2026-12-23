using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Mesh, layered-texture and rendering-device uploads must go through <c>game/loaders/EngineCollections.cs</c>. Called directly,
/// the generated Godot binding lets a garbage collection free the array while the engine is reading it, and
/// the client dies with an access violation (2026-12-22, picking a decoration theme in the map editor). That
/// happens only in a release build and only rarely, so no ordinary run catches a new direct call; this does.
/// </summary>
public sealed class EngineCollectionLifetimeTests
{
    private static readonly Regex DirectUpload = new(
        @"\.\s*(AddSurfaceFromArrays|CreateFromImages|UniformSetCreate|TextureCreate)\s*\(|\.\s*Create\s*\(\s*(Godot\.)?(Image\.Format\.|SdfTextureFormat)",
        RegexOptions.Compiled);

    private static readonly Regex LineComment = new(@"//[^\n]*", RegexOptions.Compiled);

    [Theory]
    [InlineData("mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);", true)]
    [InlineData("mesh\n    .AddSurfaceFromArrays(primitive, arrays, null, null, flags);", true)]
    [InlineData("cube.CreateFromImages(faces);", true)]
    [InlineData("tex.Create(Image.Format.Rgba8, 1, 1, 3, false, slices);", true)]
    [InlineData("device.UniformSetCreate(uniforms, shader, 0);", true)]
    [InlineData("device.TextureCreate(format, view);", true)]
    [InlineData("device.TextureCreateKept(format, view);", false)]
    [InlineData("mesh.AddSurfaceKept(Mesh.PrimitiveType.Triangles, arrays);", false)]
    [InlineData("// used to call mesh.AddSurfaceFromArrays(primitive, arrays)", false)]
    public void Detector_RecognisesDirectUploads(string source, bool expected)
        => Assert.Equal(expected, FindDirectUploads(source).Count > 0);

    [Fact]
    public void GameCode_UploadsEngineCollectionsOnlyThroughTheHelper()
    {
        Assert.NotEqual(TestPaths.Unresolved, TestPaths.RepoRoot);
        string game = Path.Combine(TestPaths.RepoRoot, "game");
        var offenders = new List<string>();
        int scanned = 0;
        foreach (string file in Directory.EnumerateFiles(game, "*.cs", SearchOption.AllDirectories))
        {
            if (Path.GetFileName(file) == "EngineCollections.cs")
                continue;
            scanned++;
            foreach (int line in FindDirectUploads(File.ReadAllText(file)))
                offenders.Add($"{Path.GetRelativePath(TestPaths.RepoRoot, file)}:{line}");
        }

        Assert.True(scanned > 100, $"only {scanned} source files found under {game}");
        Assert.True(offenders.Count == 0,
            "use the matching method that ends in Kept (game/loaders/EngineCollections.cs) at: "
                + string.Join(", ", offenders));
    }

    private static List<int> FindDirectUploads(string source)
    {
        // Comments go, line breaks stay, so the reported line numbers are the file's own.
        string code = LineComment.Replace(source, "");
        var lines = new List<int>();
        foreach (Match match in DirectUpload.Matches(code))
            lines.Add(code.AsSpan(0, match.Index).Count('\n') + 1);
        return lines;
    }
}
