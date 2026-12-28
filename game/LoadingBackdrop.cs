using System;
using Godot;
using VortexArena.Common.Loading;
using VortexArena.Formats.Vfs;
using VortexArena.Game.Menu;

namespace VortexArena.Game;

/// <summary>
/// The pictures of a map the loading screen draws. They are decoded for this screen alone and freed with it: a large
/// preview is several megabytes of video memory, and the menu's picture cache would keep it for the rest of the session.
/// </summary>
internal sealed class LoadingBackdrop : IDisposable
{
    private const int FrostWidth = 320, FrostScale = 4, CardWidth = 640;

    /// <summary>The picture as it is, for the minimal frame. Null in the other style.</summary>
    public Texture2D? Sharp { get; private set; }
    /// <summary>The picture softened, to lie behind text.</summary>
    public Texture2D? Frosted { get; private set; }
    /// <summary>The picture at the size of the match card, already in its right shape.</summary>
    public Texture2D? Card { get; private set; }

    /// <summary>Null when neither place has a picture of the map.</summary>
    /// <param name="also">A second place to look, before the game's own files: what a Xonotic server's session has mounted.</param>
    public static LoadingBackdrop? Load(string map, LoadingStyle style, VirtualFileSystem? also)
    {
        Image? img = Decode(map, also) ?? Decode(map, MenuState.Vfs);
        if (img is null) return null;
        try
        {
            if (img.IsCompressed() && img.Decompress() != Error.Ok || img.GetWidth() == 0 || img.GetHeight() == 0) return null;
            var made = new LoadingBackdrop();
            if (style == LoadingStyle.MinimalEsportsFrame)
            {
                made.Sharp = ImageTexture.CreateFromImage(img);
                return made;
            }
            // Down with a filter that reads every pixel, then up with a smooth one: a soft blur without a shader, which would
            // have to be compiled at the one moment everything else is waiting for the graphics card too.
            float aspect = MapPreview.DisplayAspect(img.GetWidth(), img.GetHeight());
            var frost = (Image)img.Duplicate();
            frost.ClearMipmaps();
            int high = Mathf.Max(1, Mathf.RoundToInt(FrostWidth / aspect));
            frost.Resize(FrostWidth, high, Image.Interpolation.Lanczos);
            frost.Resize(FrostWidth * FrostScale, high * FrostScale, Image.Interpolation.Cubic);
            made.Frosted = ImageTexture.CreateFromImage(frost);
            img.ClearMipmaps();
            img.Resize(CardWidth, Mathf.Max(1, Mathf.RoundToInt(CardWidth / aspect)), Image.Interpolation.Lanczos);
            made.Card = ImageTexture.CreateFromImage(img);
            return made;
        }
        catch (Exception e)
        {
            // A broken picture must not stop a match from loading.
            GD.PrintErr($"[LoadingScreen] the picture of '{map}' cannot be shown: {e.Message}");
            return null;
        }
        // The images are left to the collector: the renderer may still be reading them on its own thread.
    }

    private static Image? Decode(string map, VirtualFileSystem? vfs) =>
        vfs is not null && MapPreview.Find(map, vfs.ResolveImage) is { } found ? MenuSkin.DecodeImage(vfs, found) : null;

    public void Dispose()
    {
        Sharp?.Dispose();
        Frosted?.Dispose();
        Card?.Dispose();
        Sharp = Frosted = Card = null;
    }
}
