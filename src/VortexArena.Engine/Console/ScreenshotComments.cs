using System;
using System.Globalization;
using System.IO;
using System.Text;
using VortexArena.Common.Services;

namespace VortexArena.Engine.Console;

/// <summary>Optional match/location metadata included in the header of a paired screenshot comment file.</summary>
public readonly record struct ScreenshotCommentMetadata(
    string ScreenshotFileName,
    DateTime TimestampUtc,
    string Map = "",
    string Gametype = "",
    string Position = "",
    string Angles = "");

/// <summary>
/// Godot-free paired comment file naming, formatting, and writing for the developer <c>screenshotcomments</c>
/// feature. When <c>screenshotcomments 1</c> is enabled, taking a screenshot writes a paired
/// <c>&lt;screenshot_basename&gt;.txt</c> file beside the image inside <c>~/XonData/screenshots/</c>.
/// </summary>
public static class ScreenshotComments
{
    public const string CvarName = "screenshotcomments";
    public const string CommentExtension = ".txt";

    /// <summary>Register the archived <c>screenshotcomments</c> cvar (default 0).</summary>
    public static void RegisterDefaults(ICvarService cvars)
    {
        if (cvars is null)
            return;
        cvars.Register(CvarName, "0", CvarFlags.Save,
            "open a comment prompt after taking a screenshot and save notes to a paired <basename>.txt file next to the image");
    }

    /// <summary>True when <c>screenshotcomments</c> is enabled in <paramref name="cvars"/>.</summary>
    public static bool IsEnabled(ICvarService? cvars)
        => cvars is not null && cvars.GetFloat(CvarName) != 0f;

    /// <summary>
    /// Resolve the paired comment file path for <paramref name="screenshotPath"/>: same directory, same
    /// basename without the image extension, and a <c>.txt</c> extension.
    /// </summary>
    public static string GetCommentPath(string screenshotPath)
    {
        if (string.IsNullOrWhiteSpace(screenshotPath))
            throw new ArgumentException("Screenshot path must not be empty.", nameof(screenshotPath));

        string dir = Path.GetDirectoryName(screenshotPath) ?? "";
        string stem = Path.GetFileNameWithoutExtension(screenshotPath);
        string pairedName = stem + CommentExtension;
        string combined = string.IsNullOrEmpty(dir) ? pairedName : Path.Combine(dir, pairedName);
        return screenshotPath.Contains('/') && !screenshotPath.Contains('\\')
            ? combined.Replace('\\', '/')
            : combined;
    }

    /// <summary>Format the metadata header and trimmed comment body for a paired comment file.</summary>
    public static string FormatComment(string comment, ScreenshotCommentMetadata meta)
    {
        string body = NormalizeLineEndings(comment ?? "").Trim();
        var sb = new StringBuilder(256 + body.Length);
        if (!string.IsNullOrWhiteSpace(meta.ScreenshotFileName))
            sb.Append("# Screenshot: ").AppendLine(meta.ScreenshotFileName);
        DateTime utc = meta.TimestampUtc == default ? DateTime.UtcNow : meta.TimestampUtc.ToUniversalTime();
        sb.Append("# Captured: ").AppendLine(utc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(meta.Map))
        {
            sb.Append("# Map: ").Append(meta.Map.Trim());
            if (!string.IsNullOrWhiteSpace(meta.Gametype))
                sb.Append(" (").Append(meta.Gametype.Trim()).Append(')');
            sb.AppendLine();
        }
        if (!string.IsNullOrWhiteSpace(meta.Position) || !string.IsNullOrWhiteSpace(meta.Angles))
        {
            sb.Append("# Location: ");
            if (!string.IsNullOrWhiteSpace(meta.Position))
                sb.Append("pos ").Append(meta.Position.Trim());
            if (!string.IsNullOrWhiteSpace(meta.Angles))
            {
                if (!string.IsNullOrWhiteSpace(meta.Position))
                    sb.Append(" | ");
                sb.Append("ang ").Append(meta.Angles.Trim());
            }
            sb.AppendLine();
        }
        sb.AppendLine();
        sb.AppendLine(body);
        return sb.ToString();
    }

    /// <summary>
    /// Write the paired comment file next to <paramref name="screenshotPath"/>. Returns false (and writes nothing)
    /// when <paramref name="comment"/> is empty or whitespace.
    /// </summary>
    public static bool TryWriteComment(
        string screenshotPath,
        string? comment,
        ScreenshotCommentMetadata meta,
        out string commentPath)
    {
        commentPath = GetCommentPath(screenshotPath);
        if (string.IsNullOrWhiteSpace(comment))
            return false;

        string? dir = Path.GetDirectoryName(commentPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        ScreenshotCommentMetadata effectiveMeta = string.IsNullOrWhiteSpace(meta.ScreenshotFileName)
            ? meta with { ScreenshotFileName = Path.GetFileName(screenshotPath) }
            : meta;

        string formatted = FormatComment(comment, effectiveMeta);
        File.WriteAllText(commentPath, formatted, new UTF8Encoding(false));
        return true;
    }

    private static string NormalizeLineEndings(string s)
        => s.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
}
