using System;

namespace VortexArena.Net;

/// <summary>
/// Decides how many of the newest input commands each input datagram repeats.
///
/// <para>Input goes over unreliable transport, and every command carries its own length of time. A command that
/// never reaches the server is movement the player saw and the server never ran, so the player is pulled back. The
/// repeats therefore have to cover whole lost datagrams, not a fixed number of commands: at 500 frames per second
/// one datagram carries about seven new commands, and repeating three older ones would still lose four of them
/// with every lost packet.</para>
/// </summary>
public struct InputTail
{
    /// <summary>
    /// Most commands in one datagram. A serialized <see cref="InputCommand"/> is 26 bytes, or 30 while firing, so
    /// 40 of them stay below the size at which a datagram is split. Also well inside
    /// <see cref="PredictionBuffer.Capacity"/>, so every repeated command is still stored.
    /// </summary>
    public const int MaxCommands = 40;

    /// <summary>At least this many older commands are repeated, whatever the frame rate.</summary>
    public const int MinRepeats = 3;

    private int _unsent, _last, _beforeLast;

    /// <summary>Commands made since the last datagram left.</summary>
    public readonly int Unsent => _unsent;

    /// <summary>
    /// So many commands are waiting that the next datagram could no longer repeat all of them beside as many new
    /// ones. Send now rather than wait for the send interval.
    /// </summary>
    public readonly bool Full => _unsent >= MaxCommands / 2;

    /// <summary>A command was made.</summary>
    public void Add() => _unsent++;

    /// <summary>
    /// A datagram leaves now. Returns how many of the newest commands it must carry: the new ones and those that
    /// were new in the two datagrams before it, so two lost in a row cost nothing.
    /// </summary>
    public int Take()
    {
        int count = Math.Min(MaxCommands, _unsent + Math.Max(MinRepeats, _last + _beforeLast));
        _beforeLast = _last;
        _last = _unsent;
        _unsent = 0;
        return count;
    }
}
