using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Conductor.Protocol;
using Godot;
using VortexArena.Common.Gameplay;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// Native Vortex overlay for detailed server status, roster, and Terms of Service — replaces the classic
/// <see cref="DialogServerInfo"/> when <see cref="Vx.Enabled"/> is true.
/// </summary>
public static class VxServerInfoOverlay
{
    private readonly record struct ServerInfoData(
        string Name,
        string Address,
        string Type,
        string Map,
        string MapRaw,
        string Mod,
        string Version,
        string Pure,
        string Ping,
        string Players,
        string Bots,
        string FreeSlots,
        string Encrypt,
        string Id,
        string Key,
        string Stats,
        string Region,
        bool PasswordProtected,
        string TosText,
        string? TosUrl,
        string[] Roster,
        IReadOnlyList<ServerPlayer> StructuredRoster);

    /// <summary>Open the native Vortex server details overlay for <paramref name="serverAddress"/>.</summary>
    public static void Open(VortexMenu host, string serverAddress, Action? onClose = null)
    {
        string addr = serverAddress ?? "";
        ServerEntry? entry = addr.Length > 0 ? VxServers.Browser.FindByAddress(addr) : null;
        ServerInfoData data = BuildData(entry, addr);

        float availW = Mathf.Max(780f, host.Window.X / Vx.S - 96f);
        float availH = Mathf.Max(520f, host.Window.Y / Vx.S - 96f);
        float panelW = Mathf.Min(1380f, availW);
        float bodyH = Mathf.Clamp(availH - 250f, 320f, 640f);

        string displayTitle = data.Name.Length > 0 ? data.Name : (data.Address.Length > 0 ? data.Address : Localization.Tr("No server selected"));
        Color titleColor = data.Name.Length > 0 || data.Address.Length > 0 ? Vx.Frost : Vx.Muted;
        var panel = new VxPanel("Server info", data.Address, gap: 14f, fill: Vx.Solid);
        panel.CustomMinimumSize = new Vector2(Vx.F(panelW), 0f);

        // ---- Header: stripped server name, rule chips, and Status / Terms of Service tabs ----
        VBoxContainer headLeft = Vx.Col(6f);
        headLeft.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        headLeft.AddChild(Vx.Data(displayTitle, Vx.Face.Display, 24f, titleColor).Clip());

        List<(string Text, VxPaint.Tone Tone)> chips = entry is not null ? VxServers.Chips(entry).ToList() : new List<(string, VxPaint.Tone)>();
        if (chips.Count > 0)
        {
            var chipStrip = new Control { CustomMinimumSize = new Vector2(0f, Vx.F(28)), MouseFilter = Control.MouseFilterEnum.Ignore };
            chipStrip.Draw += () =>
            {
                float x = 0f;
                foreach ((string text, VxPaint.Tone tone) in chips)
                    x += VxPaint.Chip(chipStrip, x, chipStrip.Size.Y * 0.5f, text, tone, size: 17f) + Vx.F(8);
            };
            headLeft.AddChild(chipStrip);
        }

        Control statusView = BuildStatusView(entry, data, bodyH);
        Control tosView = BuildTosView(data, bodyH);
        tosView.Visible = false;

        var tabs = new VxSegment(new[] { "Status", "Terms of Service" }, 0, i =>
        {
            statusView.Visible = i == 0;
            tosView.Visible = i == 1;
        }, size: 18f, pad: 18f) { SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };

        panel.Body.AddChild(Vx.Row(16f, headLeft, tabs));
        panel.Body.AddChild(statusView);
        panel.Body.AddChild(tosView);

        // ---- Footer actions ----
        Label feedback = Vx.Data("", Vx.Face.Semi, 17f, Vx.Green);
        var copyBtn = new VxButton("Copy address", VxButton.Kind.Plain, 2, () =>
        {
            if (data.Address.Length == 0) return;
            DisplayServer.ClipboardSet(data.Address);
            feedback.Text = Localization.Tr("Address copied");
        }) { Disabled = data.Address.Length == 0 };

        VxButton? favBtn = null;
        if (entry is not null)
        {
            bool fav = entry.Favorite;
            favBtn = new VxButton(fav ? "Unfavorite" : "Favorite", VxButton.Kind.Plain, 2, () =>
            {
                VxServers.Browser.ToggleFavorite(entry.Address);
                fav = !fav;
                favBtn!.Caption = Localization.Tr(fav ? "Unfavorite" : "Favorite");
                feedback.Text = Localization.Tr(fav ? "Added to favorites" : "Removed from favorites");
            });
        }

        var closeBtn = new VxButton("Close", VxButton.Kind.Plain, 2, () => host.CloseOverlay(), 140f);
        var joinBtn = new VxButton("Join!", VxButton.Kind.Primary, 2, () =>
        {
            host.CloseOverlay();
            if (data.Address.Length > 0)
                VxServers.Join(host, data.Address);
        }, 160f) { Disabled = data.Address.Length == 0 };

        panel.Body.AddChild(Vx.Row(10f, copyBtn, favBtn, feedback, Vx.Spring(), closeBtn, joinBtn));

        host.Overlay(panel, data.Address.Length > 0 ? joinBtn : closeBtn, onClose: onClose);
    }

    private static Control BuildStatusView(ServerEntry? entry, ServerInfoData d, float bodyH)
    {
        // Left: structured facts
        VBoxContainer factsCol = Vx.Col(0f);
        void Fact(string label, string value, Color? color = null, string? tooltip = null)
        {
            string lText = Localization.Tr(label);
            string vText = value.Length > 0 ? value : Localization.Tr("N/A");
            Color vCol = color ?? Vx.Frost;
            var row = new Control
            {
                CustomMinimumSize = new Vector2(0f, Vx.F(36)),
                MouseFilter = tooltip is null ? Control.MouseFilterEnum.Ignore : Control.MouseFilterEnum.Pass,
                TooltipText = tooltip is null ? "" : Localization.Tr(tooltip),
            };
            row.Draw += () =>
            {
                float cy = row.Size.Y * 0.5f, lw = Vx.F(165);
                row.DrawRect(new Rect2(0f, row.Size.Y - 1f, row.Size.X, 1f), Vx.Light(0.11f));
                Vx.Text(row, 0f, cy, lText, Vx.Face.Medium, 18f, Vx.Muted, lw);
                Vx.Text(row, lw, cy, vText, Vx.Face.Semi, 18f, vCol, Mathf.Max(0f, row.Size.X - lw), 1);
            };
            factsCol.AddChild(row);
        }

        Fact("Hostname", d.Name);
        Fact("Address", d.Address, Vx.Cyan);
        if (d.Region.Length > 0) Fact("Region", d.Region);
        if (d.PasswordProtected) Fact("Password", Localization.Tr("Required"), Vx.Amber);
        Fact("Gametype", d.Type);
        Fact("Map", d.Map);
        Fact("Mod", d.Mod);
        Fact("Version", d.Version);
        Fact("Settings", d.Pure);
        if (d.Ping.Length > 0) Fact("Ping", d.Ping, entry is not null ? VxServers.PingColor(entry.Ping) : Vx.Frost);
        Fact("Players", d.Players);
        Fact("Bots", d.Bots);
        Fact("Free slots", d.FreeSlots);
        Fact("Encryption", d.Encrypt, Vx.ChipText, "Use the `crypto_aeslevel` cvar to change your preferences");
        Fact("ID", d.Key, Vx.Muted);
        Fact("Key", d.Id, Vx.Muted);
        Fact("Stats", d.Stats);

        var leftPane = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsStretchRatio = 1.05f };
        leftPane.AddThemeStyleboxOverride("panel", new CutBox
        {
            Fill = Vx.Side,
            Edge = Vx.Light(0.10f),
            Corner = 10f,
            Pad = new Vector2(Vx.F(18), Vx.F(12)),
        });
        ScrollContainer leftScroll = Vx.Scroll(factsCol);
        leftScroll.CustomMinimumSize = new Vector2(0f, Vx.F(bodyH));
        leftPane.AddChild(leftScroll);

        // Right: map banner + player roster
        VBoxContainer rightInner = Vx.Col(12f);
        var banner = new Control { CustomMinimumSize = new Vector2(0f, Vx.F(156)), MouseFilter = Control.MouseFilterEnum.Ignore, ClipContents = true };
        Texture2D? mapPic = Vx.MapPicture(d.MapRaw);
        banner.Draw += () =>
        {
            var r = new Rect2(Vector2.Zero, banner.Size);
            VxPaint.Cover(banner, mapPic, r);
            Color clear = new(Vx.Side, 0f), full = new(Vx.Side, 1f);
            float mid = r.Size.Y * 0.45f;
            banner.DrawPolygon(new Vector2[] { new(0f, mid), new(r.End.X, mid), r.End, new(0f, r.End.Y) }, new[] { clear, clear, full, full });
            if (d.Map.Length > 0)
                Vx.Text(banner, Vx.F(14), r.End.Y - Vx.F(22), d.Map, Vx.Face.Display, 21f, Vx.Frost, r.Size.X - Vx.F(28));
        };
        rightInner.AddChild(banner);
        int rosterCount = d.StructuredRoster.Count > 0 ? d.StructuredRoster.Count : d.Roster.Length;
        rightInner.AddChild(VxPanel.Heading("Players", rosterCount.ToString(CultureInfo.InvariantCulture), out _, 18f));

        VBoxContainer rosterCol = Vx.Col(0f);
        if (rosterCount == 0)
        {
            rosterCol.AddChild(Vx.Pad(Vx.T("No player roster reported by this server.", Vx.Face.Body, 18f, Vx.Muted, wrap: true), 0f, 12f, 0f, 0f));
        }
        else if (d.StructuredRoster.Count > 0)
        {
            foreach (ServerPlayer player in d.StructuredRoster)
            {
                string cleanName = MenuColorCodes.Strip(player.Name).Trim();
                if (cleanName.Length == 0) cleanName = player.Name;
                bool isBot = player.Bot == true;
                string pName = isBot ? $"{cleanName} ({Localization.Tr("bot")})" : cleanName;
                string pScore = player.Score.HasValue ? player.Score.Value.ToString(CultureInfo.InvariantCulture) : "";
                Color nameCol = isBot ? Vx.Muted : Vx.Frost;
                var row = new Control { CustomMinimumSize = new Vector2(0f, Vx.F(34)), MouseFilter = Control.MouseFilterEnum.Ignore };
                row.Draw += () =>
                {
                    float cy = row.Size.Y * 0.5f;
                    float scoreW = pScore.Length > 0 ? Vx.Width(pScore, Vx.Face.Semi, 18f) + Vx.F(12f) : 0f;
                    row.DrawRect(new Rect2(0f, row.Size.Y - 1f, row.Size.X, 1f), Vx.Light(0.10f));
                    Vx.Text(row, Vx.F(6), cy, pName, Vx.Face.Semi, 18f, nameCol, Mathf.Max(0f, row.Size.X - Vx.F(12) - scoreW));
                    if (pScore.Length > 0)
                        Vx.Text(row, 0f, cy, pScore, Vx.Face.Semi, 18f, Vx.Muted, row.Size.X - Vx.F(6), 1);
                };
                rosterCol.AddChild(row);
            }
        }
        else
        {
            foreach (string player in d.Roster)
            {
                string pName = player;
                var row = new Control { CustomMinimumSize = new Vector2(0f, Vx.F(34)), MouseFilter = Control.MouseFilterEnum.Ignore };
                row.Draw += () =>
                {
                    row.DrawRect(new Rect2(0f, row.Size.Y - 1f, row.Size.X, 1f), Vx.Light(0.10f));
                    Vx.Text(row, Vx.F(6), row.Size.Y * 0.5f, pName, Vx.Face.Semi, 18f, Vx.Frost, row.Size.X - Vx.F(12));
                };
                rosterCol.AddChild(row);
            }
        }
        ScrollContainer rosterScroll = Vx.Scroll(rosterCol);
        rosterScroll.SizeFlagsVertical = Control.SizeFlags.ExpandFill;
        rightInner.AddChild(rosterScroll);

        var rightPane = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsStretchRatio = 0.95f };
        rightPane.AddThemeStyleboxOverride("panel", new CutBox
        {
            Fill = Vx.Side,
            Edge = Vx.Light(0.10f),
            Corner = 10f,
            Pad = new Vector2(Vx.F(16), Vx.F(14)),
        });
        rightInner.CustomMinimumSize = new Vector2(0f, Vx.F(bodyH));
        rightPane.AddChild(rightInner);

        return Vx.Row(16f, leftPane, rightPane);
    }

    private static Control BuildTosView(ServerInfoData d, float bodyH)
    {
        var pane = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        pane.AddThemeStyleboxOverride("panel", new CutBox
        {
            Fill = Vx.Side,
            Edge = Vx.Light(0.10f),
            Corner = 10f,
            Pad = new Vector2(Vx.F(20), Vx.F(18)),
        });

        VBoxContainer col = Vx.Col(14f);
        col.AddChild(Vx.Data(d.TosText, Vx.Face.Body, 19f, Vx.ChipText, wrap: true));
        if (!string.IsNullOrEmpty(d.TosUrl))
        {
            Label copied = Vx.Data("", Vx.Face.Semi, 17f, Vx.Green);
            col.AddChild(Vx.Data(d.TosUrl, Vx.Face.Semi, 18f, Vx.Cyan, wrap: true));
            col.AddChild(Vx.Row(12f,
                new VxButton("Copy Terms of Service URL", VxButton.Kind.Plain, 3, () =>
                {
                    DisplayServer.ClipboardSet(d.TosUrl);
                    copied.Text = Localization.Tr("URL copied");
                }),
                copied));
        }
        ScrollContainer scroll = Vx.Scroll(col);
        scroll.CustomMinimumSize = new Vector2(0f, Vx.F(bodyH));
        pane.AddChild(scroll);
        return pane;
    }

    private static ServerInfoData BuildData(ServerEntry? e, string address)
    {
        string na = Localization.Tr("N/A");
        string resolvedAddr = e?.Address ?? address;
        if (e is null)
        {
            return new ServerInfoData(
                Name: "",
                Address: resolvedAddr,
                Type: na, Map: na, MapRaw: "", Mod: na, Version: na, Pure: na, Ping: "",
                Players: na, Bots: na, FreeSlots: na,
                Encrypt: EncryptText(), Id: na, Key: na, Stats: Localization.Tr("stats disabled"),
                Region: "", PasswordProtected: false,
                TosText: Localization.Tr("No Terms of Service specified"),
                TosUrl: null,
                Roster: Array.Empty<string>(),
                StructuredRoster: Array.Empty<ServerPlayer>());
        }

        bool pureAvailable = false;
        float pureViolations = -1f, freeslots = -1f, sflags = -1f;
        string modname = "", tosUrl = "";
        bool tosSpecified = false;

        List<(char Key, string Value)> tokens = StatusTokens(e.QcStatus, out string? type, out string? version);
        string typestr = type ?? (e.Gametype.Length > 0 ? e.Gametype : na);
        string versionstr = version ?? (e.Version.Length > 0 ? e.Version : na);
        foreach ((char k, string val) in tokens)
        {
            switch (k)
            {
                case 'P': pureAvailable = true; pureViolations = Stof(val); break;
                case 'S': freeslots = Stof(val); break;
                case 'F': sflags = Stof(val); break;
                case 'M': modname = val; break;
                case 'T': tosSpecified = true; tosUrl = val; break;
            }
        }

        foreach (GameType gt in GameTypes.All)
        {
            if (string.Equals(gt.NetName, typestr, StringComparison.OrdinalIgnoreCase) && gt.DisplayName.Length > 0)
            {
                typestr = Localization.Tr(gt.DisplayName);
                break;
            }
        }

        if (!pureAvailable && e.PureAvailable)
        {
            pureAvailable = true;
            pureViolations = e.Pure ? 0f : 1f;
        }
        if (freeslots < 0f && e.QcFreeSlots >= 0) freeslots = e.QcFreeSlots;
        if (sflags < 0f && e.ServerFlags >= 0) sflags = e.ServerFlags;
        if (modname.Length == 0 && e.ModName.Length > 0) modname = e.ModName;
        if (!tosSpecified && e.TermsOfServiceUrl.Length > 0)
        {
            tosSpecified = true;
            tosUrl = e.TermsOfServiceUrl;
        }

        int numh = e.Humans, maxp = e.MaxPlayers, numb = e.Bots;
        if (freeslots < 0f) freeslots = maxp - numh - numb;

        string mod = modname.Equals("Xonotic", StringComparison.OrdinalIgnoreCase)
                     || modname.Equals("Vortex", StringComparison.OrdinalIgnoreCase)
            ? Localization.CtxTr("MOD^Default")
            : (modname.Length > 0 ? modname : na);
        string pure = !pureAvailable ? na
            : pureViolations == 0f ? Localization.Tr("Official")
            : Localization.Tr("%d modified").Replace("%d", ((int)pureViolations).ToString(CultureInfo.InvariantCulture));

        int flags = (int)sflags;
        string stats = sflags >= 0f && (flags & 4) != 0
            ? (flags & 8) != 0 ? Localization.Tr("custom stats server") : Localization.Tr("stats enabled")
            : Localization.Tr("stats disabled");

        string mapTitle = VxServers.MapTitle(e.Map);
        string mapDisplay = mapTitle.Length > 0 && !mapTitle.Equals(e.Map, StringComparison.OrdinalIgnoreCase)
            ? $"{mapTitle} ({e.Map})"
            : (e.Map.Length > 0 ? e.Map : na);

        string ping = e.Queried ? (e.Ping < 0 ? Localization.Tr("No answer") : $"{e.Ping} ms") : "";

        bool hasTos = tosSpecified && tosUrl.Length > 0 && !string.Equals(tosUrl, "INVALID", StringComparison.OrdinalIgnoreCase);
        string tosText = hasTos
            ? Localization.Tr("This server advertises an external Terms of Service URL (not fetched automatically by this client):")
            : Localization.Tr("No Terms of Service specified");

        string[] roster = MenuColorCodes.Strip(e.PlayerNames)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return new ServerInfoData(
            Name: MenuColorCodes.Strip(e.Name).Trim(),
            Address: resolvedAddr,
            Type: typestr,
            Map: mapDisplay,
            MapRaw: e.Map,
            Mod: mod,
            Version: versionstr,
            Pure: pure,
            Ping: ping,
            Players: string.Format(CultureInfo.InvariantCulture, "{0}/{1}", numh, maxp),
            Bots: numb.ToString(CultureInfo.InvariantCulture),
            FreeSlots: QcFormat.MinDecimals(freeslots),
            Encrypt: EncryptText(),
            Id: na,
            Key: na,
            Stats: stats,
            Region: e.Region,
            PasswordProtected: e.PasswordProtected,
            TosText: tosText,
            TosUrl: hasTos ? tosUrl : null,
            Roster: roster,
            StructuredRoster: e.Roster);
    }

    private static string EncryptText()
        => MenuState.Cvars.GetFloat("crypto_aeslevel") >= 3f
            ? Localization.Tr("N/A (auth library missing, can't connect)")
            : Localization.Tr("N/A (auth library missing)");

    private static List<(char Key, string Value)> StatusTokens(string qcstatus, out string? type, out string? version)
    {
        var list = new List<(char, string)>();
        type = version = null;
        string[] argv = qcstatus.Length > 0 ? qcstatus.Split(':') : Array.Empty<string>();
        if (argv.Length >= 2)
        {
            type = argv[0];
            version = argv[1];
        }
        for (int j = 2; j < argv.Length; ++j)
        {
            if (argv[j].Length == 0) break;
            list.Add((argv[j][0], argv[j][1..]));
        }
        return list;
    }

    private static float Stof(string s)
        => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float f) ? f : 0f;
}
