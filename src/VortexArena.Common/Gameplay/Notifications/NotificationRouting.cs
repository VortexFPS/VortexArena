using System;
using System.Globalization;

namespace VortexArena.Common.Gameplay;

/// <summary>
/// Resolved client-side routing for one <see cref="MsgType.Info"/> notification — mirrors Xonotic's
/// <c>Local_Notification</c> (<c>all.qc:1253-1280</c>), <c>Process_Notif_Line</c> (<c>all.qc:132-148</c>),
/// <c>Local_Notification_HUD_Notify_Push</c> (<c>all.qc:1022-1067</c>), and <c>HUD_Notify_Push</c>
/// (<c>notify.qc:19-55</c>). Kept Godot-free in <c>VortexArena.Common</c> so both <c>HudNotifications</c> and
/// headless unit tests exercise the exact same code.
/// </summary>
public readonly record struct InfoRouteResult(
    bool PrintConsole,
    bool PrintChat,
    bool PushHudNotify,
    string HudIcon,
    string HudAttacker,
    string HudVictim);

/// <summary>
/// Pure client-side <see cref="MsgType.Info"/> notification routing and HUD argument resolution.
/// </summary>
public static class NotificationRouting
{
    /// <summary>Default for <c>notification_allow_chatboxprint</c> (ships as "1" in <c>notifications.cfg</c>).</summary>
    public const int DefaultAllowChatboxPrint = 1;

    /// <summary>
    /// Decide where a decoded <see cref="MsgType.Info"/> notification goes (console, <c>ChatPanel</c>, and/or
    /// <c>NotifyPanel</c>) and resolve its HUD icon + attacker/victim slots from <see cref="Notification.HudArgs"/>
    /// and <see cref="Notification.IconArgs"/>.
    /// </summary>
    /// <param name="notif">The catalog notification descriptor, or null if the wire id did not resolve.</param>
    /// <param name="text">The formatted message text (after any client key-bind substitution).</param>
    /// <param name="strs">Raw string arguments (<c>s1..s4</c>).</param>
    /// <param name="flts">Raw float arguments (<c>f1..f4</c>).</param>
    /// <param name="readCvar">
    /// Optional client cvar lookup returning the raw string value (or null/empty when unset). Consulted for
    /// <see cref="Notification.CvarName"/> (<c>notification_INFO_*</c>) and <c>notification_allow_chatboxprint</c>.
    /// </param>
    public static InfoRouteResult RouteInfo(
        Notification? notif,
        string text,
        string[] strs,
        float[] flts,
        Func<string, string?>? readCvar = null)
    {
        int level = ResolveInfoLevel(notif, readCvar);
        // QC Local_Notification (all.qc:1193): if (!notif.nent_enabled) return;
        if (level <= 0)
            return new InfoRouteResult(false, false, false, "", "", "");

        bool hasText = !string.IsNullOrWhiteSpace(text);
        bool printConsole = hasText;

        int allowChat = ReadIntCvar(readCvar, "notification_allow_chatboxprint", DefaultAllowChatboxPrint);
        // QC Process_Notif_Line (all.qc:134-135): (chat && autocvar_notification_allow_chatboxprint) || == 2
        // where chat = (var_cvar > 1), i.e. N_CHATCON (2).
        bool chatFlag = level > (int)InfoNotifDefault.Console;
        bool printChat = hasText && ((chatFlag && allowChat != 0) || allowChat == 2);

        if (ResolveHudNotify(notif, strs, flts, out string icon, out string attacker, out string victim))
            return new InfoRouteResult(printConsole, printChat, true, icon, attacker, victim);

        return new InfoRouteResult(printConsole, printChat, false, "", "", "");
    }

    /// <summary>
    /// Resolve whether a <see cref="MsgType.Annce"/> notification should play on this client — mirrors QC
    /// <c>Create_Notification_Entity_Annce</c> (<c>all.qc:402</c>) + <c>Local_Notification</c> (<c>all.qc:1193</c>):
    /// <list type="bullet">
    ///   <item><c>0</c> (<see cref="AnnceNotifDefault.Never"/>): disabled.</item>
    ///   <item><c>1</c> (<see cref="AnnceNotifDefault.GentleOff"/>): enabled only when gentle mode
    ///         (<c>cl_gentle</c> or <c>cl_gentle_messages</c>) is off.</item>
    ///   <item><c>2</c> (<see cref="AnnceNotifDefault.Always"/>): always enabled.</item>
    /// </list>
    /// </summary>
    public static bool ShouldPlayAnnouncer(Notification? notif, Func<string, string?>? readCvar = null)
    {
        if (notif is null)
            return true;

        int level = ReadIntCvar(readCvar, notif.CvarName, (int)notif.AnnceDefault);
        if (level <= (int)AnnceNotifDefault.Never)
            return false;
        if (level == (int)AnnceNotifDefault.GentleOff)
        {
            bool gentle = ReadIntCvar(readCvar, "cl_gentle", 0) != 0
                || ReadIntCvar(readCvar, "cl_gentle_messages", 0) != 0;
            if (gentle)
                return false;
        }
        return true;
    }

    /// <summary>
    /// Resolve the effective <c>MSG_INFO</c> display level (0 = disabled, 1 = console, 2 = chat+console) from
    /// the live <c>notification_INFO_*</c> cvar if set, falling back to <see cref="Notification.InfoDefault"/>.
    /// </summary>
    public static int ResolveInfoLevel(Notification? notif, Func<string, string?>? readCvar)
    {
        if (notif is null)
            return (int)InfoNotifDefault.Console;
        return ReadIntCvar(readCvar, notif.CvarName, (int)notif.InfoDefault);
    }

    /// <summary>
    /// Resolve HUD Notify panel fields (icon, attacker, victim) for a <see cref="MsgType.Info"/> notification,
    /// mirroring QC <c>Local_Notification</c> (<c>all.qc:1263-1278</c>), <c>Local_Notification_HUD_Notify_Push</c>
    /// (<c>all.qc:1022-1067</c>), and <c>HUD_Notify_Push</c> (<c>notify.qc:19-55</c>).
    /// Returns false when the notification has no icon or no <see cref="Notification.HudArgs"/> (iconless
    /// <c>MSG_INFO</c> notifications are never pushed to <c>NotifyPanel</c>).
    /// </summary>
    public static bool ResolveHudNotify(
        Notification? notif,
        string[] strs,
        float[] flts,
        out string icon,
        out string attacker,
        out string victim)
    {
        icon = "";
        attacker = "";
        victim = "";

        if (notif is null || string.IsNullOrEmpty(notif.Icon) || string.IsNullOrEmpty(notif.HudArgs))
            return false;

        string resolvedIcon = notif.Icon;
        if (!string.IsNullOrEmpty(notif.IconArgs))
        {
            string[] iconVals = NotifTokens.Resolve(notif.IconArgs, strs, flts, notif.Icon);
            if (iconVals.Length == 0)
                return false;
            for (int i = 0; i < iconVals.Length; i++)
                if (string.IsNullOrEmpty(iconVals[i]))
                    return false;
            resolvedIcon = NotificationSystem.Sprintf(notif.Icon, iconVals);
        }

        if (string.IsNullOrEmpty(resolvedIcon))
            return false;

        // QC Local_Notification_HUD_Notify_Push: evaluate at most NOTIF_MAX_HUDARGS (2) tokens into arg_slot[0..1].
        string[] hudTokens = notif.HudArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string slot0 = hudTokens.Length >= 1 ? NotifTokens.ResolveHudArg(hudTokens[0], strs, flts) : "";
        string slot1 = hudTokens.Length >= 2 ? NotifTokens.ResolveHudArg(hudTokens[1], strs, flts) : "";

        // QC HUD_Notify_Push(icon, slot0, slot1) swap rule (notify.qc:39-51):
        //   if (slot1 != "") { attacker = slot0; victim = slot1; }
        //   else             { attacker = "";    victim = slot0; }
        if (!string.IsNullOrEmpty(slot1))
        {
            attacker = slot0;
            victim = slot1;
        }
        else
        {
            attacker = "";
            victim = slot0;
        }

        if (string.IsNullOrEmpty(victim))
            return false;

        icon = resolvedIcon;
        return true;
    }

    private static int ReadIntCvar(Func<string, string?>? readCvar, string name, int fallback)
    {
        if (readCvar is null)
            return fallback;
        string? raw = readCvar(name);
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;
        return float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
            ? (int)parsed
            : fallback;
    }
}
