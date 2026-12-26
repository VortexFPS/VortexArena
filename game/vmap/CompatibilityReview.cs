#if DEBUG
using System;
using System.IO;
using System.Linq;
using Godot;
using VortexArena.Formats.Bsp;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Vfs;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Loaders;

namespace VortexArena.Game.Vmap;

/// <summary>Independent stock and packaged world renders. Two viewports share a
/// frame clock, never a scene, so animated materials cannot skew the difference.</summary>
public partial class CompatibilityReview : Node
{
    public override async void _Ready()
    {
        try
        {
            if (OS.GetCmdlineUserArgs() is not [var map, var path, var output] || map != Path.GetFileName(map))
                throw new ArgumentException("Expected map name, compiled .vmap and output directory.");
            Directory.CreateDirectory(output);
            using var files = new VirtualFileSystem();
            files.MountContentRoot(DataPaths.Resolve("res://data"));
            var assets = new AssetLoader(files);
            Client.NativeColour.ApplyAtBoot(assets.Assets);
            var stock = assets.ReadBsp($"maps/{map}.bsp") ?? throw new InvalidDataException(map);
            var doc = VmapPackage.Read(path);
            var hash = VmapBuildCache.ComputeDocumentHash(doc);
            if (!VmapBuildCache.TryLoadBaked(VmapBuildCache.CacheDirFor(path), hash, out var cache, out var reason))
                throw new InvalidDataException(reason);
            var compiled = CompiledLight.Load(doc, cache, hash).World;
            WorldTint.ApplyWorldspawn(stock);
            var a = Scene(stock);
            var b = Scene(compiled);
            var poses = MapLoader.SpawnPoints(stock).ToArray();
            if (poses.Length == 0) throw new InvalidDataException("No spawn camera.");
            int differences = 0;
            foreach (int index in new[] { 0, poses.Length / 2, poses.Length - 1 }.Distinct())
            {
                var (_, origin, angle) = poses[index];
                float yaw = Mathf.DegToRad(angle);
                a.camera.Position = new(origin.X, origin.Z + 22, -origin.Y);
                a.camera.LookAt(a.camera.Position + new Vector3(Mathf.Cos(yaw), -.08f, -Mathf.Sin(yaw)));
                b.camera.Transform = a.camera.Transform;
                for (int i = 0; i < 4; i++)
                    await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
                using var reference = a.view.GetTexture().GetImage();
                using var actual = b.view.GetTexture().GetImage();
                byte[] left = Save(reference, "stock"), right = Save(actual, "compiled");
                if (left.Length != right.Length || left.Length != 800 * 450 * 3 || left.Max() - left.Min() < 32)
                    throw new InvalidDataException("Empty, uniform or inconsistent frames.");
                int pixels = 0, maximum = 0;
                long error = 0;
                for (int i = 0; i < left.Length; i += 3)
                {
                    int peak = 0;
                    for (int channel = i; channel < i + 3; channel++)
                    {
                        int delta = Math.Abs(left[channel] - right[channel]);
                        peak = Math.Max(peak, delta);
                        error += delta;
                    }
                    if (peak > 0) pixels++;
                    maximum = Math.Max(maximum, peak);
                }
                GD.Print($"[Compatibility] {map} spawn={index} differentPixels={pixels}/360000 max={maximum} absoluteRgbSum={error}");
                differences += pixels;

                byte[] Save(Image frame, string kind)
                {
                    frame.Convert(Image.Format.Rgb8);
                    string filename = Path.Combine(output, $"{map}-{index}-{kind}.png");
                    if (frame.SavePng(filename) != Error.Ok) throw new IOException(filename);
                    return frame.GetData();
                }
            }
            GetTree().Quit(differences == 0 ? 0 : 1);

            (SubViewport view, Camera3D camera) Scene(BspData world)
            {
                var view = new SubViewport
                {
                    Size = new(800, 450), OwnWorld3D = true,
                    RenderTargetUpdateMode = SubViewport.UpdateMode.Always,
                };
                AddChild(view);
                var env = new Godot.Environment
                {
                    BackgroundMode = Godot.Environment.BGMode.Color, BackgroundColor = new Color(.05f, .07f, .1f),
                };
                Client.NativeColour.ApplyEnvironment(env);
                view.AddChild(new WorldEnvironment { Environment = env });
                var camera = new Camera3D { Near = 2, Far = 32000, Fov = 76 };
                view.AddChild(camera);
                view.AddChild(MapLoader.BuildMap(world, assets.Assets, map));
                return (view, camera);
            }
        }
        catch (Exception e)
        {
            GD.PrintErr(e);
            GetTree().Quit(2);
        }
    }
}
#endif
