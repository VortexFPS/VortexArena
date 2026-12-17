using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Decor;
using VortexArena.Game.Vmap;
using VortexArena.Formats.Lighting;

namespace VortexArena.Game.Decor;

public sealed partial class DecorRenderer
{
    private void CaptureSurroundings(IReadOnlyList<DecorSkinBatch> skins)
    {
        if (!Enhanced || !EnhancedShadows.Forward || _lightingConfig.PreserveOriginalMapLights || _solution == null) return;
        var surroundings = DecorRadiance.Build(skins,_solution,_mapLighting.Quality);
        if (surroundings == null) return;
        int n = surroundings.Sites.Count;
        var bytes = new byte[surroundings.Rgba.Length*sizeof(float)];
        Buffer.BlockCopy(surroundings.Rgba,0,bytes,0,bytes.Length);
        using var image = Image.CreateFromData(surroundings.Width,surroundings.Width/2*n,false,Image.Format.Rgbaf,bytes);
        image.Convert(Image.Format.Rgbah);
        image.GenerateMipmaps();
        var texture = ImageTexture.CreateFromImage(image);
        var sites = new Vector4[5];
        for (int i=0; i<n; i++)
        {
            var site = surroundings.Sites[i];
            var v = site.Position;
            sites[i] = new Vector4(v.X,v.Y,v.Z,site.Extents.X);
        }
        foreach (var mat in _surfaceMaterials)
        {
            mat.SetShaderParameter("surroundings",texture);
            mat.SetShaderParameter("capture_centres",sites);
            mat.SetShaderParameter("capture_count",n);
        }
        GD.Print($"[MapLighting] {n} radiance strips, {surroundings.Width} texels wide");
    }

    private readonly List<ShaderMaterial> _surfaceMaterials = new();

    // Look for a clear route to an actual floor across the room. A steep fixed
    // angle often colours only the narrow lip of the window's own balcony.
    private Vector3 WindowDirection(DecorWindowCast cast, IReadOnlyList<DecorSkinBatch> skins)
    {
        if (_document == null) return Coords.ToGodot(cast.Travel);
        var trace = _airTrace ??= new LightTrace(LightTrace.World(_document));
        Vector3 best = Coords.ToGodot(cast.Travel);
        Vector3 axis = best;
        float high = 0;
        foreach (var page in skins)
        {
            if (page.Runs[0].SurfaceRole is not (SurfaceRole.Floor or SurfaceRole.Ramp)) continue;
            var m = page.Skin;
            for (int j=0; j+2<m.Indices.Count; j+=3)
            {
                var a = m.VerticesQuake[m.Indices[j]];
                var b = m.VerticesQuake[m.Indices[j+1]];
                var c = m.VerticesQuake[m.Indices[j+2]];
                float area = Math.Abs(System.Numerics.Vector3.Cross(b-a,c-a).Z);
                if (area<4800) continue;
                var delta = (a+b+c)/3-cast.Origin;
                float length = delta.Length();
                if (length<240 || length>cast.Radius*.84f) continue;
                var ray = delta/length;
                var dir = Coords.ToGodot(ray);
                if (dir.Y>-.27f || dir.Dot(axis)<.68f) continue;
                float score = MathF.Sqrt(MathF.Min(130000,area))*dir.Dot(axis)*(1.23f+dir.Y);
                if (score<=high || trace.Blocked(cast.Origin,ray,length-2)) continue;
                high = score;
                best = dir;
            }
        }
        return best;
    }

    private void LightMachinery(DecorRoomLight.TaskLight lamp)
    {
        Color tint = _solution?.ThemeId switch
        {
            "sun_temple" or "deco_tower" => new(1,.81f,.51f),
            "stone_keep" or "infernal" => new(1,.48f,.21f),
            "brassworks" => new(.85f,.95f,1),
            _ => new(.59f,.79f,1)
        };
        var origin = Coords.ToGodot(lamp.Origin);
        var target = Coords.ToGodot(lamp.Target);
        var light = new SpotLight3D
        {
            Name = "MachineLight", Position = origin, LightColor = tint,
            LightSpecular = .33f, LightEnergy = 1.68f, LightVolumetricFogEnergy = 9,
            SpotRange = Math.Clamp(origin.DistanceTo(target)*2.42f,420,800),
            SpotAngle = 36, SpotAngleAttenuation = .86f, SpotAttenuation = .11f,
            ShadowEnabled = true, ShadowNormalBias = .6f, ShadowBias = .037f,
            ShadowBlur = 1.37f, LightSize = 3
        };
        _lightsRoot!.AddChild(light);
        light.LookAt(target,Vector3.Up);
        if (_solution?.ThemeId is "brassworks" or "stone_keep" or "infernal")
        {
            foreach (var casing in _solution.Pieces)
            {
                if (!casing.AnchorKey.Contains(":pump:",StringComparison.Ordinal) ||
                    System.Numerics.Vector3.DistanceSquared((casing.BoundsMin+casing.BoundsMax)*.5f,lamp.Target) > .01f) continue;
                var outwards = Coords.ToGodot(casing.AnchorNormal).Normalized();
                var axis = (Vector3.Up+outwards*.57f+outwards.Cross(Vector3.Up)*.42f).Normalized();
                var vapour = _solution.ThemeId == "brassworks" ? new Vector3(.65f,.81f,.92f) : new Vector3(.71f,.24f,.061f);
                LocalAir(target + outwards*6, axis, 49, 138, vapour,.024f);
                break;
            }
        }
        GD.Print($"[MapLighting] Machine light from {lamp.Origin} to {lamp.Target}");
    }

    private bool ProjectWindow(DecorWindowCast cast, IReadOnlyList<DecorSkinBatch> skins)
    {
        bool volcanic = _solution?.ThemeId is "stone_keep" or "infernal" or "elder_runic";
        if (!EnhancedShadows.Forward ||
            LoadSurface(cast.Foliage ? "conservatory" : volcanic ? "caldera" : "vespers") is not { } image)
            return false;
        var spot = new SpotLight3D
        {
            Name = "ClerestoryLight",
            Position = Coords.ToGodot(cast.Origin),
            LightProjector = image,
            LightColor = _solution?.ThemeId is "stone_keep" or "infernal" ? new(1f,.54f,.18f) : Colors.White,
            LightEnergy = (cast.Foliage ? 2.43f : 6.2f)*MathF.Sqrt(_lightingConfig.SunEnergy+.1f),
            LightSpecular = .41f,
            LightVolumetricFogEnergy = 3.6f,
            SpotRange = cast.Radius,
            SpotAngle = 40,
            SpotAngleAttenuation = .74f,
            SpotAttenuation = .027f,
            ShadowEnabled = true,
            ShadowNormalBias = .64f,
            ShadowBias = .056f,
            ShadowBlur = 1.35f
        };
        _lightsRoot!.AddChild(spot);
        var direction = WindowDirection(cast,skins);
        spot.LookAt(spot.GlobalPosition + direction,Vector3.Up);
        var tint = cast.Foliage ? new Vector3(1.24f,1.03f,.57f)
            : volcanic ? new Vector3(1.16f,.57f,.21f) : new Vector3(.89f,.52f,1.26f);
        LocalAir(spot.Position,direction, Math.Clamp(cast.Radius*.116f,52,120),cast.Radius*.49f,
            tint, cast.Foliage ? .00149f : .0028f, image);
        GD.Print($"[MapLighting] Projected window at {cast.Origin} facing {direction} (Y up)");
        return true;
    }
}
