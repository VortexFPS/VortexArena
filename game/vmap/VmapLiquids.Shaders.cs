namespace VortexArena.Game.Vmap;

public static partial class VmapLiquids
{
    // Shared by every liquid pass. All arithmetic is in linear light; `lin` and
    // `show` convert at the edges because the 3D buffer holds display values
    // under native colour (see DisplayFramebuffer).
    private const string Common = """
        uniform sampler2D ripples : filter_linear_mipmap_anisotropic, repeat_enable;
        uniform sampler2D caustics : filter_linear_mipmap_anisotropic, repeat_enable;
        uniform vec3 body = vec3(.018,.115,.135);
        uniform vec3 absorb = vec3(.0088,.0026,.0021);
        uniform vec3 sun_way = vec3(.32,0.,.21);
        uniform float murk = 1.;

        vec3 lin(vec3 c) { return dp_framebuffer > .5 || OUTPUT_IS_SRGB ? dp_linear(max(c,vec3(0.))) : c; }
        vec3 show(vec3 c) { return dp_framebuffer > .5 && !OUTPUT_IS_SRGB ? dp_display(max(c,vec3(0.))) : c; }
        // Two layers that drift apart and keep only what they share: bright
        // threads that split and join the way refracted light does.
        vec3 web(vec2 p, float lod) {
            vec3 a = textureLod(caustics, p/211. + TIME*vec2(.021,.013), lod).rgb;
            vec3 b = textureLod(caustics, mat2(vec2(.8,.6),vec2(-.6,.8))*p/163. - TIME*vec2(.017,.023), lod).rgb;
            return min(a,b)*4.;
        }
        """;

    // The surface itself. The scene behind it is read once, bent by the ripples
    // and tinted by the length of the path through the liquid. Light that the
    // ripples focus is painted on whatever lies below, so it follows floors,
    // steps and walls without any projector or second render of the world.
    private const string SurfaceCode = """
        shader_type spatial;
        render_mode unshaded, cull_disabled, depth_draw_never, shadows_disabled;
        #include_common
        uniform sampler2D scene : hint_screen_texture, filter_linear_mipmap, repeat_disable;
        uniform sampler2D scene_depth : hint_depth_texture, filter_nearest, repeat_disable;
        uniform sampler2D film : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
        uniform float film_strength = 0.;
        uniform float glow = 0.;
        uniform float chop = 1.;
        uniform float foam = 1.;
        uniform vec3 sun_colour = vec3(0.);
        uniform vec4 falls[4];
        uniform int fall_count = 0;
        varying vec3 wpos;
        varying vec3 wnrm;

        void vertex() {
            wpos = (MODEL_MATRIX*vec4(VERTEX,1.)).xyz;
            wnrm = normalize(mat3(MODEL_MATRIX)*NORMAL);
        }
        vec3 unproject(vec2 uv, float d, mat4 inv) {
            vec4 v = inv*vec4(uv*2.-1.,d,1.);
            return v.xyz/max(v.w,.0000001);
        }
        float depth_z(float d, mat4 inv) {
            return (inv[2].z*d+inv[3].z)/max(inv[2].w*d+inv[3].w,.0000001);
        }
        vec2 screen_of(vec3 view, mat4 proj) {
            vec4 c = proj*vec4(view,1.);
            return c.xy/max(c.w,.0001)*.5+.5;
        }
        float inside(vec2 uv) {
            vec2 e = min(uv,1.-uv);
            return smoothstep(0.,.12,min(e.x,e.y));
        }
        void fragment() {
            vec3 eye = CAMERA_POSITION_WORLD;
            vec3 ray = wpos-eye;
            float dist = length(ray);
            ray /= max(dist,.001);
            vec3 n = normalize(wnrm);
            bool level = abs(n.y) > .7;
            bool under = dot(ray,n) > 0.;
            vec3 side = level ? vec3(1.,0.,0.) : normalize(vec3(n.z,0.,-n.x));
            vec3 down = cross(side,n);

            // Three scales of ripple. Mip levels flatten them far away, where
            // they would only shimmer.
            vec2 p = vec2(dot(wpos,side),dot(wpos,down));
            vec2 slide = level ? vec2(0.) : vec2(0.,-TIME*36.);
            vec4 r1 = texture(ripples,(p+slide)/431.+TIME*vec2(.011,.017));
            vec4 r2 = texture(ripples,mat2(vec2(.8,.6),vec2(-.6,.8))*(p+slide)/173.-TIME*vec2(.031,.019));
            vec4 r3 = texture(ripples,mat2(vec2(.28,-.96),vec2(.96,.28))*(p+slide)/67.+TIME*vec2(.052,-.047));
            vec2 slope = r1.xy*.42+r2.xy*.38+r3.xy*.22;
            float churn = 0.;
            for (int i=0;i<fall_count;i++) {
                vec2 a = falls[i].xy, b = falls[i].zw;
                vec2 ab = b-a;
                float t = clamp(dot(wpos.xz-a,ab)/max(dot(ab,ab),1.),0.,1.);
                float away = length(wpos.xz-a-ab*t);
                churn = max(churn,exp(-away/58.));
                float ring = sin(away*.115-TIME*6.)*exp(-away/210.);
                slope += normalize(wpos.xz-a-ab*t+.001)*ring*.75;
            }
            slope *= 1.+churn*2.2;
            vec3 up = under ? -n : n;
            vec3 wave = normalize(up-(side*slope.x+down*slope.y)*.105*chop);

            mat4 inv = INV_PROJECTION_MATRIX;
            mat4 proj = PROJECTION_MATRIX;
            mat3 to_view = mat3(VIEW_MATRIX);
            vec3 ray_view = to_view*ray;
            float here = -VERTEX.z;
            vec3 ambient = min(lin(textureLod(scene,SCREEN_UV,6.).rgb),vec3(1.4));
            // Deep water keeps a little light of its own where the room gives it none.
            float light = clamp(dot(ambient,vec3(.3,.55,.15))*1.5,.3,1.25);
            vec3 air = mix(vec3(light),ambient*1.35,.45);

            vec3 colour;
            if (under) {
                // From below: the world above squeezed into a bright window,
                // and total reflection of the deep outside it.
                float c = dot(-ray,wave);
                float bend = 1.-1.769*(1.-c*c);
                vec3 above = refract(ray,wave,1.33);
                vec2 uv = screen_of(VERTEX+to_view*mix(ray,above,.6)*170.,proj);
                uv = clamp(uv,vec2(.01),vec2(.99));
                vec3 world = lin(textureLod(scene,uv,0.).rgb);
                vec3 deep = body*(air+.12)*1.5*(.75+.5*r1.z);
                colour = mix(deep,world,smoothstep(0.,.32,bend)*.93);
                colour += max(web(wpos.xz,1.5)-.3,vec3(0.))*(air+.1)*body*4.;
                vec3 through = exp(-absorb*murk*dist);
                colour = mix(body*air,colour,through);
            } else {
                vec2 uv = SCREEN_UV;
                vec3 floor_at = unproject(uv,textureLod(scene_depth,uv,0.).r,inv);
                float path = max(0.,length(floor_at)-dist);
                float reach = min(path,150.);
                // Only what the ripples add to the bend: the steady part would
                // shift the whole floor and run out of picture at the edges.
                vec3 bent = refract(ray,wave,.752)-refract(ray,up,.752);
                vec2 shift = screen_of(VERTEX+(ray_view+to_view*bent*1.15)*reach,proj)-SCREEN_UV;
                shift *= min(1.,.034/max(length(shift),.0001));
                vec2 at = SCREEN_UV+shift*inside(SCREEN_UV);
                vec3 found = unproject(at,textureLod(scene_depth,at,0.).r,inv);
                // Never pick up something that stands in front of the water.
                if (min(at.x,at.y)>0. && max(at.x,at.y)<1. && -found.z>here-1.) {
                    uv = at;
                    floor_at = found;
                    path = max(0.,length(found)-dist);
                }
                vec3 ground = (INV_VIEW_MATRIX*vec4(floor_at,1.)).xyz;
                float deep = level ? max(0.,wpos.y-ground.y) : path*.5;
                vec3 seen = lin(textureLod(scene,uv,0.).rgb);
                if (level) {
                    vec2 q = ground.xz+sun_way.xz*deep;
                    float focus = smoothstep(0.,14.,deep)*exp(-deep/640.)*exp(-dist/4200.);
                    float lod = clamp(log2(max(dist,1.)/520.),0.,5.);
                    vec3 caust = web(q,lod);
                    seen *= max(vec3(.42),1.+focus*(caust-.42)*2.3);
                    seen += air*max(caust-.62,vec3(0.))*focus*.055;
                }
                vec3 through = exp(-absorb*murk*(path+.55*deep));
                float veil = 1.-exp(-dot(absorb,vec3(.12,.44,.44))*murk*path*1.7);
                colour = seen*through+body*air*veil;

                // A film of the map's own picture: slime scum, tinted water.
                if (film_strength > 0.) {
                    vec2 f = p/340.+slope*.035;
                    vec3 scum = mix(texture(film,f+TIME*vec2(.013,.009)).rgb,texture(film,f*1.7-TIME*vec2(.011,.016)).rgb,.42);
                    colour = mix(colour,scum*(air+glow),film_strength*(.62+.38*r1.z));
                    colour += scum*scum*glow*(.7+.3*sin(TIME*.9+r1.z*5.));
                }

                // Reflection: march the depth buffer, then fall back to a
                // blurred look at the same direction.
                vec3 mirror = reflect(ray,wave);
                if (level) mirror.y = abs(mirror.y)+.01;
                vec3 go = to_view*mirror;
                float facing = clamp(dot(-ray,wave),0.,1.);
                float fresnel = .025+.9*pow(1.-facing,4.6);
                vec3 glass = vec3(0.);
                if (fresnel > .03) {
                    float span = 9.+here*.012;
                    vec3 at_view = VERTEX+go*span*fract(52.9829189*fract(dot(FRAGCOORD.xy,vec2(.06711056,.00583715))));
                    float hit = 0.;
                    vec2 hit_uv = vec2(0.);
                    for (int i=0;i<STEPS;i++) {
                        at_view += go*span;
                        if (at_view.z > -4.) break;
                        vec2 s = screen_of(at_view,proj);
                        if (min(s.x,s.y)<0. || max(s.x,s.y)>1.) break;
                        float gap = -at_view.z+depth_z(textureLod(scene_depth,s,0.).r,inv);
                        if (gap > 0. && gap < span*2.4+6.) {
                            vec3 lo = at_view-go*span, hi = at_view;
                            for (int k=0;k<3;k++) {
                                vec3 mid = (lo+hi)*.5;
                                vec2 m = screen_of(mid,proj);
                                if (-mid.z+depth_z(textureLod(scene_depth,m,0.).r,inv) > 0.) hi = mid; else lo = mid;
                            }
                            hit_uv = screen_of(hi,proj);
                            hit = inside(hit_uv);
                            break;
                        }
                        span *= 1.31;
                    }
                    vec2 far_uv = screen_of(VERTEX+go*30000.,proj);
                    bool ahead = go.z < -.02;
                    vec2 near_uv = ahead ? clamp(far_uv,vec2(.04),vec2(.96)) : vec2(SCREEN_UV.x,.06);
                    bool open = ahead && inside(far_uv) > 0. && textureLod(scene_depth,far_uv,0.).r <= 0.;
                    vec3 vague = lin(textureLod(scene,near_uv,open ? 1. : 4.6).rgb);
                    glass = mix(vague,lin(textureLod(scene,hit_uv,.6).rgb),hit);
                    if (open) glass += sun_colour*pow(max(dot(mirror,normalize(vec3(sun_way.x,1.,sun_way.z))),0.),700.)*9.*(1.-hit);
                }
                colour = mix(colour,glass,fresnel);

                // A thin broken line of foam where the liquid meets the shore,
                // and a boil under every fall.
                float shore = 1.-smoothstep(0.,7.+5.*r1.z,level ? min(path,deep*2.2+1.5) : path);
                float froth = smoothstep(.25,.95,r3.w+.35*r2.w-.15);
                float white = foam*(shore*(.08+.42*froth)+smoothstep(.12,.75,churn*(.35+froth))*.95);
                colour = mix(colour,min(air*1.9+.02,vec3(1.1))*vec3(.82,.93,1.)+glow*body,clamp(white,0.,.92)*exp(-dist/3000.));
            }
            // Upright still water is the skin of a teleporter. It shines in its
            // own hue, so that it reads as a way through from across a hall.
            if (!level && film_strength <= 0.) {
                vec3 hue = body/max(max(body.r,max(body.g,body.b)),.0001);
                float lod = clamp(log2(max(dist,1.)/420.),0.,5.);
                vec3 threads = web(p*1.5+slide+slope*26.,lod);
                colour = colour*.5+hue*(.05+.05*r1.z)+(hue*.93+.07)*max(threads-.4,vec3(0.))*.5;
            }
            ALBEDO = show(colour);
        }
        """;

    // A falling sheet, drawn with the map's own texture coordinates because the
    // sheets curve. Long streaks at two speeds, clear between them, white where
    // they bunch.
    private const string FallCode = """
        shader_type spatial;
        render_mode unshaded, cull_disabled, depth_draw_never, shadows_disabled;
        #include_common
        uniform sampler2D scene : hint_screen_texture, filter_linear_mipmap, repeat_disable;
        uniform sampler2D scene_depth : hint_depth_texture, filter_nearest, repeat_disable;
        uniform vec2 flow = vec2(0.,1.);
        uniform vec2 weave = vec2(256.,256.);
        uniform float glow = 0.;
        void fragment() {
            // Position on the sheet in map units: x across, y down the fall.
            vec2 at = UV*weave;
            vec2 along = normalize(flow);
            vec2 uv = vec2(dot(at,vec2(along.y,-along.x)),dot(at,along));
            float drift = texture(ripples,vec2(uv.x/900.,uv.y/1500.-TIME*.11)).z;
            uv.x += drift*15.;
            // Water breaks up as it speeds up, so the finer threads fall faster.
            vec4 a = texture(ripples,vec2(uv.x/310.,uv.y/1650.-TIME*.24));
            vec4 b = texture(ripples,vec2(uv.x/128.+.37,uv.y/880.-TIME*.55));
            vec4 c = texture(ripples,vec2(uv.x/53.+.11,uv.y/520.-TIME*1.05));
            vec4 e = texture(ripples,vec2(uv.x/71.+.63,uv.y/300.-TIME*1.7));
            float thick = clamp(.52+.16*a.x+.15*b.x+.1*c.x,0.,1.);
            float threads = smoothstep(.12,1.05,.5+.17*b.x+.21*c.x+.12*e.x);
            float white = clamp(.10+1.05*threads*(.25+.75*thick)+.45*smoothstep(.5,.95,e.w)*thick,0.,.95);
            vec2 bend = vec2(a.x*.6+b.x*.5,a.y*.2)*.014*clamp(420./max(-VERTEX.z,1.),.1,2.);
            vec2 bent = clamp(SCREEN_UV+bend,vec2(.003),vec2(.997));
            // Never pick up a lintel or a ledge that stands in front of the fall,
            // nor its edge, which the blur would draw into the water as a line.
            float soft = 1.+thick*2.4;
            vec2 clear = bent+normalize(bend+vec2(1.e-6))*exp2(soft+.5)/VIEWPORT_SIZE;
            if (max(textureLod(scene_depth,bent,0.).r,textureLod(scene_depth,clear,0.).r)>FRAGCOORD.z)
                bent = SCREEN_UV;
            vec3 behind = lin(textureLod(scene,bent,soft).rgb);
            vec3 ambient = min(lin(textureLod(scene,SCREEN_UV,6.).rgb),vec3(1.4));
            float light = clamp(dot(ambient,vec3(.3,.55,.15))*1.5,.02,1.25);
            vec3 air = mix(vec3(light),ambient*1.35,.4);
            vec3 sheet = behind*exp(-absorb*murk*(30.+110.*thick))+body*air*(.5+.9*thick);
            vec3 foam = min(air*2.1+.03,vec3(1.1))*vec3(.80,.93,1.)*(.62+.5*threads);
            vec3 colour = mix(sheet,foam+glow*body,white);
            float rim = pow(max(1.-abs(dot(normalize(NORMAL),VIEW)),0.),3.);
            colour = mix(colour,air*vec3(.75,.86,.9),rim*.3);
            // Someone standing in the fall still sees out of it.
            float near = smoothstep(10.,110.,-VERTEX.z);
            ALBEDO = show(mix(lin(textureLod(scene,SCREEN_UV,0.).rgb),colour,.12+.88*near));
        }
        """;

    // Molten rock. Opaque and self-lit; a slow warp keeps the texture from
    // sliding as one sheet, and the crust breathes.
    private const string LavaCode = """
        shader_type spatial;
        render_mode unshaded, cull_disabled, shadows_disabled;
        #include_common
        uniform sampler2D film : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
        uniform vec2 flow = vec2(0.);
        uniform float glow = 1.4;
        varying vec3 wpos;
        varying vec3 wnrm;
        void vertex() {
            wpos = (MODEL_MATRIX*vec4(VERTEX,1.)).xyz;
            wnrm = normalize(mat3(MODEL_MATRIX)*NORMAL);
        }
        void fragment() {
            vec3 n = normalize(wnrm);
            bool level = abs(n.y) > .7;
            vec2 p = level && dot(flow,flow) < .001 ? wpos.xz/300. : UV;
            vec2 q = p-flow*TIME;
            vec4 r1 = texture(ripples,q*.52+TIME*vec2(.005,.007));
            vec4 r2 = texture(ripples,q*1.31-TIME*vec2(.011,.006));
            float turn = fract(TIME*.05), other = fract(TIME*.05+.5);
            vec2 warp = (r1.xy*.7+r2.xy*.3)*.09;
            vec3 a = texture(film,q+warp*turn).rgb;
            vec3 b = texture(film,q+vec2(.37,.61)+warp*other).rgb;
            vec3 rock = mix(a,b,abs(turn*2.-1.));
            float heat = max(rock.r,max(rock.g,rock.b));
            float crust = smoothstep(.0,.62,.42+.5*r1.z+.35*r2.z);
            float pulse = .84+.16*sin(TIME*.8+r1.z*4.+p.x*2.);
            vec3 hot = rock*(.35+heat*1.5);
            vec3 colour = mix(rock*rock*.22,hot*pulse,.3+.7*crust);
            colour += rock*pow(heat,3.)*crust*.9;
            ALBEDO = show(colour*glow);
        }
        """;

    // Light thrown back from the ripples onto the walls and ceilings around a
    // pool. A multiply pass: it brightens the finished picture, so it can never
    // paint on something that is dark.
    private const string DappleCode = """
        shader_type spatial;
        render_mode unshaded, blend_mul, cull_front, depth_draw_never, depth_test_disabled, fog_disabled, shadows_disabled;
        #include_common
        uniform sampler2D scene_depth : hint_depth_texture, filter_nearest, repeat_disable;
        uniform vec4 rects[8];
        uniform int rect_count = 0;
        uniform float surface_y = 0.;
        uniform float height = 190.;
        uniform float strength = 1.;
        void fragment() {
            float d = textureLod(scene_depth,SCREEN_UV,0.).r;
            vec4 v = INV_PROJECTION_MATRIX*vec4(SCREEN_UV*2.-1.,max(d,1.e-6),1.);
            vec3 at = (INV_VIEW_MATRIX*vec4(v.xyz/v.w,1.)).xyz;
            vec3 across = cross(dFdx(at),dFdy(at));
            if (d <= 0.) discard;
            float rise = at.y-surface_y;
            if (rise < 1. || rise > height || CAMERA_POSITION_WORLD.y < surface_y) discard;
            float away = 1.e6;
            for (int i=0;i<rect_count;i++) {
                vec2 o = max(rects[i].xy-at.xz,at.xz-rects[i].zw);
                away = min(away,length(max(o,vec2(0.))));
            }
            // Light from below never reaches a face that looks up.
            across = normalize(across+1.e-9);
            if (dot(across,at-CAMERA_POSITION_WORLD) > 0.) across = -across;
            float w = (1.-smoothstep(.15,.65,across.y))*smoothstep(1.,14.,rise);
            // Rounding can carry the last pixel of the fade below zero, and one
            // pixel that is not a number blooms into a white ball.
            w *= pow(max(1.-rise/height,0.),1.6)*(1.-smoothstep(4.,120.,away))*strength;
            if (w < .004) discard;
            vec2 q = at.xz*.8+vec2(.61,.44)*rise;
            vec3 thrown = max(web(q,.6)-.4,vec3(0.));
            ALBEDO = show(vec3(1.)+thrown*w*1.05);
        }
        """;

    // Seen from inside the liquid. One pass takes away the colours the liquid
    // absorbs and paints the light webs on what is left; the next adds what the
    // liquid scatters, with shafts under the ripples. Both collapse to nothing
    // while the eye is in the air. LiquidRoot hides the pass as well once no camera is near a pool.
    private const string DiveCode = """
        shader_type spatial;
        render_mode unshaded, #blend, cull_disabled, depth_draw_never, depth_test_disabled, fog_disabled, shadows_disabled;
        #include_common
        uniform sampler2D scene_depth : hint_depth_texture, filter_nearest, repeat_disable;
        #scene
        uniform vec4 box_min[24];
        uniform vec4 box_max[24];
        uniform int box_count = 0;
        varying flat float top;
        void vertex() {
            vec3 eye = CAMERA_POSITION_WORLD;
            top = -1.e9;
            for (int i=0;i<box_count;i++)
                if (all(greaterThan(eye,box_min[i].xyz)) && all(lessThan(eye,box_max[i].xyz))) top = max(top,box_max[i].y);
            POSITION = top > -1.e8 && PROJECTION_MATRIX[3][3] == 0. ? vec4(VERTEX.xy,1.,1.) : vec4(2.,2.,2.,1.);
        }
        void fragment() {
            float d = textureLod(scene_depth,SCREEN_UV,0.).r;
            vec4 v = INV_PROJECTION_MATRIX*vec4(SCREEN_UV*2.-1.,max(d,1.e-6),1.);
            vec3 at = (INV_VIEW_MATRIX*vec4(v.xyz/v.w,1.)).xyz;
            vec3 eye = CAMERA_POSITION_WORLD;
            float span = length(at-eye);
            vec3 ray = (at-eye)/max(span,.001);
            float wet = ray.y > .0001 ? min(span,(top-eye.y)/ray.y) : span;
            #body
        }
        """;

    private const string DiveAbsorb = """
        vec3 keep = exp(-absorb*murk*wet);
            float deep = top-at.y;
            if (deep > 0.) {
                float focus = smoothstep(1.,26.,deep)*exp(-deep/520.);
                keep *= max(vec3(.25),1.+focus*(web(at.xz+sun_way.xz*deep,clamp(log2(span/520.),0.,5.))-.46)*1.75);
            }
            ALBEDO = show(keep);
        """;

    private const string DiveScatter = """
        vec3 ambient = min(lin(textureLod(scene,SCREEN_UV,6.).rgb),vec3(1.4));
            float light = clamp(dot(ambient,vec3(.3,.55,.15))*1.9,.10,1.25);
            vec3 air = mix(vec3(light),ambient*1.5,.3);
            float veil = 1.-exp(-dot(absorb,vec3(.12,.44,.44))*murk*wet*1.7);
            float reach = min(wet,460.);
            float shafts = 0.;
            float jitter = fract(52.9829189*fract(dot(FRAGCOORD.xy,vec2(.06711056,.00583715))));
            for (int i=0;i<8;i++) {
                float s = reach*(float(i)+jitter)/8.;
                vec3 q = eye+ray*s;
                float deep = top-q.y;
                shafts += max(web(q.xz+sun_way.xz*deep,2.2).g-.42,0.)*exp(-deep/260.-s/300.);
            }
            ALBEDO = show(body*air*veil+body*air*shafts*reach*.00165);
        """;
}
