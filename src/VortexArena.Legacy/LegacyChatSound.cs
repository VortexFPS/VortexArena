using System;
using VortexArena.Common.Services;
using VortexArena.Engine.Console;

namespace VortexArena.Legacy;

/// <summary>
/// Which sound a chat line from a stock server plays (console.c Con_MaskPrint): <c>con_chatsound_file</c>, or
/// <c>con_chatsound_team_file</c> for team and private chat, or this game's own mention chime in place of either.
/// What counts as team chat is <see cref="ChatFormatting.ParseMessage"/>'s answer, as on this game's own servers.
/// </summary>
public static class LegacyChatSound
{
    /// <param name="session">The session's cvars. The player's chat settings are copied into them.</param>
    /// <param name="player">The player's own cvars, the only place the mention settings are.</param>
    /// <param name="line">The line as the server sent it, control bytes included.</param>
    /// <param name="mentioned">Somebody else wrote "@you" in it.</param>
    /// <param name="mentionDefault">The chime when <c>con_chatsound_mention_file</c> names none.</param>
    /// <param name="exists">Whether the game data has a sample. Without a team sound, team chat plays the normal one.</param>
    /// <returns>The one sample to play, relative to <c>sound/</c>, or null for silence.</returns>
    public static string? Pick(ICvarService? session, ICvarService? player, string line, bool mentioned, string mentionDefault, Func<string, bool> exists)
    {
        if (Off(session, "con_chatsound") || Off(player, "con_chatsound")) return null;

        int mask = session is not null && session.Has("con_chatsound_team_mask")
            ? (int)session.GetFloat("con_chatsound_team_mask")
            : player is not null && player.Has("con_chatsound_team_mask")
                ? (int)player.GetFloat("con_chatsound_team_mask")
                : ChatFormatting.DefaultTeamMaskChar;
        ParsedChatMessage parsed = ChatFormatting.ParseMessage(line, mask);
        if (!parsed.PlaySound) return null;

        if (mentioned && !Off(player, "con_chatsound_mention"))   // instead of the beep, not on top of it
            return Bare(player?.GetString("con_chatsound_mention_file")) is { Length: > 0 } chime ? chime : Bare(mentionDefault);
        if (parsed.IsTeamChat && File("con_chatsound_team_file", "misc/talk2.wav") is { Length: > 0 } team && exists(team))
            return team;
        return File("con_chatsound_file", "misc/talk.wav") is { Length: > 0 } talk ? talk : null;   // "" is silence

        string File(string cvar, string fallback) => Bare(
            session is not null && session.Has(cvar) ? session.GetString(cvar)
            : player is not null && player.Has(cvar) ? player.GetString(cvar) : fallback);
    }

    private static bool Off(ICvarService? cvars, string name) => cvars is not null && cvars.Has(name) && cvars.GetFloat(name) == 0;

    private static string Bare(string? sample)
    {
        string name = sample?.Trim() ?? "";
        return name.StartsWith("sound/", StringComparison.OrdinalIgnoreCase) ? name["sound/".Length..] : name;
    }
}
