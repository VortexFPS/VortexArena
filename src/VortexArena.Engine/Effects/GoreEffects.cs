using System.Globalization;

namespace VortexArena.Engine.Effects;

/// <summary>Whose insides fly: what colour they are.</summary>
public enum GoreKind
{
    Blood,
    Alien,
    Machine,
}

/// <summary>
/// The blood that goes on top of Xonotic's own: in a cone along the shot, in drops of several sizes, with a fine
/// mist where the hit was heavy. Written as effectinfo blocks, so the particle simulation that draws every other
/// effect draws these too. They are text in the program and not in effectinfo.txt because the original particle
/// mode reads Xonotic's file as it is.
/// </summary>
public static class GoreEffects
{
    public const string Spray = "gore_spray", Drops = "gore_drops", Mist = "gore_mist", Burst = "gore_burst",
        Trail = "gore_trail";

    // blend invmod takes its colour away from what is behind, so these are what the blood removes.
    private const string Template = """
        effect gore_spray
        	type spark
        	airfriction 0.6
        	alpha 256 256 330
        	blend invmod
        	bounce -1
        	color {0} {0}
        	count 16
        	gravity 0.8
        	size 1 3
        	sizeincrease 3
        	staincolor 0x808080 0x808080
        	stainsize 1.5 2.5
        	staintex 16 24
        	stretchfactor 0.8
        	tex 24 32
        	velocityjitter 130 130 110
        	velocitymultiplier 1
        effect gore_drops
        	type spark
        	alpha 256 256 190
        	blend invmod
        	bounce -1
        	color {0} {0}
        	count 6
        	gravity 1
        	originjitter 3 3 3
        	size 2 4.5
        	staincolor 0x808080 0x808080
        	stainsize 1.4 2.2
        	staintex 16 24
        	stretchfactor 0.5
        	tex 24 32
        	velocityjitter 90 90 120
        	velocitymultiplier 0.6
        effect gore_mist
        	type alphastatic
        	airfriction 3
        	alpha 70 120 170
        	blend invmod
        	color {0} {0}
        	count 5
        	originjitter 5 5 5
        	size 9 16
        	sizeincrease 42
        	tex 24 32
        	velocityjitter 45 45 45
        	velocitymultiplier 0.3
        effect gore_burst
        	type spark
        	airfriction 0.3
        	alpha 256 256 210
        	blend invmod
        	bounce -1
        	color {0} {0}
        	count 70
        	gravity 0.9
        	originjitter 10 10 18
        	size 2 6
        	staincolor 0x808080 0x808080
        	stainsize 1.5 2.5
        	staintex 16 24
        	stretchfactor 0.7
        	tex 24 32
        	velocityjitter 380 380 340
        	velocityoffset 0 0 140
        	velocitymultiplier 0.6
        effect gore_trail
        	type alphastatic
        	alpha 256 256 420
        	blend invmod
        	color {0} {0}
        	gravity 0.5
        	orientation spark
        	originjitter 1.5 1.5 1.5
        	size 1.2 3
        	stretchfactor 0.9
        	tex 24 32
        	trailspacing 9
        	velocityjitter 22 22 22
        	velocitymultiplier 0.35
        """;

    public static string Text(GoreKind kind) => string.Format(CultureInfo.InvariantCulture, Template, kind switch
    {
        GoreKind.Alien => "0xC080B0",
        GoreKind.Machine => "0xC8CCD0",
        _ => "0x90FFFF",
    });

    /// <summary>What a mark on the wall removes, 0 to 1 for red, green and blue.</summary>
    public static (float R, float G, float B) StainRemoval(GoreKind kind) => kind switch
    {
        GoreKind.Alien => (0.75f, 0.5f, 0.69f),
        GoreKind.Machine => (0.75f, 0.77f, 0.8f),
        _ => (0.6f, 1f, 1f),
    };

    /// <summary>How much a hit bleeds: 1 at 50 damage, never nothing and never without end.</summary>
    public static float HitStrength(float damage)
        => float.IsFinite(damage) ? Math.Clamp(damage / 50f, 0.12f, 2f) : 0.12f;
}
