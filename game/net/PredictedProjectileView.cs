using System.Collections.Generic;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Game.Client;
using VortexArena.Net;

namespace VortexArena.Game.Net;

/// <summary>
/// Draws the projectiles the local player's client flies itself (<see cref="PredictedProjectiles"/>) with the
/// renderer that draws everybody's. Each one is a stand-in entity that is moved to where the flight is drawn in
/// this frame; the server's copy of it is not drawn at all.
/// </summary>
internal sealed class PredictedProjectileView
{
    private sealed class Stand
    {
        public readonly Entity Entity = new();
        public int Flight;
        public bool Bounced;
        public uint Seen;
    }

    private readonly ProjectileRenderer _renderer;
    private readonly List<Stand> _stands = new();
    private readonly Stack<Stand> _spare = new();
    private uint _frame;

    public PredictedProjectileView(ProjectileRenderer renderer) => _renderer = renderer;

    /// <summary>Put every projectile where it belongs in this frame. Call after the frame's commands were run.</summary>
    public void Update(PredictedProjectiles projectiles)
    {
        IReadOnlyList<PredictedProjectiles.Flight> flights = projectiles.Flights;
        if (flights.Count == 0 && _stands.Count == 0)
            return;
        _frame++;
        for (int i = 0; i < flights.Count; i++)
        {
            PredictedProjectiles.Flight flight = flights[i];
            Stand? stand = Find(flight.Id);
            if (flight.IsGone)
            {
                if (stand is not null)
                    stand.Entity.Origin = flight.Origin; // where its trail ends
                continue;
            }
            Entity e = flight.Entity;
            bool isNew = stand is null;
            stand ??= Make(flight, e);
            stand.Seen = _frame;
            Entity shown = stand.Entity;
            shown.Origin = shown.OldOrigin = flight.Origin;
            shown.Velocity = flight.Velocity;
            if (isNew)
                _renderer.OnSpawn(shown, placed: true);
            else if (stand.Bounced != e.CsqcProjectileBouncing)
            {
                Name(stand, e);
                _renderer.OnUpdate(shown); // it looks different after a bounce
            }
            float alpha = flight.Alpha * Crylink.ProjectileRenderAlpha(e, flight.Time, projectiles.TickLength);
            _renderer.Fade(shown.Index, System.Math.Clamp(alpha, 0f, 1f));
        }
        for (int i = _stands.Count - 1; i >= 0; i--)
            if (_stands[i].Seen != _frame)
                Remove(i);
    }

    /// <summary>Take all of them off the screen.</summary>
    public void Clear()
    {
        if (Godot.GodotObject.IsInstanceValid(_renderer))
            for (int i = _stands.Count - 1; i >= 0; i--)
                Remove(i);
        _stands.Clear();
    }

    private Stand? Find(int flight)
    {
        foreach (Stand stand in _stands)
            if (stand.Flight == flight)
                return stand;
        return null;
    }

    private Stand Make(PredictedProjectiles.Flight flight, Entity e)
    {
        Stand stand = _spare.TryPop(out Stand? used) ? used : new Stand();
        stand.Flight = flight.Id;
        stand.Entity.Index = -flight.Id; // the server's are positive
        Name(stand, e);
        _stands.Add(stand);
        return stand;
    }

    /// <summary>What the renderer tells the kind of projectile by, as the server would send it.</summary>
    private static void Name(Stand stand, Entity e)
    {
        Entity shown = stand.Entity;
        stand.Bounced = shown.CsqcProjectileBouncing = e.CsqcProjectileBouncing;
        shown.ClassName = e.ClassName;
        shown.NetName = e.NetName;
        shown.Model = !string.IsNullOrEmpty(e.Model) ? e.Model : e.CsqcProjectileBouncing ? "bouncing" : "";
        shown.Effects = e.Effects;
        shown.Team = e.Team;
        shown.Angles = e.Angles;
    }

    private void Remove(int i)
    {
        Stand stand = _stands[i];
        Entity shown = stand.Entity;
        _renderer.OnRemove(shown.Index, shown.Origin);
        shown.Presence = null;
        _stands.RemoveAt(i);
        if (_spare.Count < 32)
            _spare.Push(stand);
    }
}
