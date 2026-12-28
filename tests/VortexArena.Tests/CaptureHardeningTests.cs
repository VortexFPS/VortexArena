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
        Assert.StartsWith(CaptureShaderTime.Declaration + "float pulse()", inc);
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
    public void Shader_Time_Declaration_Never_Shares_A_Line_With_What_Followed_The_Header()
    {
        // A one-line header: whatever followed the last mode statement on its line must not end up after #endif,
        // which Godot's preprocessor rejects ("Invalid endif directive").
        const string code = "shader_type spatial; render_mode unshaded; uniform float k; void fragment() { ALBEDO = vec3(TIME * k); }";
        string r = CaptureShaderTime.Rewrite(code);
        string[] lines = r.Split('\n');
        string endif = Assert.Single(lines, l => l.TrimStart().StartsWith("#endif", StringComparison.Ordinal));
        Assert.Equal("#endif", endif.Trim());
        Assert.Contains(lines, l => l.TrimStart().StartsWith("uniform float k;", StringComparison.Ordinal));
        Assert.EndsWith("\n", CaptureShaderTime.Declaration);
        // The include body: its first line of code starts on a line of its own too.
        Assert.Contains("#endif\nfloat f()", CaptureShaderTime.RewriteInclude("float f() { return TIME; }"));
    }

    [Fact]
    public void A_Shader_Whose_Include_Was_Rewritten_Declares_The_Global_At_Its_Own_Top_Level()
    {
        // The include is pulled in inside fragment(): its guarded declaration would land in the function body. The
        // including shader declares first, at top level, so the include's copy is skipped by the guard.
        const string code = "shader_type spatial;\nvoid fragment() {\n#include \"res://wave.gdshaderinc\"\n}\n";
        Assert.Same(code, CaptureShaderTime.Rewrite(code));                 // no TIME of its own: nothing by default
        string r = CaptureShaderTime.Rewrite(code, declare: true);
        int decl = r.IndexOf("global uniform float " + CaptureShaderTime.Uniform, StringComparison.Ordinal);
        Assert.True(decl > 0 && decl < r.IndexOf("void fragment()", StringComparison.Ordinal));
        Assert.Same(r, CaptureShaderTime.Rewrite(r, declare: true));        // already declared: unchanged
        Assert.Same("float f();", CaptureShaderTime.Rewrite("float f();", declare: true)); // no header to anchor to
        lock (VisualRandomStaticGate.Lock)
        {
            try
            {
                CaptureShaderTime.ResetRegistrationForTests();
                Assert.Same(code, CaptureShaderTime.ApplyDeclaring(code)); // outside a capture: untouched
                PresentationDeterminism.Enable(() => 0);
                Assert.Same(code, CaptureShaderTime.ApplyDeclaring(code)); // not registered yet: untouched
                CaptureShaderTime.MarkUniformRegistered();
                Assert.Equal(r, CaptureShaderTime.ApplyDeclaring(code));
            }
            finally
            {
                PresentationDeterminism.Disable();
                CaptureShaderTime.ResetRegistrationForTests();
            }
        }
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
