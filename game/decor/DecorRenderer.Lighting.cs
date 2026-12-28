using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Decor;
using VortexArena.Game.Vmap;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Vmap;

namespace VortexArena.Game.Decor;

public sealed partial class DecorRenderer
{
    private void ShowSurroundings(Prepared prepared)
    {
        if (prepared.Surroundings is not { } surroundings) return;
        int n = surroundings.Sites.Count;
        var bytes = new byte[surroundings.Rgba.Length*sizeof(float)];
        Buffer.BlockCopy(surroundings.Rgba,0,bytes,0,bytes.Length);
        using var image = Image.CreateFromData(surroundings.Width,surroundings.Width/2*n,false,Image.Format.Rgbaf,bytes);
        image.Convert(Image.Format.Rgbah);
        image.GenerateMipmaps();
        var texture = ImageTexture.CreateFromImage(image);
        var sites = new Vector4[DecorRoomLight.MaxCaptures];
        for (int i=0; i<n; i++)
        {
            var site = surroundings.Sites[i];
            var v = site.Position;
            sites[i] = new Vector4(v.X,v.Y,v.Z,site.Extents.X);
        }
        _surroundings = (texture,sites,n);
        if (_editable) _radianceCapture = surroundings;
        GD.Print($"[MapLighting] {n} radiance strips, {surroundings.Width} texels wide, {(prepared.SurroundingsBaked ? "baked" : "traced")}");
    }

    // Only the screen-space mirror of High needs the engine's own ambient pass.
    private bool OwnAmbient => Enhanced && EnhancedShadows.Forward && _mapLighting.Quality <= 1;

    /// <summary>The engine's constant light, for surfaces that leave it out and add it themselves.</summary>
    private Vector3 AmbientLight()
    {
        if (_targetEnv is not { AmbientLightSource: Godot.Environment.AmbientSource.Color } env) return Vector3.Zero;
        var c = env.AmbientLightColor.SrgbToLinear();
        return new Vector3(c.R,c.G,c.B)*env.AmbientLightEnergy;
    }

    private void PassAmbient()
    {
        if (!OwnAmbient) return;
        var light = AmbientLight();
        foreach (var mat in _surfaceMaterials) mat.SetShaderParameter("own_ambient_light", light);
    }

    /// <summary>Tells a surface how this map's lighting reaches it. Returns true when folded to baked-only shading.</summary>
    private bool LightSurface(ShaderMaterial mat)
    {
        ReflectSurroundings(mat);
        if (!Enhanced || !EnhancedShadows.Forward || _lightingConfig.PreserveOriginalMapLights) return false;
        // Fast: with every light in the bake there is no highlight for the grain of a surface to move,
        // and the room is not mirrored in it. Balanced: also fold materials outside the reach of live
        // world-affecting theme lights and the sun, skipping per-pixel bump and GGX specular while keeping
        // baked irradiance, own_ambient, and decor_radiance room reflections intact.
        bool bakedOnly;
        if (!MirrorsRooms(_mapLighting))
            bakedOnly = _mapLighting.Shadows == 0;
        else if (!_editable && OwnAmbient && _materialBounds.TryGetValue(mat, out var bounds))
            bakedOnly = !DecorRoomLight.MaterialReceivesLiveWorldLight(
                _picture.DirectSun && _picture.SunlitMaterials.Contains(mat),
                bounds.Min, bounds.Max, _picture.WorldLiveLights);
        else
            bakedOnly = false;
        mat.SetShaderParameter("baked_light", bakedOnly);
        if (!OwnAmbient) return bakedOnly;
        mat.SetShaderParameter("own_ambient", true);
        mat.SetShaderParameter("own_ambient_light", AmbientLight());
        return bakedOnly;
    }

    private void ReflectSurroundings(ShaderMaterial mat)
    {
        if (_surroundings is not { } around) return;
        mat.SetShaderParameter("surroundings", around.Texture);
        mat.SetShaderParameter("capture_inv_rows", 1f / Math.Max(1, around.Count));

        // Filter reflection probes to only those whose influence sphere overlaps this material's AABB,
        // cutting per-pixel loop iterations 3-4x (and folding capture_count=0 when out of range) with
        // identical visual results. Skip culling in editor mode where pieces can be dragged across rooms.
        if (!_editable && _materialBounds.TryGetValue(mat, out var bounds))
        {
            var localSites = new Vector4[DecorRoomLight.MaxCaptures];
            var localRows = new float[DecorRoomLight.MaxCaptures];
            int localCount = 0;
            for (int i = 0; i < around.Count; i++)
            {
                Vector4 site = around.Sites[i];
                float reach = site.W * 1.25f;
                float cx = Math.Clamp(site.X, bounds.Min.X, bounds.Max.X);
                float cy = Math.Clamp(site.Y, bounds.Min.Y, bounds.Max.Y);
                float cz = Math.Clamp(site.Z, bounds.Min.Z, bounds.Max.Z);
                float dx = site.X - cx, dy = site.Y - cy, dz = site.Z - cz;
                if (dx * dx + dy * dy + dz * dz <= reach * reach)
                {
                    localSites[localCount] = site;
                    localRows[localCount] = i;
                    localCount++;
                }
            }
            mat.SetShaderParameter("capture_centres", localSites);
            mat.SetShaderParameter("capture_rows", localRows);
            mat.SetShaderParameter("capture_count", localCount);
            return;
        }

        var allRows = new float[DecorRoomLight.MaxCaptures];
        for (int i = 0; i < around.Count; i++) allRows[i] = i;
        mat.SetShaderParameter("capture_centres", around.Sites);
        mat.SetShaderParameter("capture_rows", allRows);
        mat.SetShaderParameter("capture_count", around.Count);
    }

    // Look for a clear route to an actual floor across the room. A steep fixed
    // angle often colours only the narrow lip of the window's own balcony.
    private Vector3 WindowDirection(DecorWindowCast cast, IReadOnlyList<DecorSkinBatch> skins)
    {
        if (_document == null) return Coords.ToGodot(cast.Travel);
        var trace = WorldTrace(_document);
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

    // A caged work light has a few deep vanes and two crossbars.
    // Use the same aperture for the projected light and for suspended
    // dust, including its half-angle. No additional shadow slot is needed.
    private static ImageTexture WorkLightMask()
    {
        const string key = "generated:work-light";
        if (SurfaceLibrary.TryGetValue(key,out var cached) && cached != null) return cached;
        const int size = 128;
        var pixels = new byte[size*size*4];
        for (int y=0;y<size;y++)
        for (int x=0;x<size;x++)
        {
            float u=(x+.5f)/size-.5f, v=(y+.5f)/size-.5f;
            float slot=Math.Abs(MathF.Cos((u+.14f*v)*6*MathF.PI));
            float bar=Math.Abs(Math.Abs(v)-.163f);
            float open=Mathf.SmoothStep(.08f,.37f,slot)*Mathf.SmoothStep(.006f,.021f,bar);
            byte value=(byte)(131+124*open);
            int i=(y*size+x)*4;
            pixels[i]=pixels[i+1]=pixels[i+2]=value;
            pixels[i+3]=255;
        }
        using var image=Image.CreateFromData(size,size,false,Image.Format.Rgba8,pixels);
        image.GenerateMipmaps();
        return SurfaceLibrary[key]=ImageTexture.CreateFromImage(image);
    }

    private void LightMachinery(DecorRoomLight.TaskLight lamp)
    {
        Color tint = _solution?.Joinery switch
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
            SpotRange = DecorRoomLight.MachineLightRange(lamp),
            SpotAngle = 36, SpotAngleAttenuation = .86f, SpotAttenuation = .11f,
            ShadowEnabled = true, ShadowNormalBias = .6f, ShadowBias = .037f,
            ShadowBlur = 1.37f, LightSize = _mapLighting.Quality > 1 ? 3 : 0
        };
        if (EnhancedShadows.Forward && _mapLighting.Quality >= 1 &&
            _solution?.Joinery is "brassworks" or "installation" or "sun_temple" or "deco_tower")
        {
            var aperture=WorkLightMask();
            light.LightProjector=aperture;
            light.LightEnergy*=1.48f;
            var axis=(target-origin).Normalized();
            float length=origin.DistanceTo(target);
            LocalAir(origin,axis,length*.33f,length,new(tint.R,tint.G,tint.B),.00058f,
                aperture,Mathf.Tan(Mathf.DegToRad(light.SpotAngle)));
        }
        _lightsRoot!.AddChild(light);
        light.LookAt(target,Vector3.Up);
        if (_solution?.Joinery is "brassworks" or "stone_keep" or "infernal")
        {
            foreach (var casing in _solution.Pieces)
            {
                if (!casing.AnchorKey.Contains(":pump:",StringComparison.Ordinal) ||
                    System.Numerics.Vector3.DistanceSquared((casing.BoundsMin+casing.BoundsMax)*.5f,lamp.Target) > .01f) continue;
                var outwards = Coords.ToGodot(casing.AnchorNormal).Normalized();
                var axis = (Vector3.Up+outwards*.57f+outwards.Cross(Vector3.Up)*.42f).Normalized();
                var vapour = _solution.Joinery == "brassworks" ? new Vector3(.65f,.81f,.92f) : new Vector3(.71f,.24f,.061f);
                LocalAir(target + outwards*6, axis, 49, 138, vapour,.024f);
                break;
            }
        }
        GD.Print($"[MapLighting] Machine light from {lamp.Origin} to {lamp.Target}");
    }

    private bool ProjectWindow(DecorWindowCast cast, IReadOnlyList<DecorSkinBatch> skins, out System.Numerics.Vector3 spotDirQuake)
    {
        spotDirQuake = System.Numerics.Vector3.Zero;
        bool volcanic = _solution?.Joinery is "infernal", highland = _solution?.Joinery is "stone_keep" or "elder_runic";
        if (!EnhancedShadows.Forward ||
            LoadSurface(cast.Foliage ? "conservatory" : volcanic ? "caldera" : highland ? Valley : "vespers") is not { } image)
            return false;
        var spot = new SpotLight3D
        {
            Name = "ClerestoryLight",
            Position = Coords.ToGodot(cast.Origin),
            LightProjector = image,
            LightColor = volcanic ? new(1f,.54f,.18f) : highland ? new(1f,.88f,.72f) : Colors.White,
            LightEnergy = (cast.Foliage ? 2.43f : highland ? 3.4f : 6.2f)*MathF.Sqrt(_lightingConfig.SunEnergy+.1f),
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
        spotDirQuake = new System.Numerics.Vector3(direction.X, -direction.Z, direction.Y);
        var tint = cast.Foliage ? new Vector3(1.24f,1.03f,.57f)
            : volcanic ? new Vector3(1.16f,.57f,.21f) : highland ? new Vector3(.93f,.88f,.78f) : new Vector3(.89f,.52f,1.26f);
        LocalAir(spot.Position,direction, Math.Clamp(cast.Radius*.116f,52,120),cast.Radius*.49f,
            tint, cast.Foliage ? .00091f : .0024f, image);
        GD.Print($"[MapLighting] Projected window at {cast.Origin} facing {direction} (Y up)");
        return true;
    }
}
