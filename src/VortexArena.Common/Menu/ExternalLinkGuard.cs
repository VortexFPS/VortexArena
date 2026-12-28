using System;

namespace VortexArena.Common.Menu;

/// <summary>
/// Shared Godot-free policy and confirmation state for opening external web links from menu UIs.
/// Ensures external <c>http://</c>/<c>https://</c> URLs require explicit user confirmation before
/// leaving Vortex Arena, while local filesystem targets (such as opening the screenshots folder)
/// are not blocked.
/// </summary>
public static class ExternalLinkGuard
{
    public const string PromptTitle = "Open External Link?";
    public const string PromptBody = "This will open the link below in your web browser and take you out of Vortex Arena.";
    public const string OpenButtonLabel = "Open Link";
    public const string CancelButtonLabel = "Cancel";

    /// <summary>
    /// True when <paramref name="target"/> is an external HTTP or HTTPS web URL with a non-empty host.
    /// Local filesystem paths, <c>file://</c> URIs, empty strings, and other schemes return false.
    /// </summary>
    public static bool IsExternalWebUrl(string? target)
    {
        if (string.IsNullOrWhiteSpace(target))
            return false;
        string trimmed = target.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
            return false;
        if (!uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;
        return !string.IsNullOrWhiteSpace(uri.Host);
    }

    /// <summary>Build the canonical confirmation prompt payload for a validated external URL.</summary>
    public static ExternalLinkPrompt? CreatePrompt(string? url)
    {
        if (!IsExternalWebUrl(url))
            return null;
        return new ExternalLinkPrompt(PromptTitle, PromptBody, url!.Trim(), OpenButtonLabel, CancelButtonLabel);
    }
}

/// <summary>Immutable display content for the external-link confirmation dialog.</summary>
public sealed record ExternalLinkPrompt(
    string Title,
    string Body,
    string Url,
    string OpenLabel,
    string CancelLabel);

/// <summary>
/// Stateful single-use confirmation gate for menu link clicks. External web URLs stage a
/// <see cref="Pending"/> prompt and only invoke the opener on <see cref="Confirm"/>; local paths
/// pass straight through to the direct opener without gating.
/// </summary>
public sealed class ExternalLinkGate
{
    public ExternalLinkPrompt? Pending { get; private set; }

    /// <summary>
    /// Handle a click on <paramref name="target"/>. External web URLs open a pending confirmation
    /// prompt (returning true) without calling <paramref name="openDirect"/>. Non-external targets
    /// (e.g. local folders) invoke <paramref name="openDirect"/> immediately (returning false).
    /// </summary>
    public bool RequestOpen(string? target, Action<string> openDirect)
    {
        if (string.IsNullOrWhiteSpace(target))
            return false;
        string trimmed = target.Trim();
        if (ExternalLinkGuard.CreatePrompt(trimmed) is { } prompt)
        {
            Pending = prompt;
            return true;
        }
        openDirect(trimmed);
        return false;
    }

    /// <summary>Confirm the pending prompt, invoking <paramref name="openExternal"/> once with the exact URL.</summary>
    public bool Confirm(Action<string> openExternal)
    {
        if (Pending is not { } prompt)
            return false;
        Pending = null;
        openExternal(prompt.Url);
        return true;
    }

    /// <summary>Cancel the pending prompt (Cancel button or Escape) without opening anything.</summary>
    public bool Cancel()
    {
        if (Pending is null)
            return false;
        Pending = null;
        return true;
    }
}
