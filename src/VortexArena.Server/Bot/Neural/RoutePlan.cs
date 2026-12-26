using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Framework;

namespace VortexArena.Server.Bot.Neural;

/// <summary>
/// One ordered objective leg in an expert-owned multi-leg <see cref="RoutePlan"/> (Wave 7 D4 / S11).
/// </summary>
public readonly record struct RouteLeg(
    Vector3 GoalPos,
    ArrivalSemantic Arrival = ArrivalSemantic.PassThrough,
    float DwellSeconds = 0f,
    float AcceptRadius = 96f,
    Entity? GoalEntity = null,
    bool RequirePickup = false);

/// <summary>
/// Expert-owned multi-leg route plan cursor with atomic next-leg <see cref="NavDistanceField"/> swapping
/// (Wave 7 D4). Holds an ordered sequence of <see cref="RouteLeg"/>s plus prebuilt distance fields so
/// intermediate waypoint/flag/release transitions advance with zero async field lag and feed composite
/// cross-leg corridor/ribbon lookahead through the existing 322-float observation contract.
/// </summary>
public sealed class RoutePlan
{
    private readonly List<RouteLeg> _legs = new();
    private readonly List<NavDistanceField?> _fields = new();

    /// <summary>Zero-based index of the currently active leg.</summary>
    public int Cursor { get; private set; }

    /// <summary>Total number of legs in this plan.</summary>
    public int Count => _legs.Count;

    /// <summary>True when all legs have been completed (or the plan is empty).</summary>
    public bool IsCompleted => Cursor >= _legs.Count;

    /// <summary>True when a valid current leg exists.</summary>
    public bool HasCurrent => Cursor < _legs.Count;

    /// <summary>True when a following leg exists after <see cref="Cursor"/>.</summary>
    public bool HasNext => Cursor + 1 < _legs.Count;

    /// <summary>The active objective leg.</summary>
    public RouteLeg Current => _legs[Cursor];

    /// <summary>The following objective leg (valid only when <see cref="HasNext"/> is true).</summary>
    public RouteLeg Next => _legs[Cursor + 1];

    /// <summary>Prebuilt distance field for <see cref="Current"/>, or null if not yet installed.</summary>
    public NavDistanceField? CurrentField => Cursor < _fields.Count ? _fields[Cursor] : null;

    /// <summary>
    /// Prebuilt distance field for <see cref="Next"/> when <see cref="HasNext"/> is true AND the current
    /// leg is <see cref="ArrivalSemantic.PassThrough"/> (a Stop/Hold leg terminates lookahead at its stop
    /// post rather than looking past it).
    /// </summary>
    public NavDistanceField? LookaheadNextField =>
        HasNext && Current.Arrival == ArrivalSemantic.PassThrough ? _fields[Cursor + 1] : null;

    /// <summary>Raw prebuilt distance field for <see cref="Next"/> regardless of arrival semantic.</summary>
    public NavDistanceField? NextField => HasNext ? _fields[Cursor + 1] : null;

    /// <summary>Prebuilt distance field at leg <paramref name="index"/>, or null if out of range / unset.</summary>
    public NavDistanceField? FieldAt(int index) => (uint)index < (uint)_fields.Count ? _fields[index] : null;

    /// <summary>Read-only view of all legs in this plan.</summary>
    public IReadOnlyList<RouteLeg> Legs => _legs;

    public RoutePlan() { }

    public RoutePlan(IEnumerable<RouteLeg> legs, IEnumerable<NavDistanceField?>? fields = null)
    {
        foreach (RouteLeg leg in legs)
        {
            _legs.Add(leg);
            _fields.Add(null);
        }
        if (fields is not null)
        {
            int idx = 0;
            foreach (NavDistanceField? f in fields)
            {
                if (idx >= _fields.Count) break;
                _fields[idx++] = f;
            }
        }
    }

    /// <summary>Append a leg and optional prebuilt distance field to the plan.</summary>
    public void AddLeg(RouteLeg leg, NavDistanceField? field = null)
    {
        _legs.Add(leg);
        _fields.Add(field);
    }

    /// <summary>Install or replace the prebuilt distance field for leg <paramref name="index"/>.</summary>
    public void SetField(int index, NavDistanceField? field)
    {
        if ((uint)index < (uint)_fields.Count)
            _fields[index] = field;
    }

    /// <summary>Ensure the current and next legs have built distance fields using <paramref name="builder"/>.</summary>
    public void EnsureCurrentAndNextFields(Func<Vector3, NavDistanceField> builder)
    {
        if (Cursor < _legs.Count && _fields[Cursor] is null)
            _fields[Cursor] = builder(_legs[Cursor].GoalPos);
        if (Cursor + 1 < _legs.Count && _fields[Cursor + 1] is null)
            _fields[Cursor + 1] = builder(_legs[Cursor + 1].GoalPos);
    }

    /// <summary>
    /// Atomically advance the cursor to the next leg (installing its already-prebuilt distance field as
    /// <see cref="CurrentField"/>). Returns true if another leg is now active, false if the plan finished.
    /// </summary>
    public bool Advance()
    {
        if (Cursor < _legs.Count)
            Cursor++;
        return Cursor < _legs.Count;
    }

    /// <summary>Reset cursor to the start of the plan.</summary>
    public void ResetCursor() => Cursor = 0;

    /// <summary>Clear all legs and fields.</summary>
    public void Clear()
    {
        _legs.Clear();
        _fields.Clear();
        Cursor = 0;
    }
}
