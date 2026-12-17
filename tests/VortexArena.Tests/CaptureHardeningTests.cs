using System;
using System.Collections.Generic;
using System.Linq;
using VortexArena.Common.Presentation;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// [T65 hardening] The capture-hardening round toward bit-identical frames (video-capture.md §11.7, 2026-12-17
/// follow-up): the shader clock tokenizer and its registration gate, particle pinning and restart reseeding, the
/// always-on rehearsal and the clip asset scan, and the camera tunables a render child is pinned to.
/// </summary>
public sealed partial class CaptureHardeningTests
{
    // ---------------------------------------------------------------------------------------------
    //  CaptureShaderTime: a tokenizer, not a text search
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Shader_Time_Rewrite_Skips_Comments_Strings_And_Member_Names()
    {
        const string code = "/* shader_type canvas_item; TIME */\n"
                            + "shader_type spatial;\n"
                            + "#include \"res://shaders/TIME.gdshaderinc\"\n"
                            + "struct S { float TIME_OFFSET; };\n"
                            + "void fragment() {\n"
                            + "    // TIME here is a comment\n"
                            + "    float a = TIME; /* TIME */ float b = s.TIME;\n"
                            + "    float c = 1.0e-3*TIME+TIMER;\n"
                            + "}\n";
        string r = CaptureShaderTime.Rewrite(code);
        Assert.StartsWith("/* shader_type canvas_item; TIME */\nshader_type spatial;\n" + CaptureShaderTime.Declaration, r);
        Assert.Contains("#include \"res://shaders/TIME.gdshaderinc\"", r);     // a string is not code
        Assert.Contains("// TIME here is a comment", r);
        Assert.Contains("float a = va_capture_time; /* TIME */ float b = s.TIME;", r); // a member is not the builtin
        Assert.Contains("1.0e-3*va_capture_time+TIMER", r);
        Assert.Contains("TIME_OFFSET", r);
    }

    [Fact]
    public void Shader_Time_Rewrite_Anchors_After_Every_Mode_Statement_And_Never_Declares_Twice()
    {
        const string code = "shader_type spatial;\nrender_mode unshaded;\nstencil_mode read;\nvoid vertex() { VERTEX.x += TIME; }\n";
        string once = CaptureShaderTime.Rewrite(code);
        Assert.True(once.IndexOf(CaptureShaderTime.Declaration, StringComparison.Ordinal)
                    > once.IndexOf("stencil_mode", StringComparison.Ordinal));
        // Idempotent: a rewritten source has no TIME left and already declares the global.
        Assert.Same(once, CaptureShaderTime.Rewrite(once));
        // A source that declares the global and still reads TIME gets its tokens replaced, no second declaration.
        string mixed = CaptureShaderTime.Rewrite(once + "void light() { DIFFUSE_LIGHT = vec3(TIME); }\n");
        Assert.Single(AllIndexes(mixed, "global uniform float va_capture_time;"));
        Assert.DoesNotContain("vec3(TIME)", mixed);
    }

    [Fact]
    public void Shader_Include_Bodies_Get_A_Guarded_Declaration_So_Shader_And_Include_May_Both_Declare()
    {
        const string include = "float pulse() { return sin(TIME); }\n";
        string inc = CaptureShaderTime.RewriteInclude(include);
        Assert.StartsWith(CaptureShaderTime.Declaration + "\n", inc);
        Assert.Contains("sin(va_capture_time)", inc);
        string plain = include.Replace("TIME", "t", StringComparison.Ordinal);
        Assert.Same(plain, CaptureShaderTime.RewriteInclude(plain));
        // Both carry the same guard, so a shader that reads TIME and includes a body that does too declares once
        // after preprocessing.
        Assert.Contains("#ifndef " + CaptureShaderTime.Guard, CaptureShaderTime.Declaration);
        Assert.Contains("#define " + CaptureShaderTime.Guard, CaptureShaderTime.Declaration);
        Assert.Equal(new[] { "res://a.gdshaderinc", "res://b/c.gdshaderinc" },
            CaptureShaderTime.IncludePaths("shader_type spatial;\n// #include \"res://x.gdshaderinc\"\n#include \"res://a.gdshaderinc\"\n"
                                           + "/* #include \"res://y.gdshaderinc\" */\n#include \"res://b/c.gdshaderinc\"\n"));
    }

    [Fact]
    public void Shader_Include_Paths_Are_Bounded()
    {
        string many = "shader_type spatial;\n" + string.Concat(Enumerable.Range(0, 200).Select(i => $"#include \"res://{i}.inc\"\n"));
        Assert.Equal(CaptureShaderTime.MaxIncludes, CaptureShaderTime.IncludePaths(many).Count);
        string longPath = "#include \"res://" + new string('a', CaptureShaderTime.MaxIncludePathLength + 10) + "\"\n";
        Assert.Empty(CaptureShaderTime.IncludePaths(longPath));
        Assert.Empty(CaptureShaderTime.IncludePaths("#include \"res://unterminated\n")); // no closing quote
        Assert.Empty(CaptureShaderTime.IncludePaths("#include"));
    }

    [Fact]
    public void Shader_Resource_Text_Is_Rewritten_Inside_Its_Escaped_Code_Property()
    {
        const string tres = "[gd_resource type=\"Shader\" format=3 uid=\"uid://x\"]\n\n"
                            + "[ext_resource type=\"Texture2D\" path=\"res://t.png\" id=\"1\"]\n\n"
                            + "[resource]\ncode = \"shader_type spatial;\n// a \\\"quoted\\\" TIME\nvoid fragment() { ALBEDO = vec3(fract(TIME)); }\n\"\n";
        string r = CaptureShaderTime.RewriteResourceText(tres);
        Assert.Contains("vec3(fract(va_capture_time))", r);
        Assert.Contains("// a \\\"quoted\\\" TIME", r);                   // escapes survive, the comment is untouched
        Assert.StartsWith("[gd_resource type=\"Shader\" format=3 uid=\"uid://x\"]\n\n[ext_resource", r);
        Assert.EndsWith("\"\n", r);

        const string scene = "[gd_scene format=3]\n\n[sub_resource type=\"ShaderInclude\" id=\"i\"]\ncode = \"float f() { return TIME; }\"\n\n"
                             + "[sub_resource type=\"Shader\" id=\"s\"]\ncode = \"shader_type canvas_item;\nvoid fragment() { COLOR.a = TIME; }\"\n\n"
                             + "[sub_resource type=\"StandardMaterial3D\" id=\"m\"]\ncode = \"TIME\"\n";
        string rs = CaptureShaderTime.RewriteResourceText(scene);
        Assert.Contains("float f() { return va_capture_time; }", rs);
        Assert.Contains("COLOR.a = va_capture_time;", rs);
        Assert.Contains("[sub_resource type=\"StandardMaterial3D\" id=\"m\"]\ncode = \"TIME\"", rs); // not a shader
        string still = scene.Replace("TIME", "X", StringComparison.Ordinal);
        Assert.Same(still, CaptureShaderTime.RewriteResourceText(still));
    }

    [Fact]
    public void Shader_Time_Apply_Rewrites_Only_After_The_Global_Is_Registered()
    {
        const string code = "shader_type spatial;\nvoid fragment() { ALPHA = fract(TIME); }\n";
        lock (VisualRandomStaticGate.Lock)
        {
            try
            {
                CaptureShaderTime.ResetRegistrationForTests();
                PresentationDeterminism.Enable(() => 0);
                // Under capture but before registration: unchanged (a rewritten shader would not compile), counted.
                Assert.Same(code, CaptureShaderTime.Apply(code));
                const string include = "float f() { return TIME; }";
                Assert.Same(include, CaptureShaderTime.ApplyInclude(include));
                Assert.Equal(2, CaptureShaderTime.UnregisteredRequests);
                CaptureShaderTime.Apply("shader_type spatial;\n"); // a source without TIME is not counted
                Assert.Equal(2, CaptureShaderTime.UnregisteredRequests);
                CaptureShaderTime.MarkUniformRegistered();
                Assert.Contains(CaptureShaderTime.Uniform, CaptureShaderTime.Apply(code));
                Assert.StartsWith(CaptureShaderTime.Declaration, CaptureShaderTime.ApplyInclude("float f() { return TIME; }"));
            }
            finally
            {
                PresentationDeterminism.Disable();
                CaptureShaderTime.ResetRegistrationForTests();
            }
        }
    }

    private static List<int> AllIndexes(string s, string what)
    {
        var at = new List<int>();
        for (int i = s.IndexOf(what, StringComparison.Ordinal); i >= 0; i = s.IndexOf(what, i + 1, StringComparison.Ordinal))
            at.Add(i);
        return at;
    }
}
