using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Net.Replay;

namespace VortexArena.Game.Hud;

/// <summary>
/// The replay bar's match events (the 2026-12-21 round): an icon per frag, death, flag event, mega pickup… on a few
/// rows above the seek bar, each with a thin line down to its instant on the slider (owner decision: icons above the
/// bar, lines to them, so the bar itself stays uncluttered). Which events show, and in what colour, is
/// <see cref="ReplayEventFilter"/>'s call; where the icons go is <see cref="ReplayEventStripLayout"/>'s. Both are pure,
/// so this node only gathers inputs, notices when they change, and draws.
///
/// <para>With the cursor free (Tab held in a replay), hovering an icon says what it is ("0:42 Lion fragged Toxic
/// (Vortex)"; a merged icon lists its events) and clicking it seeks to three seconds before it.</para>
///
/// <para>Cost: nothing per frame beyond comparing a few versions and numbers. The filter and the layout run only when
/// the events, the filter, the perspective, the slider's span (by a pixel) or the strip's width change, and the draw
/// only then or when the hover moves.</para>
/// </summary>
public partial class ReplayEventStrip : Control
{
    public const float IconSize = 16f;
    public const float LaneGap = 2f;
    public const int Lanes = 3;

    /// <summary>Seconds before an event a click lands, so the moment is seen arriving.</summary>
    public const double ClickLeadSeconds = 3.0;

    private readonly ReplayEventStripLayout _layout = new() { Lanes = Lanes, IconSize = IconSize, Gap = LaneGap };
    private readonly List<float> _xs = new();
    private readonly List<int> _shown = new();                 // index into the source list, per laid-out event
    private readonly List<ReplayEventVerdict> _verdicts = new();
    private IReplayMatchEvents? _source;
    private ReplayEventFilter? _filter;
    private int _sourceVersion = -1, _filterVersion = -1;
    private double _lo, _hi;
    private float _inset, _width = -1f, _lineDrop;
    private int _hover = -1;
    private readonly Dictionary<string, Texture2D?> _icons = new();

    /// <summary>Player name and team for a replay id (the scoreboard's rows); null when unknown.</summary>
    public Func<int, (string Name, int Team)?>? PlayerInfo { get; set; }

    /// <summary>Seek to a timeline second (the host runs <c>demo_seek</c>, so a relay viewer seeks on the relay).</summary>
    public Action<double>? Seek { get; set; }

    /// <summary>Follow a player (replay id): a click on another player's own event (a pickup, a join) moves the camera
    /// to them, so the jump shows it happen. Global events and free flight leave the camera alone.</summary>
    public Action<int>? Follow { get; set; }

    /// <summary>True while the cursor is free over the replay (Tab held): hover and click work only then.</summary>
    public Func<bool>? Pointing { get; set; }

    /// <summary>Visible events laid out last time (tests and the perf probe).</summary>
    public int ShownCount => _shown.Count;

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Pass;
        MouseExited += () => SetHover(-1);
    }

    /// <summary>Height the strip needs above the bar.</summary>
    public static float StripHeight => Lanes * (IconSize + LaneGap) + LaneGap;

    /// <summary>
    /// Called each frame by the bar with the current inputs. <paramref name="lineDrop"/> is how far below the strip's
    /// bottom edge the slider's centre line is (the leader lines reach down to it).
    /// </summary>
    public void Refresh(IReplayMatchEvents? source, ReplayEventFilter filter, double lo, double hi, float inset, float lineDrop)
    {
        float pixel = (float)((hi - lo) / Math.Max(1f, Size.X));
        bool changed = !ReferenceEquals(source, _source) || !ReferenceEquals(filter, _filter)
                       || (source?.MatchEventsVersion ?? -1) != _sourceVersion || filter.Version != _filterVersion
                       || Math.Abs(lo - _lo) > pixel || Math.Abs(hi - _hi) > pixel
                       || inset != _inset || Size.X != _width || lineDrop != _lineDrop;
        if (!changed)
            return;
        _source = source;
        _filter = filter;
        _sourceVersion = source?.MatchEventsVersion ?? -1;
        _filterVersion = filter.Version;
        _lo = lo;
        _hi = hi;
        _inset = inset;
        _width = Size.X;
        _lineDrop = lineDrop;
        Relayout();
        QueueRedraw();
    }

    private void Relayout()
    {
        _xs.Clear();
        _shown.Clear();
        _verdicts.Clear();
        _hover = -1;
        if (_source is null || _filter is null || !(_hi > _lo))
        {
            _layout.Layout(_xs, Size.X);
            return;
        }
        IReadOnlyList<ReplayMatchEvent> events = _source.MatchEvents;
        float span = Math.Max(0f, Size.X - 2f * _inset);
        for (int i = 0; i < events.Count; i++)
        {
            ReplayMatchEvent e = events[i];
            if (e.Seconds < _lo || e.Seconds > _hi)
                continue;
            ReplayEventVerdict v = _filter.Judge(e);
            if (!v.Visible || ReplayEventFilter.IsShadowedFrag(events, i))
                continue;
            _shown.Add(i);
            _verdicts.Add(v);
            _xs.Add(_inset + (float)((e.Seconds - _lo) / (_hi - _lo) * span));
        }
        _layout.Layout(_xs, Size.X);
    }

    public override void _GuiInput(InputEvent @event)
    {
        if (Pointing?.Invoke() != true)
        {
            SetHover(-1);
            return;
        }
        switch (@event)
        {
            case InputEventMouseMotion m:
                SetHover(IconAt(m.Position));
                break;
            case InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left } b:
                int icon = IconAt(b.Position);
                if (icon >= 0 && _source is not null)
                {
                    ReplayMatchEvent first = _source.MatchEvents[_shown[_layout.Icons[icon].First]];
                    Seek?.Invoke(Math.Max(0.0, first.Seconds - ClickLeadSeconds));
                    int followed = _filter?.Followed ?? 0;
                    // Only for another player's own action (a pickup, a join): a global event (a flag taken) keeps the
                    // camera where it is (owner, 2026-12-21).
                    if (followed > 0 && ReplayEventFilter.IsPerPlayer(first.Kind)
                        && first.Actor != followed && first.Other != followed
                        && (first.Actor > 0 ? first.Actor : first.Other) is > 0 and var who)
                        Follow?.Invoke(who);
                    AcceptEvent();
                }
                break;
        }
    }

    private int IconAt(Vector2 p)
    {
        // Lane 0 sits at the bottom of the strip, nearest the slider.
        int lane = (int)((Size.Y - p.Y) / (IconSize + LaneGap));
        return lane is < 0 or >= Lanes ? -1 : _layout.HitTest(p.X, lane);
    }

    private void SetHover(int icon)
    {
        if (icon == _hover)
            return;
        _hover = icon;
        QueueRedraw();
    }

    private float LaneTop(int lane) => Size.Y - (lane + 1) * (IconSize + LaneGap);

    public override void _Draw()
    {
        if (_source is null || _shown.Count == 0)
            return;
        IReadOnlyList<ReplayMatchEvent> events = _source.MatchEvents;
        IReadOnlyList<ReplayEventIcon> icons = _layout.Icons;
        float bottom = Size.Y + _lineDrop;

        // Lines first, under every icon: one straight drop per icon (it sits exactly above its first moment). A merged
        // icon also brackets, along the bar, the span of the moments it stands for, with a short tick at each.
        for (int k = 0; k < icons.Count; k++)
        {
            ReplayEventIcon icon = icons[k];
            Color c = LookColor(_verdicts[icon.First], 0.55f);
            float top = LaneTop(icon.Lane) + IconSize;
            DrawLine(new Vector2(icon.X, top), new Vector2(icon.X, bottom), c, 1f);
            if (icon.Count > 1 && icon.MaxX - icon.MinX >= 1f)
                DrawLine(new Vector2(icon.MinX, bottom - 0.5f), new Vector2(icon.MaxX, bottom - 0.5f), c, 1f);
        }
        for (int i = 0; i < _shown.Count; i++)
        {
            ReplayEventIcon icon = icons[_layout.IconOf(i)];
            if (icon.Count > 1)
                DrawLine(new Vector2(_xs[i], bottom - 4f), new Vector2(_xs[i], bottom), LookColor(_verdicts[i], 0.55f), 1f);
        }

        for (int k = 0; k < icons.Count; k++)
        {
            ReplayEventIcon icon = icons[k];
            int idx = icon.First;
            ReplayMatchEvent e = events[_shown[idx]];
            var rect = new Rect2(icon.X - IconSize * 0.5f, LaneTop(icon.Lane), IconSize, IconSize);
            bool hot = k == _hover;
            DrawRect(rect.Grow(1f), new Color(0f, 0f, 0f, hot ? 0.85f : 0.55f));
            Color tint = LookColor(_verdicts[idx], 1f);
            if (Icon(e) is { } tex)
                DrawTextureRect(tex, rect, false, IconTint(e, _verdicts[idx], tint));
            else
                DrawRect(rect.Grow(-3f), tint);
            // A coloured underline says whose it is at a glance (team, death red, enemy item amber).
            DrawRect(new Rect2(rect.Position.X, rect.End.Y - 2f, rect.Size.X, 2f), tint);
            if (hot)
                DrawRect(rect.Grow(1.5f), new Color(1f, 1f, 1f, 0.9f), filled: false, width: 1f);
            if (e.Kind is MatchEventKind.PlayerJoin or MatchEventKind.PlayerLeave)
            {
                // One art for both: a + (joined, green) or − (left, red) on the lower-left corner tells them apart.
                bool join = e.Kind == MatchEventKind.PlayerJoin;
                var mark = new Rect2(rect.Position.X - 1f, rect.End.Y - 8f, 8f, 8f);
                DrawRect(mark, join ? new Color(0.15f, 0.7f, 0.25f) : new Color(0.85f, 0.2f, 0.2f));
                DrawRect(new Rect2(mark.Position.X + 1.5f, mark.Position.Y + 3.25f, 5f, 1.5f), Colors.White);
                if (join)
                    DrawRect(new Rect2(mark.Position.X + 3.25f, mark.Position.Y + 1.5f, 1.5f, 5f), Colors.White);
            }
            if (icon.Count > 1)
            {
                Font font = ThemeDB.FallbackFont;
                string n = icon.Count > 99 ? "99+" : icon.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
                DrawString(font, new Vector2(rect.End.X - 2f, rect.Position.Y + 9f), n, HorizontalAlignment.Left, -1, 10,
                    new Color(1f, 1f, 0.6f));
            }
        }

        if (_hover >= 0 && _hover < icons.Count)
            DrawHover(icons[_hover], events);
    }

    private void DrawHover(in ReplayEventIcon icon, IReadOnlyList<ReplayMatchEvent> events)
    {
        const int MaxLines = 8;
        var lines = new List<(string Text, Color Color)>();
        int hoverIcon = _hover;
        for (int i = 0; i < _shown.Count && lines.Count < MaxLines; i++)
            if (_layout.IconOf(i) == hoverIcon)
                lines.Add((ReplayEventText.HoverLine(events[_shown[i]], NameOf, WeaponName), LookColor(_verdicts[i], 1f)));
        if (icon.Count > lines.Count)
            lines.Add(($"… and {icon.Count - lines.Count} more", new Color(0.8f, 0.8f, 0.8f)));
        Font font = ThemeDB.FallbackFont;
        const int fs = 13;
        float w = 0f;
        foreach ((string text, _) in lines)
            w = Math.Max(w, font.GetStringSize(text, HorizontalAlignment.Left, -1, fs).X);
        float h = lines.Count * (fs + 3) + 8;
        float x = Math.Clamp(icon.X - w * 0.5f - 6f, 0f, Math.Max(0f, Size.X - w - 12f));
        float y = LaneTop(Lanes - 1) - h - 4f;
        DrawRect(new Rect2(x, y, w + 12f, h), new Color(0.05f, 0.05f, 0.07f, 0.92f));
        DrawRect(new Rect2(x, y, w + 12f, h), new Color(1f, 1f, 1f, 0.25f), filled: false, width: 1f);
        float ty = y + 4f + fs;
        foreach ((string text, Color color) in lines)
        {
            DrawString(font, new Vector2(x + 6f, ty), text, HorizontalAlignment.Left, -1, fs, color.Lightened(0.35f));
            ty += fs + 3;
        }
    }

    private string NameOf(int id) => PlayerInfo?.Invoke(id)?.Name is { Length: > 0 } n ? n : $"#{id}";

    private static string WeaponName(string netName)
        => Registry<Weapon>.ByName(netName) is { DisplayName.Length: > 0 } w ? w.DisplayName : netName;

    private Texture2D? Icon(in ReplayMatchEvent e)
    {
        string name = ReplayEventText.IconName(e);
        if (_icons.TryGetValue(name, out Texture2D? cached))
            return cached;
        Texture2D? tex;
        if (name.StartsWith("weapon:", StringComparison.Ordinal))
            tex = Registry<Weapon>.ByName(name["weapon:".Length..]) is { } w ? WeaponHud.Icon(w) : null;
        else
            tex = TextureCache.GetFirst($"gfx/hud/{HudSkin.SkinName}/{name}", $"gfx/hud/default/{name}");
        _icons[name] = tex;
        return tex;
    }

    /// <summary>Team-coloured art (flags, keys, team kills) keeps its own colours; white art (weapons, items) is tinted
    /// only for a death, so the strip reads at a glance without turning every icon one colour.</summary>
    private static Color IconTint(in ReplayMatchEvent e, ReplayEventVerdict v, Color look)
        => v.Look == ReplayEventLook.Death && e.Kind is MatchEventKind.Frag or MatchEventKind.CarrierKill
            ? new Color(1f, 0.55f, 0.55f)
            : Colors.White;

    /// <summary>The colour that says whose an event is.</summary>
    public static Color LookColor(ReplayEventVerdict v, float alpha) => v.Look switch
    {
        ReplayEventLook.Death => new Color(1f, 0.25f, 0.2f, alpha),
        ReplayEventLook.EnemyItem => new Color(1f, 0.6f, 0.1f, alpha),
        ReplayEventLook.Team => TeamColor(v.Team, alpha),
        ReplayEventLook.Normal => v.Team != 0 ? TeamColor(v.Team, alpha) : new Color(0.9f, 0.9f, 0.9f, alpha),
        _ => new Color(1f, 1f, 1f, alpha),
    };

    public static Color TeamColor(int team, float alpha) => team switch
    {
        Teams.Red => new Color(1f, 0.3f, 0.3f, alpha),
        Teams.Blue => new Color(0.35f, 0.55f, 1f, alpha),
        Teams.Yellow => new Color(1f, 0.9f, 0.3f, alpha),
        Teams.Pink => new Color(1f, 0.4f, 1f, alpha),
        _ => new Color(0.85f, 0.85f, 0.85f, alpha),
    };
}
