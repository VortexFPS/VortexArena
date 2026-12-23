using System.Text;
using System.Threading;

namespace VortexArena.Common.Presentation;

/// <summary>
/// [T65] The surface-shader clock under a video capture (planning/specs/video-capture.md §11.7).
///
/// <para>Q3 surface animation (tcMod scroll/turb/rotate/stretch/page, animMap flipbooks, deformVertexes) and the
/// other generated shaders that animate (water, warp-zone ripples, the modern particle process shader) read Godot's
/// built-in <c>TIME</c>. <c>TIME</c> counts every engine frame since the process started, and under Movie Maker every
/// frame has the same fixed step, so at a given clip frame it holds (frames before it) × step. The frames before the
/// capture's drive starts (boot, the loading curtain, loads that yield frames) differ between two renders of one
/// clip, so <c>TIME</c> at the clip would too, and the animated surfaces would be out of phase.</para>
///
/// <para>So while <see cref="PresentationDeterminism.Active"/>, every generated shader is rewritten at creation
/// (<see cref="Apply"/>) to read the global uniform <see cref="Uniform"/> instead of <c>TIME</c>, and the capture drive
/// publishes the drive plan's shader clock into it every frame (a product of the frame number: frames since the
/// seek / fps). Outside a capture the source is returned unchanged, so live play keeps Godot's clock untouched.</para>
///
/// <para>[T65 hardening] The rewrite is a tokenizer over the Godot shading language, not a text search: comments and
/// string literals (an <c>#include</c> path, a hint string) are copied as they are, a member access such as
/// <c>s.TIME</c> is not the builtin, and the header it anchors the declaration to is the first real
/// <c>shader_type</c> statement, not one mentioned in a comment. The declaration is preprocessor-guarded
/// (<see cref="Declaration"/>), so a shader and the <c>ShaderInclude</c> bodies it pulls in may each declare it.
/// Include bodies (no <c>shader_type</c>) get the guarded declaration at their top (<see cref="RewriteInclude"/>).
/// Resource shaders (a <c>.gdshader</c>, a shader embedded in a <c>.tres</c>/<c>.tscn</c>, a model's material) are
/// rewritten after Godot loaded them, on the <c>Shader</c> object's code (<c>DeterministicShaders</c> in the game),
/// not as file text: Godot parses the resource file itself, and its <c>code</c> property is the same source either way. A shader compiled before the global exists would fail to compile, so
/// <see cref="Apply"/> only rewrites once the host has called <see cref="MarkUniformRegistered"/> (the render child
/// registers the global before it switches determinism on); anything asked for earlier is left on <c>TIME</c> and
/// counted in <see cref="UnregisteredRequests"/> for the log.</para>
/// </summary>
public static class CaptureShaderTime
{
    /// <summary>The global shader uniform the capture's shaders read in place of <c>TIME</c>.</summary>
    public const string Uniform = "va_capture_time";

    /// <summary>The preprocessor guard of <see cref="Declaration"/>.</summary>
    public const string Guard = "VA_CAPTURE_TIME_DECLARED";

    /// <summary>The (guarded) declaration a rewritten source gains: once per compiled shader however many of its
    /// include bodies also carry it. It ends in a newline: Godot's preprocessor rejects anything after
    /// <c>#endif</c> on its line, and the declaration is spliced in mid-line (right after the header's <c>;</c>), so
    /// whatever followed the header on that line must start a line of its own.</summary>
    public const string Declaration = "#ifndef " + Guard + "\n#define " + Guard + "\nglobal uniform float " + Uniform + ";\n#endif\n";

    /// <summary>Godot's default <c>rendering/limits/time/time_rollover_secs</c>: <c>TIME</c> wraps here, and so does the
    /// capture clock (float32 seconds keep their precision).</summary>
    public const double RolloverSeconds = 3600.0;

    private static int s_registered;
    private static int s_unregistered;

    /// <summary>True once the host registered the global uniform (see <see cref="MarkUniformRegistered"/>).</summary>
    public static bool UniformRegistered => Volatile.Read(ref s_registered) != 0;

    /// <summary>Shaders asked for under capture before the uniform was registered; they keep Godot's <c>TIME</c>. The
    /// render child logs this at the clip start: anything but 0 means a shader compiled too early.</summary>
    public static int UnregisteredRequests => Volatile.Read(ref s_unregistered);

    /// <summary>The host registered <see cref="Uniform"/> as a global shader parameter: from now on <see cref="Apply"/>
    /// rewrites (before it, a rewritten shader would fail to compile on an unknown global).</summary>
    public static void MarkUniformRegistered() => Volatile.Write(ref s_registered, 1);

    /// <summary>Tests only: forget the registration and the counter.</summary>
    public static void ResetRegistrationForTests()
    {
        Volatile.Write(ref s_registered, 0);
        Volatile.Write(ref s_unregistered, 0);
    }

    /// <summary><paramref name="code"/> rewritten by <see cref="Rewrite"/> while capturing (once the uniform is
    /// registered), otherwise unchanged.</summary>
    public static string Apply(string code)
    {
        if (!PresentationDeterminism.Active)
            return code;
        if (!UniformRegistered)
        {
            if (code is not null && ContainsTime(code))
                Interlocked.Increment(ref s_unregistered);
            return code!;
        }
        return Rewrite(code!);
    }

    /// <summary><see cref="Apply"/> for a shader one of whose includes was rewritten: the declaration goes in even when
    /// the shader's own code reads no <c>TIME</c> (<see cref="Rewrite(string, bool)"/>).</summary>
    public static string ApplyDeclaring(string code)
    {
        if (!PresentationDeterminism.Active || !UniformRegistered)
            return code;
        return Rewrite(code, declare: true);
    }

    /// <summary>The include-body twin of <see cref="Apply"/> (<see cref="RewriteInclude"/>).</summary>
    public static string ApplyInclude(string code)
    {
        if (!PresentationDeterminism.Active)
            return code;
        if (!UniformRegistered)
        {
            if (code is not null && ContainsTime(code))
                Interlocked.Increment(ref s_unregistered);
            return code!;
        }
        return RewriteInclude(code!);
    }

    /// <summary>
    /// Replace every <c>TIME</c> builtin in a Godot shader source by <see cref="Uniform"/> and add
    /// <see cref="Declaration"/> after the header (the <c>shader_type</c> statement and any <c>render_mode</c> /
    /// <c>stencil_mode</c> statements right after it, so the declaration never sits between them). A source without a
    /// <c>TIME</c> builtin, or without a <c>shader_type</c> statement to anchor the declaration to, is returned
    /// unchanged (the same instance). A source that already carries the declaration does not get a second one.
    /// </summary>
    public static string Rewrite(string code) => Rewrite(code, declare: false);

    /// <summary>
    /// <see cref="Rewrite(string)"/>, and with <paramref name="declare"/> the declaration is added even when the
    /// shader's own code reads no <c>TIME</c>: for a shader whose <c>ShaderInclude</c> was rewritten
    /// (<see cref="RewriteInclude"/>). The include declares the global itself, but an include pulled in inside a
    /// function body would put that declaration inside the function, which does not compile; declared first at the
    /// including shader's top level, the include's guarded copy is skipped. Unchanged (same instance) when there is
    /// nothing to replace or declare, or no <c>shader_type</c> header to anchor to.
    /// </summary>
    public static string Rewrite(string code, bool declare)
    {
        ArgumentNullException.ThrowIfNull(code);
        List<Token> tokens = Tokenize(code);
        if (!declare && !tokens.Exists(IsTimeBuiltin))
            return code;
        int headerEnd = HeaderEnd(tokens, code);
        if (headerEnd < 0)
            return code;
        if (Declares(tokens) && !tokens.Exists(IsTimeBuiltin))
            return code;
        return Splice(code, tokens, Declares(tokens) ? -1 : headerEnd + 1, "\n" + Declaration);
    }

    // The source with every TIME builtin replaced and, when insertAt >= 0, insert placed at that offset.
    private static string Splice(string code, List<Token> tokens, int insertAt, string insert)
    {
        var sb = new StringBuilder(code.Length + insert.Length + 32);
        int at = 0;
        foreach (Token t in tokens)
        {
            if (!IsTimeBuiltin(t))
                continue;
            if (insertAt >= at && insertAt <= t.Start)
            {
                sb.Append(code, at, insertAt - at).Append(insert);
                at = insertAt;
                insertAt = -1;
            }
            sb.Append(code, at, t.Start - at).Append(Uniform);
            at = t.Start + t.Text.Length;
        }
        if (insertAt >= at)
        {
            sb.Append(code, at, insertAt - at).Append(insert);
            at = insertAt;
        }
        sb.Append(code, at, code.Length - at);
        return sb.ToString();
    }

    /// <summary>
    /// A <c>ShaderInclude</c> body (no <c>shader_type</c> of its own): every <c>TIME</c> builtin becomes
    /// <see cref="Uniform"/> and the guarded <see cref="Declaration"/> goes on top, so the include compiles into any
    /// shader whether or not that shader was rewritten too. Unchanged (same instance) without a <c>TIME</c> builtin.
    /// Limit: an include pulled in INSIDE a function body cannot declare a uniform there; such an include that reads
    /// <c>TIME</c> needs the including shader to read it too (its own rewrite then declares the global first).
    /// </summary>
    public static string RewriteInclude(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        List<Token> tokens = Tokenize(code);
        if (!tokens.Exists(IsTimeBuiltin))
            return code;
        return Splice(code, tokens, Declares(tokens) ? -1 : 0, Declaration);
    }

    /// <summary>True when <paramref name="code"/> reads the <c>TIME</c> builtin (comments and strings ignored).</summary>
    public static bool ContainsTime(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        return Tokenize(code).Exists(IsTimeBuiltin);
    }

    /// <summary>The paths of the <c>#include "…"</c> directives in <paramref name="code"/> (outside comments), in
    /// order: the include bodies a host must rewrite with <see cref="RewriteInclude"/> too. At most
    /// <see cref="MaxIncludes"/>; each path at most <see cref="MaxIncludePathLength"/> characters (longer ones are
    /// skipped: no real resource path is that long).</summary>
    public static List<string> IncludePaths(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        var paths = new List<string>();
        List<Token> tokens = Tokenize(code);
        for (int i = 0; i + 1 < tokens.Count && paths.Count < MaxIncludes; i++)
        {
            Token t = tokens[i];
            Token path = tokens[i + 1];
            if (t.Kind == TokenKind.Directive && t.Text == "#include" && path.Kind == TokenKind.String
                && path.Text.Length >= 2 && path.Text[^1] == '"' && path.Text.Length - 2 <= MaxIncludePathLength)
                paths.Add(path.Text[1..^1]);
        }
        return paths;
    }

    public const int MaxIncludes = 64;
    public const int MaxIncludePathLength = 1024;

    /// <summary>The value published for a capture clock of <paramref name="seconds"/> (wrapped like <c>TIME</c>).</summary>
    public static float Publish(double seconds)
        => double.IsFinite(seconds) && seconds > 0 ? (float)(seconds % RolloverSeconds) : 0f;

    // ---------------------------------------------------------------------------------------------
    //  The tokenizer
    // ---------------------------------------------------------------------------------------------

    private enum TokenKind : byte { Identifier, Punct, String, Directive }

    /// <summary>One token: its kind, where it starts, its text, and whether it follows a <c>.</c> (a member name, never
    /// a builtin).</summary>
    private readonly record struct Token(TokenKind Kind, int Start, string Text, bool AfterDot);

    private static bool IsTimeBuiltin(Token t) => t.Kind == TokenKind.Identifier && !t.AfterDot && t.Text == "TIME";

    private static bool Declares(List<Token> tokens)
    {
        for (int i = 0; i + 2 < tokens.Count; i++)
            if (tokens[i].Text == "global" && tokens[i + 1].Text == "uniform")
                for (int j = i + 2; j < tokens.Count && j < i + 6; j++)
                    if (tokens[j].Kind == TokenKind.Identifier && tokens[j].Text == Uniform)
                        return true;
        return false;
    }

    // Offset of the ';' that ends the header: shader_type …; then any render_mode/stencil_mode …; right after it.
    private static int HeaderEnd(List<Token> tokens, string code)
    {
        int i = tokens.FindIndex(t => t.Kind == TokenKind.Identifier && t.Text == "shader_type");
        if (i < 0)
            return -1;
        int semi = SemicolonAfter(tokens, i);
        if (semi < 0)
            return -1;
        while (semi + 1 < tokens.Count && tokens[semi + 1].Kind == TokenKind.Identifier
               && tokens[semi + 1].Text is "render_mode" or "stencil_mode")
        {
            int e = SemicolonAfter(tokens, semi + 1);
            if (e < 0)
                break;
            semi = e;
        }
        return tokens[semi].Start;
    }

    // Index of the first ';' token after index.
    private static int SemicolonAfter(List<Token> tokens, int index)
    {
        for (int j = index + 1; j < tokens.Count; j++)
            if (tokens[j].Kind == TokenKind.Punct && tokens[j].Text == ";")
                return j;
        return -1;
    }

    /// <summary>Tokens of a Godot shader source: identifiers, punctuation, string literals and preprocessor directive
    /// names. Comments and whitespace produce none; numbers are skipped whole (so <c>1e5</c> is not an identifier).</summary>
    private static List<Token> Tokenize(string code)
    {
        var tokens = new List<Token>();
        bool afterDot = false;
        int i = 0;
        while (i < code.Length)
        {
            char c = code[i];
            char next = i + 1 < code.Length ? code[i + 1] : '\0';
            if (c == '/' && next == '/')
            {
                while (i < code.Length && code[i] != '\n')
                    i++;
                continue;
            }
            if (c == '/' && next == '*')
            {
                int end = code.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? code.Length : end + 2;
                continue;
            }
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }
            int s = i;
            if (c == '"')
            {
                i++;
                while (i < code.Length && code[i] != '"' && code[i] != '\n')
                    i += code[i] == '\\' ? 2 : 1;
                i = System.Math.Min(code.Length, i + 1);
                tokens.Add(new Token(TokenKind.String, s, code[s..i], false));
                afterDot = false;
                continue;
            }
            if (c == '#')
            {
                i++;
                while (i < code.Length && (char.IsLetter(code[i]) || code[i] == '_'))
                    i++;
                tokens.Add(new Token(TokenKind.Directive, s, code[s..i], false));
                afterDot = false;
                continue;
            }
            if (char.IsDigit(c) || (c == '.' && char.IsDigit(next)))
            {
                i++;
                while (i < code.Length && (char.IsLetterOrDigit(code[i]) || code[i] == '.'
                                           || (code[i] is '+' or '-' && code[i - 1] is 'e' or 'E')))
                    i++;
                afterDot = false;
                continue;
            }
            if (char.IsLetter(c) || c == '_')
            {
                while (i < code.Length && (char.IsLetterOrDigit(code[i]) || code[i] == '_'))
                    i++;
                tokens.Add(new Token(TokenKind.Identifier, s, code[s..i], afterDot));
                afterDot = false;
                continue;
            }
            tokens.Add(new Token(TokenKind.Punct, i, c.ToString(), false));
            afterDot = c == '.';
            i++;
        }
        return tokens;
    }
}
