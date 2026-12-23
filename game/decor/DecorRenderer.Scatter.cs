using System;
using System.Linq;
using Godot;
using VortexArena.Decor;
using VortexArena.Game.Vmap;

namespace VortexArena.Game.Decor;

public sealed partial class DecorRenderer
{
    // Keep contact independent of the shadow cascade and screen-space effects.
    // No light, collision body or scene node is allocated per fragment.
    private const string ScatterShadow = """
        shader_type spatial;
        render_mode unshaded, blend_mix, depth_draw_never, cull_disabled, shadows_disabled;
        uniform sampler2D footprints : filter_linear, repeat_disable;
        uniform bool windblown;
        varying vec2 site;
        varying vec2 pad_uv;
        uniform bool split_wipe_enabled;
        uniform float split_wipe_x;
        uniform bool cutaway_enabled;
        uniform float cutaway_y_max;
        varying float elevation;
        void vertex() {
            vec3 pos = (MODEL_MATRIX * vec4(VERTEX,1.0)).xyz;
            elevation = pos.y;
            site = pos.xz;
            pad_uv = UV2;
        }
        void fragment() {
            if ((split_wipe_enabled && FRAGCOORD.x < VIEWPORT_SIZE.x * split_wipe_x)
                || (cutaway_enabled && elevation > cutaway_y_max)) discard;
            ALBEDO = vec3(.002);
            float base = texture(footprints, UV).r;
            float weight = base*.91;
            if (windblown) {
                vec2 f = 2.*abs(pad_uv-.5);
                float fade = 1.-smoothstep(.65,.995,max(f.x,f.y));
                float wobble = sin(dot(site,vec2(.31,.22)))+sin(dot(site,vec2(.053,.36)));
                float wave = dot(site,vec2(.4,1.47))+.73*wobble;
                float ripple = cos(wave)*(1.-smoothstep(.72,2.7,fwidth(wave)));
                float lee = clamp(1.-length(f*vec2(.85,.88))+.15*wobble,.0,1.);
                float dust = fade*smoothstep(.04,.83,lee);
                ALBEDO = mix(vec3(.002),vec3(.21,.129,.048)*(.83+.09*ripple),1.-smoothstep(.01,.26,base));
                weight = max(weight,.33*dust);
            }
            ALPHA = weight * (1.0 - smoothstep(240.0,740.0,length(VERTEX)));
        }
        """;

    private void BuildScatterContacts(DecorSolution solution)
    {
        const int size = DecorScatterContact.Size;
        const float pad = DecorScatterContact.Margin;
        if (!GodotObject.IsInstanceValid(_scatter.Node) || _scatter.Node.GetParent() == null)
        {
            _scatter = new RoomKit(new Node3D { Name = "DecorScatterContacts" });
            _piecesRoot!.AddChild(_scatter.Node);
        }
        var clusters = solution.Pieces.Where(p => DecorKitGeometry.IsScatterProp(p.ProfileOrModuleId) && !p.Mesh.IsEmpty);
        Shader? shader = null;
        foreach (var group in clusters.Chunk(256))
        {
            int cols = (int)Math.Ceiling(Math.Sqrt(group.Length));
            int stride = size * cols;
            var pixels = new byte[stride * stride];
            var points = new Vector3[group.Length * 4];
            var owners = new string[group.Length];
            var uvs = new Vector2[points.Length];
            bool windblown = solution.ThemeId is "sun_temple" or "salt_palace";
            var seats = windblown ? new Vector2[points.Length] : null;
            var indices = new int[group.Length * 6];
            for (int i = 0; i < group.Length; i++)
            {
                var mesh = group[i].Mesh;
                owners[i] = group[i].PieceId;
                int x = i % cols, y = i / cols;
                DecorScatterContact.Rasterize(mesh, pixels.AsSpan((y * stride + x) * size), stride);
                var lo = mesh.BoundsMin;
                var hi = mesh.BoundsMax;
                float h = lo.Z + DecorSurfaceSkinBuilder.DefaultNormalOffset + .011f;
                int start = 4 * i;
                for (int j = 0; j < 4; j++)
                {
                    int u = j & 1, v = j >> 1;
                    points[start + j] = new Vector3(u == 0 ? lo.X - pad : hi.X + pad, h,
                        v == 0 ? -lo.Y + pad : -hi.Y - pad);
                    uvs[start + j] = new Vector2(x + u, y + v) / cols;
                    if (seats != null && group[i].ProfileOrModuleId == "rubble_fan")
                        seats[start + j] = new Vector2(u,v);
                }
                int k = i * 6;
                indices[k] = start;
                indices[k + 1] = indices[k + 3] = start + 2;
                indices[k + 2] = indices[k + 5] = start + 1;
                indices[k + 4] = start + 3;
            }
            using var img = Image.CreateFromData(stride, stride, false, Image.Format.R8, pixels);
            var mat = new ShaderMaterial { Shader = shader ??= new Shader { Code = ScatterShadow } };
            mat.SetShaderParameter("footprints", ImageTexture.CreateFromImage(img));
            mat.SetShaderParameter("windblown",windblown);
            _activeMaterials.Add(mat);
            _scatter.Materials.Add(mat);
            using var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = points;
            arrays[(int)Mesh.ArrayType.TexUV] = uvs;
            if (seats != null) arrays[(int)Mesh.ArrayType.TexUV2] = seats;
            arrays[(int)Mesh.ArrayType.Index] = indices;
            var surface = new ArrayMesh();
            surface.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
            for (int i = 0; i < owners.Length; i++) _scatter.Drawn.Add((owners[i], surface, i * 4, 4));
            var instance = new MeshInstance3D
            {
                Name = "FloorContact", Mesh = surface, MaterialOverride = mat,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                GIMode = GeometryInstance3D.GIModeEnum.Disabled,
            };
            if (Enhanced) instance.Layers = EditorLighting.WorldLayerMask;
            _scatter.Node.AddChild(instance);
        }
    }
}
