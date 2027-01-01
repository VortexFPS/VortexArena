using System.Globalization;
using Godot;
using VortexArena.Formats.Forge;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// Takes a list of pictures in the studio and quits: the roster portraits, and review sheets of a new outfit.
/// Opened with <c>--menu-screen vortex:forge/@shots.txt</c>. Each line of the file is one picture, written as
/// <c>key=value</c> pairs (an underscore stands for a space):
/// <c>out=a.png preset=Meridian yaw=20 tilt=0 y=6 span=78 action=Run frame=4 weapon=nex size=900x1400 back=26384d
/// team=ff3531 exposure=0.9 part.Helmet=relay color.Coat=884422 shape.Wear=50</c>. <c>pose=file</c> also writes down how the joints
/// stand, <c>pack=1</c> saves the character as a player pack and prints where, and <c>glb=file</c> exports it. <c>page=</c> takes the whole page
/// instead of the character, scrolled down by <c>scroll</c>. Its number keeps the meaning it always had: 0 characters,
/// 1 body, 2 face, 3 outfit, 4 and 5 gear, 6 armor, 7 team look, 8 colors, 9 team look with more options, 10 hat and cape.
/// <c>step=Hair</c> names the step instead, <c>piece=Visor</c> the piece of it, <c>more=1</c> opens what is folded away,
/// <c>mode=person</c> starts the person creator and <c>mode=characters</c> leaves it. Without <c>yaw</c>, <c>y</c> or
/// <c>span</c> the camera stands where the step puts it.
/// </summary>
internal sealed partial class ForgePage
{
    private Queue<Dictionary<string, string>>? _shots;
    private Dictionary<string, string>? _shot;
    private int _hold;
    private bool _openAll;

    private void LoadShots(string path) =>
        _shots = new(
            File.ReadAllLines(path)
                .Where(l => l.Contains("out="))
                .Select(l =>
                {
                    var d = new Dictionary<string, string>();
                    foreach (string token in l.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var p = token.Split('=', 2);
                        d[p[0]] = p[1];
                    }
                    if (d.ContainsKey("step"))
                        d.TryAdd("page", "0"); // a step is always a picture of the page
                    return d;
                })
        );

    /// <summary>One step of the list; true while it runs.</summary>
    private bool Shoot()
    {
        if (_shots == null)
            return false;
        if (_saving != null)
            return false; // the page's own step sees the pack through
        if (_lastExport.Length > 0)
        {
            GD.Print("[forge] pack " + _lastExport);
            _lastExport = "";
        }
        if (_shot == null)
        {
            if (!_shots.TryDequeue(out _shot))
            {
                GetTree().Quit();
                _shots = null;
                return false;
            }
            Pose(_shot);
            _hold = 4;
            return true;
        }
        if (_paint.Sharpen() || --_hold > 0 || _thumbs is { Busy: true } && _shot.ContainsKey("page"))
            return true;
        using var image = _shot.ContainsKey("page") ? GetViewport().GetTexture().GetImage() : _stage.Shot();
        string file = _shot["out"];
        if (_shot.TryGetValue("back", out string? back))
        {
            var backdrop = Image.CreateEmpty(image.GetWidth(), image.GetHeight(), false, Image.Format.Rgba8);
            Backdrop(backdrop, new Color(back));
            backdrop.BlendRect(image, new Rect2I(Vector2I.Zero, image.GetSize()), Vector2I.Zero);
            image.CopyFrom(backdrop);
        }
        var error = file.EndsWith(".webp") ? image.SaveWebp(file, true, .9f) : image.SavePng(file);
        GD.Print($"[forge] {file}: {error}");
        if (_shot.TryGetValue("glb", out string? model))
            _stage.ExportGlb(model, _paint.Portable(TeamColor));
        if (_shot.ContainsKey("pack"))
            Save(false);
        _shot = null;
        return true;
    }

    /// <summary>A soft pool of light behind the chest that falls off to the corners, as on the page.</summary>
    private static void Backdrop(Image image, Color middle)
    {
        int w = image.GetWidth(),
            h = image.GetHeight();
        var data = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            float u = (x - w * .5f) / h,
                v = (y - h * .4f) / h,
                k = 1 - .75f * Mathf.SmoothStep(0, 1, Mathf.Sqrt(u * u + v * v) / .8f),
                // Half a step of noise hides the banding of such a slow slope.
                grain = ((x * 7 + y * 13 + x * y % 11) % 16 - 7.5f) / 16;
            int at = 4 * (y * w + x);
            data[at] = (byte)(middle.R * k * 255 + grain + .5f);
            data[at + 1] = (byte)(middle.G * k * 255 + grain + .5f);
            data[at + 2] = (byte)(middle.B * k * 255 + grain + .5f);
            data[at + 3] = 255;
        }
        image.SetData(w, h, false, Image.Format.Rgba8, data);
    }

    private void Pose(Dictionary<string, string> s)
    {
        float Number(string key, float normal) =>
            s.TryGetValue(key, out string? v) ? float.Parse(v, CultureInfo.InvariantCulture) : normal;
        if (s.TryGetValue("preset", out string? preset))
            _d = _catalog.Presets[preset.Replace('_', ' ')].Copy();
        if (s.TryGetValue("mode", out string? mode) && _d.Human != (mode == "person"))
            _d = Fresh(mode == "person").Copy();
        foreach (var (key, value) in s)
        {
            string text = value.Replace('_', ' ');
            int dot = key.IndexOf('.');
            string name = key[(dot + 1)..].Replace('_', ' ');
            if (key.StartsWith("part."))
                _catalog.Select(_d, name, Items(name, value, text));
            else if (key.StartsWith("color."))
                _d.Dye(name, value == "-" ? null : value);
            else if (key.StartsWith("shape."))
                _d.Shape[name] = int.Parse(value, CultureInfo.InvariantCulture);
        }
        SetTeam(s.GetValueOrDefault("team", ""));
        _stage.Exposure = Number("exposure", ForgeStage.DefaultExposure);
        _pending = true;
        Settle();
        int action = Math.Max(0, Array.IndexOf(Actions, s.GetValueOrDefault("action", "Inspect").Replace('_', ' ')));
        (_stage.Relaxed, _stage.Action, _stage.Paused) = (action == 0, Groups[action], true);
        _stage.Frame = Number("frame", 10);
        _stage.Arm(s.GetValueOrDefault("weapon", ""));
        _stage.Look(Number("yaw", 20), Number("tilt", 0));
        _stage.FocusOn(Number("y", 7), Number("span", 76), Number("x", 0));
        string[] size = s.GetValueOrDefault("size", "900x1200").Split('x');
        _stage.Stretch = s.ContainsKey("page"); // the page shows the stage at its own size
        if (!_stage.Stretch)
            _stage.Resolution(int.Parse(size[0]), int.Parse(size[1]));
        _stage.Advance(0, _d.Pick("Moves"), _d.Pick("Stance"));
        if (s.TryGetValue("pose", out string? file))
            _stage.WritePose(file);
        if (s.ContainsKey("page"))
        {
            int page = (int)Number("page", 0);
            string step = s.TryGetValue("step", out string? named)
                ? named.Replace('_', ' ')
                : page switch
                {
                    1 => Person ? "Body" : BodyPose,
                    2 => "Face",
                    3 => "Outfit",
                    4 or 5 => Gear,
                    6 => Armor,
                    7 or 9 => TeamLook,
                    8 => Paint,
                    10 => HatCape,
                    _ => "",
                };
            _more.Clear();
            _openAll = page == 9 || s.ContainsKey("more");
            Open(step, s.TryGetValue("piece", out string? piece) ? piece.Replace('_', ' ') : null);
            if (!s.ContainsKey("yaw") && !s.ContainsKey("y") && !s.ContainsKey("span"))
                _stage.Arrive();
            else
            {
                _stage.Look(Number("yaw", 20), Number("tilt", 0));
                _stage.FocusOn(Number("y", 7), Number("span", 76), Number("x", 0));
            }
            if (_pending)
                Settle(); // the team look may have lent the character a color
            _scroll.SetDeferred(ScrollContainer.PropertyName.ScrollVertical, (int)Number("scroll", 0));
        }
    }

    private string Items(string slot, string id, string text) =>
        id == "-" ? "" : _catalog.Items[slot].Any(x => x[0] == id) ? id : text;
}
