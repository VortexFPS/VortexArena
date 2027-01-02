using Godot;
using VortexArena.Common.Physics;

namespace VortexArena.Game.Client;

/// <summary>First-person prototype. The glove stays in the ledge's frame as the camera
/// climbs past it. Its wrist follows the planted palm, independently of weapon sway.</summary>
internal sealed partial class LedgeHand : Node3D
{
    private readonly Node3D _palm = new();
    private readonly Node3D _forearm = new();
    private readonly Node3D _thumb = new();

    public override void _Ready()
    {
        TopLevel = true;
        Visible = false;
        AddChild(_palm);
        AddChild(_forearm);
        _palm.AddChild(_thumb);

        var fabric = new StandardMaterial3D { AlbedoColor = new Color("263444"), Roughness = 0.85f };
        var plate = new StandardMaterial3D { AlbedoColor = new Color("526276"), Metallic = 0.4f };
        var trim = new StandardMaterial3D { AlbedoColor = new Color("46d6cf"),
            EmissionEnabled = true, Emission = new Color("13605f") };

        static void Part(Node3D parent, Mesh mesh, Material material, Vector3 at, Vector3 scale)
        {
            parent.AddChild(new MeshInstance3D
            {
                Mesh = mesh, MaterialOverride = material, Position = at, Scale = scale,
                Layers = ViewModelRenderFx.RenderLayerBit,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            });
        }

        var round = new SphereMesh { Radius = 0.5f, Height = 1f, RadialSegments = 12, Rings = 6 };
        var panel = new BoxMesh();
        Part(_palm, round, fabric, Vector3.Zero, new(5.4f, 2.5f, 5.5f));
        Part(_palm, panel, plate, new(0, 1, 0), new(3.8f, 0.55f, 2.6f));
        Part(_palm, panel, trim, new(0, 1.3f, 0.5f), new(2.8f, 0.1f, 0.3f));
        for (int finger = 0; finger < 4; finger++)
        {
            float x = (finger - 1.5f) * 1.14f;
            float length = finger is 0 or 3 ? 2.7f : 3.4f;
            Part(_palm, round, fabric, new(x, -0.4f, -1.5f - length * 0.42f), new(1.15f, 1.52f, length));
            Part(_palm, round, plate, new(x, 0.46f, -1.75f), new(1.04f, 0.95f, 1.4f));
        }
        Part(_thumb, round, fabric, Vector3.Zero, new(1.5f, 1.6f, 3.5f));
        Part(_forearm, new CylinderMesh { TopRadius = 1.95f, BottomRadius = 2.7f, Height = 1, RadialSegments = 12 },
            fabric, Vector3.Zero, Vector3.One);
        Part(_forearm, new CylinderMesh { TopRadius = 2.17f, BottomRadius = 2.17f, Height = 0.14f, RadialSegments = 12 },
            plate, new(0, 0.4f, 0), Vector3.One);
    }

    public void Pose(in LedgeMotion grip, Camera3D camera, bool leftWeapon)
    {
        using var sample = VortexArena.Common.Diagnostics.Prof.Sample("view.ledgeHand");
        Vector3 forward = Coords.ToGodot(grip.Inward);
        Vector3 right = forward.Cross(Vector3.Up);
        float side = leftWeapon ? 1f : -1f;
        float edge = 16f * (Mathf.Abs(forward.X) + Mathf.Abs(forward.Z));
        Vector3 hold = Coords.ToGodot(grip.Top) + forward * (edge + 1.5f) + right * (7f * side) - Vector3.Up * 22.6f;
        float plant = Mathf.SmoothStep(0, 0.14f, grip.Progress);
        float release = Mathf.SmoothStep(0.63f, 0.84f, grip.Progress);
        Vector3 palm = hold - (forward * 6f + Vector3.Up * 7f) * (1 - plant + release);
        Vector3 elbow = camera.GlobalPosition + right * (side * 12f) - Vector3.Up * 14f - forward * 3f;
        Vector3 wrist = palm - forward * 2;
        Vector3 arm = wrist - elbow;
        if (arm.LengthSquared() < 0.01f || grip.Progress >= 0.84f) return;
        _thumb.Position = new(-side * 2.4f, -0.3f, -0.3f);
        _thumb.Rotation = new(0, side * 0.55f, 0);
        _palm.GlobalTransform = new(new Basis(right, Vector3.Up, -forward), palm);
        _forearm.GlobalTransform = new(new Basis(new Quaternion(Vector3.Up, arm.Normalized()))
            .ScaledLocal(new(1, arm.Length(), 1)), (wrist + elbow) * 0.5f);
        Visible = true;
    }
}
