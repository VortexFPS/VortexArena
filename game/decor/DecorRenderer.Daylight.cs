using System.Collections.Generic;
using Godot;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Vmap;

namespace VortexArena.Game.Decor;

public sealed partial class DecorRenderer
{
    // A shadow caster on actual sky apertures filters the directional light,
    // like a cutout between a studio lamp and the set. It never overlays pixels,
    // receives light, affects collision or moves with the camera.
    private const string Skylight = """
        shader_type spatial;
        render_mode cull_disabled, unshaded;
        uniform int roof;
        uniform float phase;
        uniform vec2 ray_slope;
        varying vec2 station;
        float hash(vec2 a) {
            vec3 p = fract(vec3(a.xyx)*vec3(.1031,.103,.0973));
            p += dot(p,p.yzx+33.33);
            return fract((p.x+p.y)*p.z);
        }
        float soft(vec2 a) {
            vec2 p = floor(a), u = smoothstep(vec2(0),vec2(1),fract(a));
            return mix(mix(hash(p),hash(p+vec2(1,0)),u.x),
                       mix(hash(p+vec2(0,1)),hash(p+vec2(1)),u.x),u.y);
        }
        void vertex() {
            // All faces of an irregular sky aperture must agree along a
            // light ray. This also aligns stacked roof brushes without
            // doubling the frequency or density of the grille.
            vec3 world = (MODEL_MATRIX*vec4(VERTEX,1.0)).xyz;
            station = world.xz - ray_slope*world.y;
        }
        void fragment() {
            vec2 p = station;
            if (roof < 3) {
                // Large clearings, then clusters of elliptical leaves.
                p += vec2(phase*.67,phase*1.37);
                vec2 tilted = mat2(vec2(.85,-.527),vec2(.527,.85))*p;
                float mass = soft(tilted/248.)*.56 + soft(tilted/79.)*.44;
                // Two offset canopies with jittered leaf centres and independent
                // rotations. Look across cell boundaries so neighbouring sprays
                // can overlap without a straight cut along the grid.
                bool shade = false;
                vec2 curve = vec2(soft(p/90.),soft(p/132.+17.))-.5;
                vec2 st = (tilted+curve*31.)/(roof==1 ? 17. : 23.);
                for (int k=0;k<2;k++) {
                    st = mat2(vec2(.74,-.67),vec2(.67,.74))*st*1.23+vec2(33,11);
                    vec2 tile = floor(st);
                    for (int j=-1;j<=1;j++) {
                        for (int i=-1;i<=1;i++) {
                            vec2 id = tile+vec2(float(i),float(j));
                            float bud = hash(id);
                            if (mass+.24*(bud-.5)<(roof==1 ? .625 : .52)+float(k)*.045) continue;
                            vec2 v = st-id-.11-.78*vec2(hash(id+53.),hash(id-15.));
                            float angle = hash(id+19.)*6.283185 + curve.x;
                            vec2 dir = vec2(cos(angle),sin(angle));
                            vec2 q = vec2(dot(v,dir),dot(v,vec2(-dir.y,dir.x)));
                            q /= .36+.43*hash(id-93.);
                            q.y += .12*q.x*q.x;
                            if (roof==1) {
                                // Five broad lobes on a maple, tapering to a petiole.
                                float rim = .65+.25*cos(5.*atan(q.y,q.x+.0001));
                                shade = shade || dot(q,q) < rim*rim;
                            } else {
                                float width = .37-.12*q.x;
                                shade = shade || q.x*q.x+q.y*q.y/(width*width)<1.;
                            }
                        }
                    }
                    if (shade) break;
                }
                if (!shade) discard;
            } else {
                // A truss and intermittent banks of slats. Full openings in
                // alternate bays keep the shadow legible at eye height.
                p += vec2(.31,.77)*phase;
                vec2 span = vec2(241.,318.);
                vec2 grid = p/span;
                vec2 edge = abs(fract(grid+.5)-.5)*span;
                float distance_to_beam = min(edge.x,edge.y);
                bool rail = distance_to_beam < 7.5;
                float slat = abs(fract((p.x+.39*p.y)/44.+.5)-.5)*44.;
                bool louvre = hash(floor(grid)) > .24 && slat<6.5 && edge.y>9.;
                if (!(rail || louvre)) discard;
            }
            ALBEDO = vec3(.04);
        }
        """;

    private void FilterSkylights(System.Numerics.Vector3 travel)
    {
        if (_document == null || _mapLighting.Quality == 0 || !EnhancedShadows.Forward) return;
        var roof = _solution?.ThemeId switch
        {
            "dojo" => 1,
            "canopy_lab" or "jungle_ruin" => 2,
            "brassworks" or "foundry" or "installation" or "orbital_station" or "sun_temple" or "hive" => 3,
            _ => 0
        };
        if (roof == 0 || _document.Decor.Recipe.KeepCustomTextures) return;
        bool project = roof == 3 && Mathf.Abs(travel.Y) > .14f;
        var points = new List<Vector3>();
        var indices = new List<int>();
        foreach (var b in _document.Brushes)
        {
            if (points.Count >= 8192) break;
            for (int i=0; i<b.Faces.Count; i++)
            {
                var side = b.Faces[i];
                if ((side.SurfaceFlags & VmapGeometryBuilder.SurfaceSky) == 0) continue;
                if (project)
                {
                    var normal = Coords.ToGodot(side.Plane.Normal);
                    if (normal.Dot(new Vector3(travel.X,travel.Y,travel.Z)) < .025f) continue;
                }
                else if (side.Plane.Normal.Z > -.72f) continue;
                var winding = VmapWinding.BuildFaceWinding(b,i);
                if (winding.Length < 3) continue;
                int first = points.Count;
                foreach (var v in winding) points.Add(Coords.ToGodot(v));
                for (int j=2; j<winding.Length; ++j)
                {
                    indices.Add(first);
                    indices.Add(first+j-1);
                    indices.Add(first+j);
                }
            }
        }
        if (indices.Count == 0) return;
        using var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = points.ToArray();
        arrays[(int)Mesh.ArrayType.Index] = indices.ToArray();
        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles,arrays);
        var mat = new ShaderMaterial { Shader = new Shader { Code = Skylight } };
        mat.SetShaderParameter("roof",roof);
        mat.SetShaderParameter("ray_slope",project ? new Vector2(travel.X,travel.Z)/travel.Y : Vector2.Zero);
        mat.SetShaderParameter("phase",(float)(_solution!.Seed & 1023));
        _lightsRoot!.AddChild(new MeshInstance3D
        {
            Name="SkylightFilter", Mesh=mesh, MaterialOverride=mat, Layers=EditorLighting.WorldLayerMask,
            CastShadow=GeometryInstance3D.ShadowCastingSetting.ShadowsOnly, GIMode=GeometryInstance3D.GIModeEnum.Disabled
        });
    }
}
