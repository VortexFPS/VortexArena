using System;

namespace VortexArena.Common.Menu;

/// <summary>What the player in a preview can be asked to do, whichever scene they stand in.</summary>
public interface IPosableHero
{
    HeroStance Stance { get; }
    bool HeroHasOwnHat { get; }
    void SetHeroPreview(string model, int skin, int color, byte hat = 0, byte cape = 0);
    void AddHeroYaw(float deltaRadians);
    void GlideHeroYaw(float deltaRadians);
    void HoldHero(bool held);
    void ResetHeroYaw();
    void TriggerHeroStance(HeroStance stance);
}

/// <summary>
/// When the player preview that can be open during a match draws a picture. Every picture is asked for one by one, so
/// nothing is drawn unless this says so: none while it is hidden, thirty a second for a player who only stands or moves
/// on the spot, and every frame while they are being turned, which has to follow the hand.
/// </summary>
public sealed class HeroPreviewPolicy
{
    /// <summary>Models kept ready for going back to. Fewer than in the menu: the match needs the memory as well.</summary>
    public const int KeptModels = 3;
    public const float PicturesPerSecond = 30f;
    private const float Interval = 1f / PicturesPerSecond, LongestStep = 0.1f;

    private float _due, _step;
    private bool _changed;

    public bool Shown { get; private set; }

    /// <summary>The preview is on screen, or no longer is. Coming back draws at once, and no time has passed for the player.</summary>
    /// <returns>Whether that is news.</returns>
    public bool Show(bool shown)
    {
        if (shown == Shown) return false;
        Shown = shown;
        (_due, _step, _changed) = (0f, 0f, shown);
        return true;
    }

    /// <summary>Something else than the pose is different: the model, a color or the size of the picture.</summary>
    public void Changed() => _changed = true;

    /// <summary>A frame of the game went by.</summary>
    /// <param name="turning">The player is being turned, or still turns.</param>
    /// <param name="step">How far to move the player on for this picture, in seconds.</param>
    /// <returns>Whether to draw a picture in this frame.</returns>
    public bool Advance(float dt, bool turning, out float step)
    {
        step = 0f;
        if (!Shown) return false;
        if (!(dt > 0f)) dt = 0f;
        _due += dt;
        _step += dt;
        // A little early beats a whole frame late, at frame rates that thirty divides.
        bool regular = _due >= Interval - 0.001f;
        if (!regular && !turning && !_changed) return false;
        _due = regular ? System.Math.Clamp(_due - Interval, 0f, Interval) : 0f;
        step = MathF.Min(_step, LongestStep);
        (_step, _changed) = (0f, false);
        return true;
    }
}

/// <summary>Where the camera of a player preview looks, in game units: the feet stand above the buttons at the bottom,
/// and there is room for a jump at the top.</summary>
public static class HeroPreviewFrame
{
    /// <summary>A player's soles below the model's origin, the top of the head above it, and how far weapon and elbows
    /// reach to the side.</summary>
    public const float Feet = -24.6f, Head = 42f, Reach = 36f;
    private const float FeetAt = 0.19f, Tall = 112f;

    /// <param name="aspect">Width by height of the picture.</param>
    /// <returns>How many units fit in the picture's height, and the height above the origin that is in its middle.</returns>
    public static (float Span, float Middle) For(float aspect)
    {
        float span = MathF.Max(Tall, 2f * Reach / MathF.Max(0.1f, aspect));
        return (span, Feet + span * (0.5f - FeetAt));
    }
}
