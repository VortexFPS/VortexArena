using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Game.Client.Particles;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Effects;
using VortexArena.Engine.Particles;
using VortexArena.Engine.Simulation;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Client;

/// <summary>
/// The blood that Xonotic's own effects lack: a wound sprays along the shot, a burst body paints the walls, and what
/// flies off it leaves blood in the air and where it lands. All of it comes on top of the stock effects and obeys
/// the same settings (cl_gentle and cl_nogibs are dealt with before this is reached).
/// </summary>
public sealed partial class EffectSystem
{
    private readonly Dictionary<(GoreKind, string), IReadOnlyList<EffectInfoEmitter>> _gore = new();

    private void WireGore()
    {
        Gibs.Smear = SmearBlood;
        Gibs.Bleed = (from, to, velocity, kind) =>
        {
            if (GoreBlocks(kind, GoreEffects.Trail) is { } blocks && Bleeds)
                FaithfulParticles.Trail(blocks, from, to, velocity, 1f);
        };
    }

    private static bool CvarOn(string name)
    {
        var cvars = VortexArena.Game.Menu.MenuState.Cvars;
        return !cvars.Has(name) || cvars.GetFloat(name) != 0f;
    }

    /// <summary>Whether extra blood is wanted at all.</summary>
    private static bool Bleeds => CvarOn("cl_gore") && CvarOn(ParticleCvars.Particles) && CvarOn(ParticleCvars.Blood)
        && !DisplayFramebuffer.Active;

    private IReadOnlyList<EffectInfoEmitter>? GoreBlocks(GoreKind kind, string name)
    {
        EnsureInfoLoaded();
        if (_gore.Count == 0)
            foreach (GoreKind each in Enum.GetValues<GoreKind>())
            {
                var catalog = new EffectInfo();
                catalog.Parse(GoreEffects.Text(each));
                foreach (string effect in new[] { GoreEffects.Spray, GoreEffects.Drops, GoreEffects.Mist, GoreEffects.Burst, GoreEffects.Trail })
                    if (catalog.Get(effect) is { } blocks)
                        _gore[(each, effect)] = blocks;
            }
        return _gore.GetValueOrDefault((kind, name));
    }

    private void Bleed(GoreKind kind, string effect, NVec3 origin, NVec3 velocity, float strength)
    {
        if (GoreBlocks(kind, effect) is { } blocks)
            FaithfulParticles.Spawn(blocks, origin, velocity, strength);
    }

    /// <summary>A hit on flesh. <paramref name="force"/> is the push of the shot, so it points out of the wound's far
    /// side; <paramref name="damage"/> is in health points.</summary>
    private void SpawnWound(ModelSpecies species, NVec3 origin, NVec3 force, float damage)
    {
        GoreKind kind = ModelGibs.KindOf(species);
        if (kind == GoreKind.Machine || !Bleeds)
            return; // sparks and oil are in the stock effect
        float strength = GoreEffects.HitStrength(damage);
        bool aimed = force.LengthSquared() > 1f;
        NVec3 way = aimed ? NVec3.Normalize(force) : NVec3.UnitZ;
        float speed = aimed ? 300f + 120f * strength : 120f;

        Bleed(kind, GoreEffects.Spray, origin, way * speed, strength);
        Bleed(kind, GoreEffects.Drops, origin, way * speed, strength);
        if (aimed)
            Bleed(kind, GoreEffects.Spray, origin, way * -150f, strength * 0.25f); // out of the near side
        if (damage >= 35f)
            Bleed(kind, GoreEffects.Mist, origin, way * 260f, strength);
        Gibs?.Beads(origin, way * (speed * 0.6f) + NVec3.UnitZ * 60f, 90f, 1 + (int)(2.5f * strength), kind);
    }

    /// <summary>A body bursts: a red cloud, a fountain, and blood on everything near.</summary>
    private void SpawnGibBurst(ModelSpecies species, NVec3 origin, NVec3 velocity, float amount)
    {
        GoreKind kind = ModelGibs.KindOf(species);
        if (kind == GoreKind.Machine || !Bleeds)
            return;
        float strength = MathF.Min(amount, 2f);
        Bleed(kind, GoreEffects.Burst, origin, velocity * 0.5f, strength);
        Bleed(kind, GoreEffects.Mist, origin, velocity * 0.5f, strength * 2f);

        if (WorldTrace is not { } trace || Splats is null || !DecalSplats.Wanted)
            return;
        Splatter(NVec3.Normalize(new NVec3(velocity.X * 0.0005f, velocity.Y * 0.0005f, -1f)), 130f, 30f);
        int rays = (int)MathF.Ceiling(9f * strength);
        for (int i = 0; i < rays; i++)
        {
            NVec3 way = PointParticleEmitter.RandomVec(VortexArena.Common.Presentation.VisualRandom.Effects) * 300f + velocity * 0.5f;
            if (way.LengthSquared() > 1f)
                Splatter(NVec3.Normalize(way), 220f, 13f + 12f * VortexArena.Common.Presentation.VisualRandom.Effects.NextSingle());
        }

        void Splatter(NVec3 way, float reach, float size)
        {
            TraceResult hit = trace.Trace(origin, NVec3.Zero, NVec3.Zero, origin + way * reach, MoveFilter.WorldOnly, null);
            // The further it flew, the more it spread and the thinner it lies.
            if (!hit.StartSolid && hit.Fraction < 1f)
                Smudge(hit.EndPos, way * 400f, hit.PlaneNormal, size * (0.7f + 0.5f * hit.Fraction), kind, 1f - 0.45f * hit.Fraction);
        }
    }

    private void SmearBlood(NVec3 origin, NVec3 velocity, NVec3 normal, float size, GoreKind kind)
    {
        if (Splats is not null && DecalSplats.Wanted && Bleeds)
            Smudge(origin, velocity, normal, size, kind, 0.9f);
    }

    private void Smudge(NVec3 origin, NVec3 velocity, NVec3 normal, float size, GoreKind kind, float alpha)
    {
        (float r, float g, float b) = GoreEffects.StainRemoval(kind);
        Splats.SplatStain(origin, velocity, normal, size, new Color(r, g, b), alpha,
            16 + VortexArena.Common.Presentation.VisualRandom.Effects.Next(8), wet: true);
    }
}
