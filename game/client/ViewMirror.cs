using Godot;
using VortexArena.Game.Menu;

namespace VortexArena.Game.Client;

/// <summary>
/// <c>v_flipped 1</c>: the world is seen in a mirror, so the gun is in the left hand and a map's left is its right.
/// Port of DarkPlaces' <c>v_flipped</c>.
///
/// <para>DarkPlaces negates the X axis of the projection. Godot has no such camera setting, so the finished 3D picture
/// is turned around instead, below everything drawn in 2D: text and panels stay readable. What is drawn in 2D at a
/// place in the world goes through <see cref="Unproject"/>, and turning and strafing are reversed
/// (<see cref="Sign"/>), so that "right" stays the right of the screen.</para>
///
/// <para>The shader reads the screen, which makes the engine copy it every frame, so nothing exists until the setting
/// is first used.</para>
/// </summary>
public sealed partial class ViewMirror : CanvasLayer
{
    /// <summary>Whether this frame's world is mirrored.</summary>
    public static bool Active { get; private set; }

    /// <summary>-1 while mirrored, else 1: for a turn, a sideways move or an offset to the right.</summary>
    public static float Sign => Active ? -1f : 1f;

    private ColorRect? _rect;
    private int _cvarVersion = int.MinValue;
    private bool _wanted;

    public ViewMirror()
    {
        Layer = -2; // the tints of ViewEffects (-1), the scope (0) and the HUD are drawn over it, unmirrored
        Visible = false;
    }

    /// <summary>A world point (Godot space) on the screen, where the player sees it.</summary>
    public static Vector2 Unproject(Camera3D camera, Vector3 point)
    {
        Vector2 screen = camera.UnprojectPosition(point);
        if (Active)
            screen.X = camera.GetViewport().GetVisibleRect().Size.X - screen.X;
        return screen;
    }

    /// <summary>Called first in the frame, before input is read. <paramref name="allowed"/> is false in the map
    /// editor, where the pointer picks things in the world.</summary>
    public void TickFrame(bool allowed)
    {
        using var _ = FrameProfiler.Scope("viewmirror");
        int version = MenuState.Cvars.ChangeVersion;
        if (version != _cvarVersion)
        {
            _cvarVersion = version;
            _wanted = MenuState.Cvars.GetFloat("v_flipped") != 0f;
        }
        Active = _wanted && allowed;
        if (Active && _rect is null)
        {
            _rect = new ColorRect
            {
                Name = "Mirror",
                Material = new ShaderMaterial { Shader = new Shader { Code = ShaderCode } },
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            _rect.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            AddChild(_rect);
        }
        CanvasLayerDetach.SetActive(this, Active);
    }

    public override void _ExitTree() => Active = false;

    private const string ShaderCode = @"// v_flipped. Generated in C#.
shader_type canvas_item;
uniform sampler2D screen : hint_screen_texture, filter_nearest;
void fragment() {
    COLOR = vec4(texture(screen, vec2(1.0 - SCREEN_UV.x, SCREEN_UV.y)).rgb, 1.0);
}
";
}
