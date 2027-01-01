using Godot;
using VortexArena.Formats.Vfs;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// The small pictures of everything there is to choose, from <c>forge/thumbs</c> (<c>tools/playerforge/thumbs.py</c> takes
/// them in this same studio). One is read the first time a card that shows it is drawn, off the frame thread and one after
/// the other, so a page full of them never stands still. They go with the page that owns this node.
/// </summary>
internal sealed partial class ForgeThumbs(VirtualFileSystem files) : Node
{
    private readonly Dictionary<string, Texture2D?> _pictures = [];
    private readonly Dictionary<string, List<CanvasItem>> _waiting = [];
    private Task _reading = Task.CompletedTask;
    private volatile bool _gone;

    /// <summary>Whether a card is still waiting for its picture.</summary>
    public bool Busy => _waiting.Count > 0;

    /// <summary>The file name of a picture, as thumbs.py writes it.</summary>
    public new static string Name(string group, string item)
    {
        var name = new System.Text.StringBuilder();
        foreach (char c in (group + "_" + item).ToLowerInvariant())
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
                name.Append(c);
            else if (name.Length == 0 || name[^1] != '_')
                name.Append('_');
        return name.ToString();
    }

    private static string Path(string name) => "forge/thumbs/" + name + ".webp";

    public bool Has(string name) => _pictures.TryGetValue(name, out var known) ? known != null : files.Exists(Path(name));

    /// <summary>The picture, or null while it is being read: <paramref name="card"/> is drawn again once it is there.</summary>
    public Texture2D? Get(string name, CanvasItem card)
    {
        if (_pictures.TryGetValue(name, out var known))
            return known;
        if (_waiting.TryGetValue(name, out var others))
        {
            if (!others.Contains(card))
                others.Add(card);
            return null;
        }
        if (!files.Exists(Path(name)))
            return _pictures[name] = null;
        _waiting[name] = [card];
        _reading = _reading.ContinueWith(
            _ =>
            {
                if (_gone)
                    return;
                var image = new Image();
                try
                {
                    if (image.LoadWebpFromBuffer(files.ReadBytes(Path(name))) == Error.Ok)
                        image.GenerateMipmaps();
                }
                catch (IOException e)
                {
                    GD.PushWarning(e.Message);
                }
                Callable.From(() => Arrive(name, image)).CallDeferred();
            },
            TaskScheduler.Default
        );
        return null;
    }

    private void Arrive(string name, Image image)
    {
        using (image)
        {
            if (_gone)
                return;
            _pictures[name] = image.IsEmpty() ? null : ImageTexture.CreateFromImage(image);
        }
        if (_waiting.Remove(name, out var cards))
            foreach (var card in cards)
                if (IsInstanceValid(card))
                    card.QueueRedraw();
    }

    public override void _Notification(int what)
    {
        if (what != NotificationPredelete)
            return;
        _gone = true;
        foreach (var picture in _pictures.Values)
            picture?.Dispose();
        _pictures.Clear();
    }
}
