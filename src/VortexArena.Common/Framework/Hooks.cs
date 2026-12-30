namespace VortexArena.Common.Framework;

/// <summary>Ordering bucket for hook handlers (QC CBC_ORDER_FIRST/ANY/LAST).</summary>
public enum HookOrder
{
    First = 0,
    Any = 1,
    Last = 2,
}

/// <summary>
/// A handler in a <see cref="HookChain{TArgs}"/>. Args are passed by <c>ref</c> so handlers can read
/// inputs and write outputs — replacing QuakeC's global MUTATOR_ARGV slots with real in/out params
/// (planning/decisions/ADR-0003, specs/entity-model.md). Returns true to signal "handled".
/// </summary>
public delegate bool HookHandler<TArgs>(ref TArgs args) where TArgs : struct;

/// <summary>
/// A typed, ordered callback chain — the C# successor to QuakeC's MUTATOR_HOOKABLE/CALLHOOK bus.
/// Mutators subscribe on enable and unsubscribe on disable.
/// </summary>
public sealed class HookChain<TArgs> where TArgs : struct
{
    private readonly object _writers = new();
    private volatile (HookOrder order, HookHandler<TArgs> cb)[] _handlers = [];

    public void Add(HookHandler<TArgs> cb, HookOrder order = HookOrder.Any)
    {
        lock (_writers)
        {
            // Insert after all peers and publish only the completed snapshot.
            var current = _handlers;
            int at = Array.FindIndex(current, h => h.order > order);
            if (at < 0) at = current.Length;
            _handlers = [.. current.AsSpan(0, at), (order, cb), .. current.AsSpan(at)];
        }
    }

    public void Remove(HookHandler<TArgs> cb)
    {
        lock (_writers) _handlers = Array.FindAll(_handlers, h => h.cb != cb);
    }

    public void Clear()
    {
        lock (_writers) _handlers = [];
    }

    /// <summary>Run every handler; returns true if any returned true. Earlier handlers' writes are visible to later ones.</summary>
    public bool Call(ref TArgs args)
    {
        bool handled = false;
        return Call(ref args, ref handled);
    }

    /// <summary>Expose the accumulated handler result to later handlers when it is part of the hook arguments.</summary>
    public bool Call(ref TArgs args, ref bool handled)
    {
        var list = _handlers;
        // Handlers hold the server's state, so a client that runs weapon code ahead of the server skips them.
        if (list.Length == 0 || Gameplay.PredictionContext.Active)
            return handled;
        for (int i = 0; i < list.Length; i++)
        {
            // The callback can set the aliased field itself, or return true. Keep either sticky.
            bool previous = handled;
            bool result = list[i].cb(ref args);
            handled |= previous | result;
        }
        return handled;
    }

    public int Count => _handlers.Length;
}
