using VortexArena.Common.Atmosphere;

namespace VortexArena.Net;

/// <summary>The body of the message that tells a client what the weather is.</summary>
public static class WeatherWire
{
    public static void Write(BitWriter w, WeatherOrder order)
    {
        w.WriteString(order.From);
        w.WriteString(order.To);
        w.WriteString(order.Cycle);
        w.WriteFloat(order.Start);
        w.WriteFloat(order.Fade);
    }

    /// <summary>Null when the message is broken or asks for something no server would.</summary>
    public static WeatherOrder? Read(ref BitReader r)
    {
        string from = r.ReadString(), to = r.ReadString(), cycle = r.ReadString();
        float start = r.ReadFloat(), fade = r.ReadFloat();
        if (r.BadRead || r.Remaining != 0 || !float.IsFinite(start) || !float.IsFinite(fade) || fade < 0f
            || from is null || to is null || cycle is null || from.Length > AtmoChoice.MaxLength || to.Length > AtmoChoice.MaxLength || cycle.Length > AtmoChoice.MaxLength)
            return null;
        return new WeatherOrder(from, to, start, fade, cycle);
    }
}
