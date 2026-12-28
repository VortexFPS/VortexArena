using System;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace VortexArena.Common.MapCameras;

/// <summary>
/// How the captured minimap picture was taken, so anything in the world can be placed on it exactly. The camera is
/// orthographic and looks down, with north (+Y) at the top of the picture and east (+X) at its right. With a tilt it
/// stands to the south and leans north, which shows the south faces of walls: high things then appear further up the
/// picture than the ground below them.
/// </summary>
public sealed record MinimapProjection
{
    public const int Version = 1;

    /// <summary>The folder of captured minimaps in the game's data.</summary>
    public const string Folder = "maps/minimaps";

    public const float DefaultTilt = 15f;

    /// <summary>Room left around the map, as a share of its size.</summary>
    public const float Margin = 0.04f;

    public required string Map { get; init; }

    /// <summary>The box players can be in.</summary>
    public Vector3 WorldMins { get; init; }
    public Vector3 WorldMaxs { get; init; }

    /// <summary>The point in the middle of the picture.</summary>
    public Vector3 Center { get; init; }

    /// <summary>World units from one edge of the square picture to the other.</summary>
    public float OrthoSize { get; init; } = 1f;

    /// <summary>Degrees away from looking straight down.</summary>
    public float TiltDegrees { get; init; }

    /// <summary>Lowest and highest floor, the latter with the room a player needs above it. What lies higher is roof.</summary>
    public float FloorZ { get; init; }
    public float CeilingZ { get; init; }

    /// <summary>The usual height of the floor: where a marker with no height of its own is taken to be.</summary>
    public float ReferenceZ { get; init; }

    public int ImageSize { get; init; } = 1024;

    /// <summary>The camera's axes in the world.</summary>
    public Vector3 Forward { get { (float s, float c) = MathF.SinCos(TiltDegrees * (MathF.PI / 180f)); return new(0f, s, -c); } }
    public Vector3 Up { get { (float s, float c) = MathF.SinCos(TiltDegrees * (MathF.PI / 180f)); return new(0f, c, s); } }

    /// <summary>The camera's angles in Quake's terms: straight down is a pitch of 90.</summary>
    public Vector3 Angles => new(90f - TiltDegrees, 90f, 0f);

    /// <summary>Where the camera stands: far enough back to have the whole map in front of it.</summary>
    public Vector3 Eye => Center - Forward * EyeDistance;
    public float EyeDistance => (WorldMaxs - WorldMins).Length() + 1024f;

    public bool IsValid => OrthoSize > 0f && float.IsFinite(OrthoSize) && TiltDegrees is >= 0f and < 80f && ImageSize > 0
        && WorldMaxs.X > WorldMins.X && WorldMaxs.Y > WorldMins.Y
        && float.IsFinite(WorldMins.LengthSquared()) && float.IsFinite(WorldMaxs.LengthSquared())
        && float.IsFinite(Center.LengthSquared()) && float.IsFinite(ReferenceZ);

    /// <summary>Frame a box so that all of it is in the picture, whatever its height does to the tilted view.</summary>
    public static MinimapProjection Fit(string map, Vector3 mins, Vector3 maxs, float referenceZ,
        float tilt = DefaultTilt, int imageSize = 1024)
    {
        Vector3 size = Vector3.Max(maxs - mins, Vector3.One);
        (float s, float c) = MathF.SinCos(tilt * (MathF.PI / 180f));
        return new MinimapProjection
        {
            Map = map,
            WorldMins = mins,
            WorldMaxs = mins + size,
            Center = mins + size * 0.5f,
            OrthoSize = MathF.Ceiling(MathF.Max(size.X, size.Y * c + size.Z * s) * (1f + 2f * Margin)),
            TiltDegrees = tilt,
            FloorZ = mins.Z,
            CeilingZ = mins.Z + size.Z,
            ReferenceZ = referenceZ,
            ImageSize = imageSize,
        };
    }

    /// <summary>A place in the world as a place in the picture: (0, 0) is its top left corner, (1, 1) the opposite one.</summary>
    public Vector2 WorldToUv(Vector3 p)
    {
        Vector3 d = p - Center;
        return new Vector2(0.5f + d.X / OrthoSize, 0.5f - Vector3.Dot(d, Up) / OrthoSize);
    }

    /// <summary>The place at height <paramref name="z"/> that a place in the picture shows.</summary>
    public Vector3 UvToWorld(Vector2 uv, float z)
    {
        Vector3 up = Up;
        float y = ((0.5f - uv.Y) * OrthoSize - (z - Center.Z) * up.Z) / up.Y;
        return new Vector3(Center.X + (uv.X - 0.5f) * OrthoSize, Center.Y + y, z);
    }

    /// <summary>
    /// How far north a thing at height <paramref name="z"/> appears of the ground below it. A map drawn flat with the
    /// picture laid on the ground at <see cref="ReferenceZ"/> shows a marker in the right place when it is moved by this.
    /// </summary>
    public float NorthShift(float z) => (z - ReferenceZ) * MathF.Tan(TiltDegrees * (MathF.PI / 180f));

    public string ToJson()
    {
        // u and v as sums over x, y, z and 1, for tools that would rather not redo the geometry.
        Vector3 up = Up;
        float k = 1f / OrthoSize;
        var sb = new StringBuilder("{\n");
        void Line(string name, string value, bool last = false) =>
            sb.Append("  \"").Append(name).Append("\": ").Append(value).Append(last ? "\n" : ",\n");
        Line("version", Version.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Line("map", MapCameraJson.Quote(Map));
        Line("image_size", ImageSize.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Line("world_mins", MapCameraJson.Write(WorldMins));
        Line("world_maxs", MapCameraJson.Write(WorldMaxs));
        Line("center", MapCameraJson.Write(Center));
        Line("ortho_size", MapCameraJson.Write(OrthoSize));
        Line("tilt_degrees", MapCameraJson.Write(TiltDegrees));
        Line("floor_z", MapCameraJson.Write(FloorZ));
        Line("ceiling_z", MapCameraJson.Write(CeilingZ));
        Line("reference_z", MapCameraJson.Write(ReferenceZ));
        Line("u_from_xyz1", Row(new Vector4(k, 0f, 0f, 0.5f - Center.X * k)));
        Line("v_from_xyz1", Row(new Vector4(0f, -up.Y * k, -up.Z * k, 0.5f + Vector3.Dot(Center, up) * k)), last: true);
        return sb.Append("}\n").ToString();

        static string Row(Vector4 r) =>
            $"[{MapCameraJson.Write(r.X)}, {MapCameraJson.Write(r.Y)}, {MapCameraJson.Write(r.Z)}, {MapCameraJson.Write(r.W)}]";
    }

    /// <summary>Read a projection file; null when it is missing something or makes no sense.</summary>
    public static MinimapProjection? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement e = doc.RootElement;
            if (e.ValueKind != JsonValueKind.Object
                || MapCameraJson.Vector(e, "world_mins") is not { } mins || MapCameraJson.Vector(e, "world_maxs") is not { } maxs
                || MapCameraJson.Vector(e, "center") is not { } center || MapCameraJson.Number(e, "ortho_size") is not { } ortho)
                return null;
            var p = new MinimapProjection
            {
                Map = MapCameraJson.Text(e, "map") ?? "",
                WorldMins = mins,
                WorldMaxs = maxs,
                Center = center,
                OrthoSize = ortho,
                TiltDegrees = MapCameraJson.Number(e, "tilt_degrees") ?? 0f,
                FloorZ = MapCameraJson.Number(e, "floor_z") ?? mins.Z,
                CeilingZ = MapCameraJson.Number(e, "ceiling_z") ?? maxs.Z,
                ReferenceZ = MapCameraJson.Number(e, "reference_z") ?? center.Z,
                ImageSize = (int)(MapCameraJson.Number(e, "image_size") ?? 1024f),
            };
            return p.IsValid ? p : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Write <c>&lt;map&gt;_minimap.json</c> into <paramref name="directory"/> and return its path.</summary>
    public string WriteTo(string directory)
    {
        string path = System.IO.Path.Combine(directory, Map + "_minimap.json");
        MapCameraJson.WriteFile(path, ToJson());
        return path;
    }
}
