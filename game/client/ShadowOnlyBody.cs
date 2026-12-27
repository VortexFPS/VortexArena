using System.Collections.Generic;
using Godot;

namespace VortexArena.Game.Client;

/// <summary>
/// Draws one character as its shadow alone (<c>r_drawexteriormodel 1</c>): the player whose eyes the camera looks
/// through keeps a posed body that lights fall on, but nothing of it covers the view. Everything under the body's
/// node counts, so the gun in its hand and whatever is attached to it follow.
/// </summary>
internal sealed class ShadowOnlyBody
{
    private struct Part
    {
        public GeometryInstance3D.ShadowCastingSetting Cast;   // what the part's owner asked for
        public GeometryInstance3D.ShadowCastingSetting Forced; // what it was set to here
        public uint Layers;
        public int Pass;
    }

    private readonly Dictionary<GeometryInstance3D, Part> _parts = new();
    private readonly List<GeometryInstance3D> _gone = new();
    private Node3D? _body;
    private int _pass;

    /// <summary>Once a frame, after everything that restyles the model. A null <paramref name="body"/> gives the last one back.</summary>
    public void Drive(Node3D? body)
    {
        if (!ReferenceEquals(body, _body))
        {
            Release();
            _body = body;
        }
        if (body is null) return;

        _pass++;
        Hold(body);

        // A part that left the body (a gun returned to the pool) is about to be drawn on somebody else.
        foreach (var (part, state) in _parts)
            if (state.Pass != _pass) _gone.Add(part);
        foreach (GeometryInstance3D part in _gone)
        {
            Restore(part, _parts[part]);
            _parts.Remove(part);
        }
        _gone.Clear();
    }

    private void Release()
    {
        foreach (var (part, state) in _parts) Restore(part, state);
        _parts.Clear();
    }

    private void Hold(Node node)
    {
        if (node is GeometryInstance3D geometry)
        {
            GeometryInstance3D.ShadowCastingSetting now = geometry.CastShadow;
            bool known = _parts.TryGetValue(geometry, out Part part);
            if (!known) part.Layers = geometry.Layers;
            if (!known || now != part.Forced)
            {
                part.Cast = now;
                // A part that casts no shadow has nothing left to draw: taking it off every layer hides it without
                // touching Visible, which its owner drives.
                bool casts = now != GeometryInstance3D.ShadowCastingSetting.Off;
                part.Forced = casts ? GeometryInstance3D.ShadowCastingSetting.ShadowsOnly : now;
                if (casts) geometry.CastShadow = part.Forced;
                geometry.Layers = casts ? part.Layers : 0u;
            }
            part.Pass = _pass;
            _parts[geometry] = part;
        }
        int count = node.GetChildCount();
        for (int i = 0; i < count; i++) Hold(node.GetChild(i));
    }

    private static void Restore(GeometryInstance3D geometry, in Part part)
    {
        if (!GodotObject.IsInstanceValid(geometry)) return;
        if (geometry.CastShadow == part.Forced) geometry.CastShadow = part.Cast;
        geometry.Layers = part.Layers;
    }
}
