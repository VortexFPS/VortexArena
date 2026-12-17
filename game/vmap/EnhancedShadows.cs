using Godot;
using VortexArena.Formats.Lighting;

namespace VortexArena.Game.Vmap;

/// <summary>Set once on the Enhanced rig. The stock renderer and compiler
/// paths retain their own lighting. Distances are in Quake units.</summary>
internal static class EnhancedShadows
{
    public static bool Forward => RenderingServer.GetCurrentRenderingMethod() == "forward_plus";

    public static void Sun(DirectionalLight3D sun, MapLighting settings)
    {
        bool high = settings.Quality > 0 && Forward;
        sun.DirectionalShadowMode = high ? DirectionalLight3D.ShadowMode.Parallel4Splits
            : DirectionalLight3D.ShadowMode.Parallel2Splits;
        sun.DirectionalShadowMaxDistance = high ? 2560 : 2048;
        // Hold the near split in world units across quality levels. Shortening
        // it around the camera produced a bright band across the spawn floor.
        sun.DirectionalShadowSplit1 = 491.52f / sun.DirectionalShadowMaxDistance;
        if (high)
        {
            sun.DirectionalShadowSplit2 = .4f;
            sun.DirectionalShadowSplit3 = .68f;
        }
        // Arena units are substantially smaller than metres. Let distant
        // overhead casters reach the narrow frustum of a zoomed weapon.
        sun.DirectionalShadowPancakeSize = 640;
        sun.DirectionalShadowBlendSplits = Forward;
        sun.ShadowNormalBias = .65f;
        sun.ShadowBias = .025f;
        sun.LightEnergy *= 1.95f;
        // A finite angular diameter enables Godot's contact-hardening filter.
        sun.LightAngularDistance = settings.Quality > 0 && Forward ? .53f : 0;
        sun.ShadowBlur = high ? 1.62f : 1.15f;
    }

    public static void Local(OmniLight3D light, MapLighting settings)
    {
        light.ShadowNormalBias = .65f;
        light.ShadowBias = .04f;
        light.ShadowBlur = 1.15f;
        light.LightSize = settings.Quality > 0 && Forward ? Mathf.Clamp(light.OmniRange * .023f, 1, 7) : 0;
        // The baked fraction remains in the world beyond the local light's fade.
        light.DistanceFadeBegin = Mathf.Clamp(light.OmniRange * 4f, 720, 1800);
        light.DistanceFadeShadow = light.DistanceFadeBegin;
        light.DistanceFadeLength = 384;
    }
}
