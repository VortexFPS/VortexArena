// The small pictures in the sky gallery. They are read and unpacked on a worker thread the first time the panel opens.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;
using VortexArena.Common.Atmosphere;
using VortexArena.Game.Editor.Hud;

namespace VortexArena.Game.Atmosphere;

internal sealed class AtmoThumbs
{
    public const string Folder = SkyStore.ShippedFolder + "thumb/";
    private const float Height = 88f;
    private const int PerFrame = 6;

    private readonly Func<string, byte[]?> _read;
    private readonly ConcurrentQueue<(string Id, Image Picture)> _ready = new();
    private readonly Dictionary<string, Texture2D> _pictures = new();
    private readonly List<(TextureRect Rect, string Id)> _waiting = new();
    private bool _asked;

    public AtmoThumbs(Func<string, byte[]?> read) => _read = read;

    /// <summary>Turn a button into a picture with its title underneath.</summary>
    public void Dress(EditorHudButton button, string id, string title, float scale)
    {
        button.SetLabel(null);
        button.CustomMinimumSize = new Vector2(0f, EditorHudStyle.Px(Height, scale));
        var rect = new TextureRect
        {
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Fill(rect, 3f);
        button.AddChild(rect);
        var strip = new ColorRect { Color = new Color(0f, 0f, 0f, 0.6f), MouseFilter = Control.MouseFilterEnum.Ignore };
        float tall = EditorHudStyle.Px(20f, scale);
        strip.SetAnchorsPreset(Control.LayoutPreset.BottomWide);
        strip.OffsetLeft = 3f;
        strip.OffsetRight = -3f;
        strip.OffsetTop = -tall - 3f;
        strip.OffsetBottom = -3f;
        button.AddChild(strip);
        var name = new Label
        {
            Text = title,
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        name.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, scale));
        name.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        Fill(name, 3f);
        strip.AddChild(name);
        if (_pictures.TryGetValue(id, out Texture2D? known))
            rect.Texture = known;
        else
            _waiting.Add((rect, id));
    }

    private static void Fill(Control c, float inset)
    {
        c.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        c.OffsetLeft = c.OffsetTop = inset;
        c.OffsetRight = c.OffsetBottom = -inset;
    }

    /// <summary>Call in each frame in which the gallery is on screen.</summary>
    public void Update()
    {
        if (!_asked)
        {
            _asked = true;
            Task.Run(() =>
            {
                foreach (AtmoPreset p in AtmoCatalog.Skies.Presets)
                {
                    var image = new Image();
                    if (_read(Folder + p.Id + ".webp") is { } file && image.LoadWebpFromBuffer(file) == Error.Ok)
                        _ready.Enqueue((p.Id, image));
                }
            });
        }
        for (int n = 0; n < PerFrame && _ready.TryDequeue(out (string Id, Image Picture) one); n++)
        {
            Texture2D texture = _pictures[one.Id] = ImageTexture.CreateFromImage(one.Picture);
            one.Picture.Dispose();
            for (int i = _waiting.Count - 1; i >= 0; i--)
                if (_waiting[i].Id == one.Id)
                {
                    if (GodotObject.IsInstanceValid(_waiting[i].Rect))
                        _waiting[i].Rect.Texture = texture;
                    _waiting.RemoveAt(i);
                }
        }
    }
}
