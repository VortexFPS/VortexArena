using System;
using System.Collections.Generic;
using System.Text.Json;
using Godot;

namespace VortexArena.Game.Menu.Stage;

/// <summary>
/// The menu stage as data (<c>menu/stage.json</c> in the gamedir): which map corner is the set, where the player
/// stands, what is hanging in the air, how it is lit and where the camera goes for each menu tab. Everything is
/// in metres around the player's feet: +X is screen right when looking at the player's face, +Y is up and +Z is
/// the way the player faces. Kept as data so an artist can re-frame a tab without a rebuild.
/// </summary>
public sealed class StageDef
{
    public string Map { get; set; } = "";
    public float[] Origin { get; set; } = { 0, 0, 0 };      // Quake units in the map
    public float Yaw { get; set; }                          // Quake yaw the player faces
    public float[] BakeTint { get; set; } = { 0.10f, 0.15f, 0.24f };
    public float Glow { get; set; } = 1.2f;
    public float Wetness { get; set; } = 1f;
    public float Fog { get; set; } = 0.018f;
    public float Exposure { get; set; } = 1f;
    public string[] HideTextures { get; set; } = Array.Empty<string>();
    public Figure Hero { get; set; } = new();
    public List<Figure> Figures { get; set; } = new();
    public List<Lamp> Lamps { get; set; } = new();
    public List<Blast> Blasts { get; set; } = new();
    public List<Rocket> Rockets { get; set; } = new();
    public List<Beam> Beams { get; set; } = new();
    public List<Burst> Sparks { get; set; } = new();
    public List<Burst> Debris { get; set; } = new();
    public Dictionary<string, Shot> Shots { get; set; } = new();

    public sealed class Figure
    {
        public string Model { get; set; } = "nyx";
        public int Skin { get; set; }
        public string Weapon { get; set; } = "v_nex";
        public float[] Pos { get; set; } = { 0, 0, 0 };
        public float Yaw { get; set; }                      // degrees, 0 = faces +Z
        public float Tilt { get; set; }
        public float[] Shirt { get; set; } = { 0.02f, 0.25f, 0.6f };
        public float[] Pants { get; set; } = { 0.02f, 0.25f, 0.6f };
        public float[] Velocity { get; set; } = { 0, 0, 0 };
        public bool Air { get; set; }
        public int Action { get; set; }
        public float Time { get; set; } = 0.4f;
        public float AimPitch { get; set; }
        public float Glow { get; set; } = 1.5f;
        public float[] GlowColor { get; set; } = { 0.1f, 0.55f, 1f };   // the skin's light strips
    }

    public sealed class Lamp
    {
        public float[] Pos { get; set; } = { 0, 3, 0 };
        public float[]? Target { get; set; }                // set = spot light, unset = point light
        public string Color { get; set; } = "#ffffff";
        public float Energy { get; set; } = 1f;
        public float Range { get; set; } = 10f;
        public float Angle { get; set; } = 40f;
        public bool Shadow { get; set; }
        public float Haze { get; set; } = 1f;               // how much it shows in the fog
        public float Flicker { get; set; }
        public float Size { get; set; } = 0.1f;
    }

    public sealed class Blast
    {
        public float[] Pos { get; set; } = { 0, 0, 0 };
        public float Size { get; set; } = 3f;
        public float Seed { get; set; } = 0.3f;
        public float Heat { get; set; } = 1f;
        public float Thickness { get; set; } = 9f;
        public float Detail { get; set; } = 1f;
    }

    public sealed class Rocket
    {
        public float[] Pos { get; set; } = { 0, 0, 0 };
        public float[] Dir { get; set; } = { 1, 0, 0 };
        public float Trail { get; set; } = 6f;
        public float Width { get; set; } = 1.2f;
        public float Seed { get; set; } = 0.2f;
        public float Scale { get; set; } = 1f;
    }

    public sealed class Beam
    {
        public float[] From { get; set; } = { 0, 0, 0 };
        public float[] To { get; set; } = { 1, 0, 0 };
        public string Color { get; set; } = "#1d9bf0";
        public float Radius { get; set; } = 0.03f;
    }

    public sealed class Burst
    {
        public float[] Pos { get; set; } = { 0, 0, 0 };
        public float[] Box { get; set; } = { 0.4f, 0.4f, 0.4f };
        public int Count { get; set; } = 80;
        public float Speed { get; set; } = 6f;
        public float Up { get; set; }
        public float Size { get; set; } = 0.02f;
        public float Stretch { get; set; } = 1f;
        public float Rate { get; set; } = 0.004f;
        public float Gravity { get; set; }
        public float Energy { get; set; } = 8f;
        public string Color { get; set; } = "#ff9a4a";
        public int Seed { get; set; } = 1;
    }

    public sealed class Shot
    {
        public float[] Pos { get; set; } = { 0, 1.5f, 4 };
        public float[] Look { get; set; } = { 0, 1.2f, 0 };
        public float Fov { get; set; } = 40f;
        public float Roll { get; set; }
        public float Focus { get; set; } = 4f;              // metres kept sharp; beyond it blurs
        public float Blur { get; set; } = 0.04f;
        public float Sway { get; set; } = 1f;               // how far the mouse moves the camera
    }

    public static StageDef Parse(string json) => JsonSerializer.Deserialize<StageDef>(json, new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    }) ?? new StageDef();

    internal static Vector3 V(float[] a) => new(a[0], a[1], a[2]);
    internal static Color C(string html) => new(html);
}
