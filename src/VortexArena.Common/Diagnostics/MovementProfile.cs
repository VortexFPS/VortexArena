using System.Globalization;
using System.Text;

namespace VortexArena.Common.Diagnostics;

/// <summary>
/// Movement columns from a single profiler drain. One render frame can contain
/// several completed ticks. A worker can also close a child in one drain and
/// its parent in the next. The times are inclusive and must not be summed.
/// </summary>
public struct MovementProfile
{
    public const string CsvHeader =
        "sim_ticks,sim_move_ms,sim_move_max_ms,move_pre_ms,move_input_ms,move_phys_ms," +
        "move_post_ms,move_link_ms,move_touch_ms,bot_think_ms,bot_nav_ms,bot_aim_ms," +
        "bot_dodge_los_ms,bot_dodge_los_calls,bot_roster_ms,bot_spawn_ms,bot_connect_ms,bot_seed_ms";

    private int _ticks, _rays;
    private float _movement, _max, _pre, _input, _physics, _post, _link, _touch, _think, _navigation, _aim, _dodge;
    private float _roster, _spawn, _connect, _seed;

    /// <summary>Call once per named inclusive scope from the same completed frame.</summary>
    public void Add(string name, double milliseconds, double calls, double maximum)
    {
        float ms = (float)milliseconds;
        switch (name)
        {
            case "sim.move":
                _ticks = (int)calls;
                _movement = ms;
                _max = (float)maximum;
                break;
            case "move.pre": _pre = ms; break;
            case "move.in": _input = ms; break;
            case "move.pm": _physics = ms; break;
            case "move.post": _post = ms; break;
            case "move.link": _link = ms; break;
            case "move.touch": _touch = ms; break;
            // The first spawn and decision can share a frame even when it falls
            // below the hitch threshold. Keep the nested costs separate.
            case "bots.fixcount": _roster = ms; break;
            case "bots.spawn": _spawn = ms; break;
            case "bots.connect": _connect = ms; break;
            case "bot.seed": _seed = ms; break;
            case "bot.think": _think = ms; break;
            // These are disjoint scopes inside bot.think. bot.rate and bot.seed
            // are nested in strategy and would count the same time twice.
            case "bot.strategy" or "bot.path" or "bot.steer" or "bot.unstuck" or "bot.danger":
                _navigation += ms;
                break;
            case "bot.aim": _aim = ms; break;
            case "bot.dodge_los":
                _dodge = ms;
                _rays = (int)calls;
                break;
        }
    }

    /// <summary>Format only on the writer thread, preserving sub-millisecond costs.</summary>
    public readonly void AppendCsv(StringBuilder line)
    {
        var ci = CultureInfo.InvariantCulture;
        line.Append(ci, $"{_ticks},{_movement:F3},{_max:F3},{_pre:F3},{_input:F3},{_physics:F3},");
        line.Append(ci, $"{_post:F3},{_link:F3},{_touch:F3},{_think:F3},{_navigation:F3},{_aim:F3},{_dodge:F3},{_rays}");
        line.Append(ci, $",{_roster:F3},{_spawn:F3},{_connect:F3},{_seed:F3}");
    }
}
