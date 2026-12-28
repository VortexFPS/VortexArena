using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Godot;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>The player's screenshots, newest first, as a wall of pictures. One opens to fill the page.</summary>
public sealed partial class ScreenshotsPage : VxPage
{
    private const int Columns = 5;
    private const float Gap = 14f, CaptionH = 43f;
    private sealed record Shot_(string Path, DateTime Taken, long Bytes);

    public override string Shot => "media";
    public override bool ShowsFirst => true;

    private List<Shot_> _shots = new();
    private readonly List<VxItem> _tiles = new();
    private readonly Dictionary<string, Texture2D?> _small = new();      // null while it is being read
    private ScrollContainer? _scroll;
    private Label? _count;
    private int _at;
    private int _reading;

    // The picture that is open, if any.
    private VxItem? _view;
    private Texture2D? _full;
    private string _fullOf = "";

    private static string Folder => Path.GetDirectoryName(UserPaths.Resolve("screenshots/x"))!;

    protected override void Build()
    {
        CloseView();
        Read();
        _tiles.Clear();
        _scroll = null;
        if (_shots.Count == 0)
        {
            string key = QcKeyBinder.KeysFor("screenshot").FirstOrDefault() ?? "";
            string how = key.Length > 0 ? string.Format(Localization.Tr("Press {0} in a match to take one."), key.ToUpperInvariant())
                : Localization.Tr("Choose a key for screenshots under Settings, Controls.");
            AddChild(new VxPanel(gap: 10f).At(48f, Top + 36f, null, null, w: 620f).With(p =>
            {
                p.Body.AddChild(Vx.T("No screenshots yet", Vx.Face.Display, 27f));
                p.Body.AddChild(Vx.Data(how, Vx.Face.Body, 19f, Vx.ChipText, wrap: true));
            }));
            return;
        }
        float w = (Wide - 96f - 14f - (Columns - 1) * Gap) / Columns, h = Mathf.Round(w * 0.5625f) + CaptionH;
        var grid = new GridContainer { Columns = Columns, MouseFilter = MouseFilterEnum.Ignore };
        grid.AddThemeConstantOverride("h_separation", Vx.P(Gap));
        grid.AddThemeConstantOverride("v_separation", Vx.P(Gap));
        for (int i = 0; i < _shots.Count; i++)
        {
            int at = i;
            var t = new VxItem(w, h, x => PaintTile(x, at)) { Selected = i == _at };
            t.OnPress = t.OnFocus = () => Pick(at);
            t.OnDouble = () => Open(at);
            _tiles.Add(t);
            grid.AddChild(t);
        }
        _scroll = Vx.Scroll(Vx.Pad(grid, 0f, 24f, 0f, 24f));
        Area(Vx.Pad(_scroll, 48f, 0f, 42f, 0f), 0f, Top, 0f, Bottom, fill: Vx.A(Vx.Ink, 0.55f));
        First = _tiles[Mathf.Clamp(_at, 0, _tiles.Count - 1)];
    }

    private void Read()
    {
        try
        {
            _shots = new DirectoryInfo(Folder).EnumerateFiles("*", SearchOption.AllDirectories)
                .Where(f => f.Extension.ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".tga")
                .Select(f => new Shot_(f.FullName, TakenAt(f), f.Length)).OrderByDescending(s => s.Taken).ThenByDescending(s => s.Path).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _shots = new(); }
        _at = Mathf.Clamp(_at, 0, Math.Max(0, _shots.Count - 1));
    }

    /// <summary>The game writes the moment into the name (xonotic20261222214503-00.jpg), which survives copying.</summary>
    private static DateTime TakenAt(FileInfo f)
    {
        Match m = Regex.Match(f.Name, @"(20\d{12})");
        return m.Success && DateTime.TryParseExact(m.Value, "yyyyMMddHHmmss", null, System.Globalization.DateTimeStyles.None, out DateTime t) ? t : f.LastWriteTime;
    }

    private static string When(DateTime t)
    {
        int days = (DateTime.Today - t.Date).Days;
        string day = days == 0 ? Localization.Tr("Today") : days == 1 ? Localization.Tr("Yesterday")
            : t.ToString(t.Year == DateTime.Today.Year ? "MMMM d" : "MMMM d, yyyy", System.Globalization.CultureInfo.InvariantCulture);
        return day;
    }

    private static string Clock(DateTime t) => t.ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture);

    public override void Enter()
    {
        List<string> had = _shots.Select(s => s.Path).ToList();
        Read();
        if (!had.SequenceEqual(_shots.Select(s => s.Path))) { Rebuild(); Host.RefreshBar(); }
    }

    public override void Leave() => CloseView();

    private void Pick(int i)
    {
        _at = i;
        for (int k = 0; k < _tiles.Count; k++) _tiles[k].Selected = k == i;
        First = _tiles[i];
    }

    // ---------------------------------------------------------------------------------------------- pictures

    /// <summary>Only the tiles on screen ask for their picture, and two at a time are read and shrunk in the background.</summary>
    public override void Tick(double delta)
    {
        if (_scroll is null || _reading >= 2) return;
        Rect2 seen = _scroll.GetGlobalRect().Grow(Vx.F(200));
        for (int i = 0; i < _tiles.Count && _reading < 2; i++)
            if (!_small.ContainsKey(_shots[i].Path) && seen.Intersects(_tiles[i].GetGlobalRect())) Shrink(_shots[i].Path, (int)_tiles[i].Size.X);
    }

    private async void Shrink(string path, int width)
    {
        _reading++;
        _small[path] = null;
        Image? img = await Task.Run(() => LoadImage(path, width));
        _reading--;
        if (!IsInstanceValid(this) || img is null) return;
        _small[path] = ImageTexture.CreateFromImage(img);
        foreach (VxItem t in _tiles) t.QueueRedraw();
    }

    private static Image? LoadImage(string path, int width)
    {
        var img = new Image();
        if (img.Load(path) != Error.Ok || img.GetWidth() < 1) return null;
        if (width > 0 && img.GetWidth() > width)
        {
            img.Resize(width, Math.Max(1, img.GetHeight() * width / img.GetWidth()), Image.Interpolation.Trilinear);
            if (img.HasMipmaps()) img.ClearMipmaps();
        }
        return img;
    }

    private void PaintTile(VxItem x, int i)
    {
        if (i >= _shots.Count) return;
        float cap = Vx.F(CaptionH), top = x.Size.Y - cap, cy = top + cap * 0.5f;
        var pic = new Rect2(0f, 0f, x.Size.X, top);
        x.DrawRect(pic, new Color("10151c"));
        if (_small.GetValueOrDefault(_shots[i].Path) is { } tex) x.Cover(tex, pic, x.Hot || x.Selected ? Colors.White : new Color(0.88f, 0.88f, 0.88f));
        var strip = new Rect2(0f, top, x.Size.X, cap);
        if (x.Selected)
        {
            x.PickedBack(strip);
            Vx.Outline(x, new Rect2(0f, 0f, x.Size.X, top + 1f), Vx.Blue, Vx.L(2));
        }
        else
        {
            Vx.Cut(x.GetCanvasItem(), strip, x.Hot ? new Color("2b333e") : new Color("1b212a"), Vx.F(12));
        }
        x.Put(Vx.F(14), cy, When(_shots[i].Taken), Vx.Face.Semi, 19f);
        x.Put(0f, cy, Clock(_shots[i].Taken), Vx.Face.Medium, 18f, x.Dim, x.Size.X - Vx.F(20), 1);
    }

    // --------------------------------------------------------------------------------------------- one picture

    private void Open(int i)
    {
        if (i < 0 || i >= _shots.Count) return;
        Pick(i);
        if (_view is null)
        {
            _view = new VxItem(0f, 0f, PaintView) { Frameless = true }.At(0f, Top, 0f, Bottom);
            _view.OnPress = CloseView;
            AddChild(_view);
        }
        _view.GrabFocus();
        Show(_shots[i].Path);
        Host.RefreshHints();
    }

    private async void Show(string path)
    {
        _fullOf = path;
        _view?.QueueRedraw();
        Image? img = await Task.Run(() => LoadImage(path, 0));
        if (!IsInstanceValid(this) || _fullOf != path || _view is null) return;
        _full = img is null ? null : ImageTexture.CreateFromImage(img);
        _view.QueueRedraw();
    }

    private void PaintView(VxItem x)
    {
        x.DrawRect(x.Box, new Color("05070a"));
        Texture2D? tex = _full ?? _small.GetValueOrDefault(_fullOf);
        float cap = Vx.F(52);
        if (tex is not null)
        {
            Vector2 room = x.Size - new Vector2(0f, cap), size = tex.GetSize();
            size *= Mathf.Min(room.X / size.X, room.Y / size.Y);
            x.DrawTextureRect(tex, new Rect2(((room - size) * 0.5f).Round(), size.Round()), false);
        }
        if (_at >= _shots.Count) return;
        Shot_ s = _shots[_at];
        float cy = x.Size.Y - cap * 0.5f;
        float w = x.Put(Vx.F(48), cy, $"{When(s.Taken)}, {Clock(s.Taken)}", Vx.Face.Bold, 21f, Vx.Frost);
        x.Put(Vx.F(48 + 20) + w, cy, Path.GetFileName(s.Path), Vx.Face.Medium, 19f, Vx.Muted);
        x.Put(0f, cy, $"{_at + 1} / {_shots.Count}", Vx.Face.Semi, 20f, Vx.Muted, x.Size.X - Vx.F(48), 1);
    }

    private void CloseView()
    {
        if (_view is null) return;
        if (IsInstanceValid(_view)) _view.QueueFree();
        (_view, _full, _fullOf) = (null, null, "");
        if (Vx.KeyNav && First is { } f && IsInstanceValid(f) && f.IsInsideTree()) f.GrabFocus();
        Host?.RefreshHints();
    }

    public override void _Input(InputEvent e)
    {
        if (_view is null || Host is null || !Host.Listening(this)) return;
        int by = VxKey.Is(e, VxKey.Left, true) ? -1 : VxKey.Is(e, VxKey.Right, true) ? 1 : 0;
        if (by == 0 && !VxKey.Is(e, VxKey.Up) && !VxKey.Is(e, VxKey.Down)) return;
        GetViewport().SetInputAsHandled();
        if (by == 0) return;
        _full = null;
        Open(Mathf.PosMod(_at + by, _shots.Count));
    }

    public override bool Back()
    {
        if (_view is null) return false;
        CloseView();
        return true;
    }

    // -------------------------------------------------------------------------------------------------- keys

    protected override bool Shortcut(Key key)
    {
        if (key == Key.O) { OS.ShellOpen(Folder); return true; }
        if (key != Key.Delete || _at >= _shots.Count) return false;
        Shot_ s = _shots[_at];
        Host.Ask("Delete this screenshot?", string.Format(Localization.Tr("{0}, {1}. It goes to the recycle bin."), When(s.Taken), Clock(s.Taken)), ("Delete", () => Delete(s)), ("Keep it", () => { }));
        return true;
    }

    private void Delete(Shot_ s)
    {
        if (OS.MoveToTrash(s.Path) != Error.Ok)
        {
            Host.Ask("It could not be deleted", s.Path, ("OK", () => { }));
            return;
        }
        Rebuild();
        Host.RefreshBar();
        Host.RefreshHints();
    }

    public override Control BarTools() => _count = Vx.Data(Localization.Tr("Newest first"), Vx.Face.Semi, 20f, Vx.Muted);

    public override IReadOnlyList<(string Key, string Text)> Hints() => _shots.Count == 0
        ? new[] { ("O", "Open folder"), ("Esc", "Home") }
        : _view is not null ? new[] { ("Left", "Previous"), ("Right", "Next"), ("O", "Open folder"), ("Del", "Delete"), ("Esc", "Close") }
        : new[] { ("Enter", "View"), ("O", "Open folder"), ("Del", "Delete"), ("Esc", "Home") };

    public override string Status()
    {
        if (_shots.Count == 0) return "";
        long bytes = _shots.Sum(s => s.Bytes);
        return $"{_shots.Count} {Localization.Tr(_shots.Count == 1 ? "screenshot" : "screenshots")}, {Math.Max(1, bytes >> 20)} MB";
    }
}
