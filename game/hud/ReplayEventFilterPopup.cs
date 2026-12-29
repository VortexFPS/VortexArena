using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Net.Replay;

namespace VortexArena.Game.Hud;

/// <summary>
/// The replay bar's event filter list (the 2026-12-21 round): a checkbox per kind of event this replay holds, and one
/// per player. The kinds are saved (<c>cl_replay_events_hide</c>, through <see cref="SetKindShown"/>); the players
/// last for the session (<see cref="ReplayEventFilter"/>). With no player ticked the strip shows the followed player's
/// events, or everyone's in free flight; ticking players narrows it to them, in free flight too.
/// Rebuilt each time it opens, so it lists exactly the kinds and players of what is playing.
/// </summary>
public partial class ReplayEventFilterPopup : PopupPanel
{
    public ReplayEventFilter? Filter { get; set; }
    public Func<MatchEventKind, bool>? KindShown { get; set; }
    public Action<MatchEventKind, bool>? SetKindShown { get; set; }

    /// <summary>Enemies' pickups beside the watched player's events (off by default; mostly for duels).</summary>
    public Func<bool>? Others { get; set; }
    public Action<bool>? SetOthers { get; set; }

    /// <summary>Global events (flags, points, rounds) the watched player is not part of (off by default).</summary>
    public Func<bool>? Global { get; set; }
    public Action<bool>? SetGlobal { get; set; }

    /// <summary>The players to offer: replay id, name, team.</summary>
    public Func<IEnumerable<(int Id, string Name, int Team)>>? Players { get; set; }

    private VBoxContainer _box = null!;

    public override void _Ready()
    {
        // A solid panel: the list sits over the moving game, which a see-through one makes hard to read.
        AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.06f, 0.07f, 0.09f, 0.94f),
            BorderColor = new Color(1f, 1f, 1f, 0.18f),
            BorderWidthTop = 1, BorderWidthBottom = 1, BorderWidthLeft = 1, BorderWidthRight = 1,
            CornerRadiusTopLeft = 4, CornerRadiusTopRight = 4, CornerRadiusBottomLeft = 4, CornerRadiusBottomRight = 4,
            ContentMarginLeft = 10, ContentMarginRight = 10, ContentMarginTop = 6, ContentMarginBottom = 6,
        });
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(300, 0), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        AddChild(scroll);
        _box = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        scroll.AddChild(_box);
    }

    /// <summary>Fill the list for <paramref name="events"/> and show it above <paramref name="anchor"/> (screen rect).</summary>
    public void Open(IReadOnlyList<ReplayMatchEvent> events, Rect2 anchor)
    {
        foreach (Node child in _box.GetChildren())
        {
            _box.RemoveChild(child);
            child.QueueFree();
        }

        _box.AddChild(Heading("Show events"));
        var present = new SortedSet<MatchEventKind>();
        foreach (ReplayMatchEvent e in events)
            present.Add(e.Kind);
        if (present.Count == 0)
            _box.AddChild(new Label { Text = "(this replay recorded no match events)" });
        foreach (MatchEventKind kind in present)
        {
            MatchEventKind k = kind;
            var cb = Check(ReplayEventText.KindName(k), KindShown?.Invoke(k) ?? true);
            cb.Toggled += on => SetKindShown?.Invoke(k, on);
            _box.AddChild(cb);
        }

        if (present.Contains(MatchEventKind.Item) || present.Contains(MatchEventKind.PlayerJoin)
            || present.Contains(MatchEventKind.PlayerLeave))
        {
            var enemy = Check("Also other players' pickups, joins, leaves", Others?.Invoke() ?? false);
            enemy.TooltipText = "While following a player: also show opponents' megas and powerups (orange) and anyone joining or leaving. Mostly for duels.";
            enemy.Toggled += on => SetOthers?.Invoke(on);
            _box.AddChild(enemy);
        }
        foreach (MatchEventKind k in present)
        {
            if (ReplayEventFilter.IsPerPlayer(k))
                continue;
            var global = Check("Also flag, objective and round events of others", Global?.Invoke() ?? false);
            global.TooltipText = "While following a player: also show flag / key / ball, point and round events they are not part of";
            global.Toggled += on => SetGlobal?.Invoke(on);
            _box.AddChild(global);
            break;
        }

        _box.AddChild(new HSeparator());
        _box.AddChild(Heading("Players"));
        var everyone = Check("Followed player, or everyone in free flight", Filter?.Players.Count == 0);
        _box.AddChild(everyone);
        var playerBoxes = new List<CheckBox>();
        everyone.Toggled += on =>
        {
            if (!on)
            {
                // It is the default, not a choice: unticking it alone means nothing; tick a player instead.
                everyone.SetPressedNoSignal(Filter?.Players.Count == 0);
                return;
            }
            Filter?.ClearPlayers();
            foreach (CheckBox b in playerBoxes)
                b.SetPressedNoSignal(false);
        };
        if (Players?.Invoke() is { } players)
        {
            foreach ((int id, string name, int team) in players)
            {
                int pid = id;
                var cb = Check(name, Filter is { } f && ContainsPlayer(f, pid));
                cb.AddThemeColorOverride("font_color", ReplayEventStrip.TeamColor(team, 1f).Lightened(0.2f));
                cb.Toggled += _ =>
                {
                    Filter?.TogglePlayer(pid);
                    everyone.SetPressedNoSignal(Filter?.Players.Count == 0);
                };
                playerBoxes.Add(cb);
                _box.AddChild(cb);
            }
        }

        // Measured, not guessed: row height follows the HUD's font scale. As tall as the list, up to the space above the
        // bar (then it scrolls); right-aligned to the button, kept on screen.
        Vector2 content = _box.GetCombinedMinimumSize();
        float room = Math.Max(120f, anchor.Position.Y - 12f);
        Vector2 size = new(Math.Max(320f, content.X + 40f), Math.Min(room, content.Y + 16f));
        float x = Math.Clamp(anchor.End.X - size.X, 4f, Math.Max(4f, GetTree().Root.Size.X - size.X - 4f));
        var pos = new Vector2I((int)x, (int)(anchor.Position.Y - size.Y - 6));
        Popup(new Rect2I(pos, new Vector2I((int)size.X, (int)size.Y)));
    }

    private static bool ContainsPlayer(ReplayEventFilter f, int id)
    {
        foreach (int p in f.Players)
            if (p == id)
                return true;
        return false;
    }

    private static Label Heading(string text)
    {
        var l = new Label { Text = text };
        l.AddThemeColorOverride("font_color", new Color(1f, 0.85f, 0.4f));
        return l;
    }

    private static CheckBox Check(string text, bool on)
    {
        var cb = new CheckBox { Text = text, ButtonPressed = on, FocusMode = Control.FocusModeEnum.None };
        cb.AddThemeIconOverride("unchecked", UncheckedIcon); // the HUD theme draws none: an unticked row looked like a label
        return cb;
    }

    private static Texture2D? _unchecked;

    /// <summary>An empty box the size of the ticked one, drawn once.</summary>
    private static Texture2D UncheckedIcon
    {
        get
        {
            if (_unchecked is not null)
                return _unchecked;
            const int n = 16;
            Image img = Image.CreateEmpty(n, n, false, Image.Format.Rgba8);
            img.Fill(new Color(0f, 0f, 0f, 0.35f));
            var edge = new Color(1f, 1f, 1f, 0.7f);
            for (int i = 1; i < n - 1; i++)
            {
                img.SetPixel(i, 1, edge);
                img.SetPixel(i, n - 2, edge);
                img.SetPixel(1, i, edge);
                img.SetPixel(n - 2, i, edge);
            }
            return _unchecked = ImageTexture.CreateFromImage(img);
        }
    }
}
