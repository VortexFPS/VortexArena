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
        sun.DirectionalShadowPancakeSize = high ? 2048 : 640;
        // Blending reads two cascades wherever they overlap. The splits are close enough in texel size that the
        // seam does not show, so only High pays for it.
        sun.DirectionalShadowBlendSplits = Forward && settings.Quality > 1;
        sun.ShadowNormalBias = 1.5f;
        sun.ShadowBias = .05f;
        sun.LightEnergy *= 1.95f;
        // At this scale the sun's disc widens an edge by a unit at most. The filter that resolves it
        // cost as much as all the shadow maps, so the blur alone softens the edge.
        sun.LightAngularDistance = 0;
        sun.ShadowBlur = high ? 1.18f : 1.15f;
    }

    public static void Local(OmniLight3D light, MapLighting settings)
    {
        // The wide filter of a finite lamp reads its neighbours in the map. On a wall seen at a low angle
        // that drew contour lines across the whole face.
        light.ShadowNormalBias = 1.6f;
        light.ShadowBias = .07f;
        light.ShadowBlur = 1.15f;
        // Finding out how far each blocker stands from the wall takes a second search of the shadow map
        // for every pixel in reach. The blur alone looks the same at the distance a match is seen from.
        light.LightSize = settings.Quality > 1 && Forward ? Mathf.Clamp(light.OmniRange * .023f, 1, 7) : 0;
        // The baked fraction remains in the world beyond the local light's fade.
        light.DistanceFadeBegin = Mathf.Clamp(light.OmniRange * 4f, 720, 1800);
        light.DistanceFadeShadow = light.DistanceFadeBegin;
        light.DistanceFadeLength = 384;
    }
}
