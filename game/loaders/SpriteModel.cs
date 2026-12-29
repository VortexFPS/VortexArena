using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Formats.Images;
using VortexArena.Formats.Sprites;

namespace VortexArena.Game.Loaders;

/// <summary>
/// What every instance of one sprite file shares when it is drawn the way DarkPlaces draws it
/// (<c>model_sprite.c</c> Mod_Sprite_SharedSetup, <c>r_sprites.c</c>): each frame's picture and the three
/// materials a frame can need.
///
/// <para><b>Pictures.</b> A frame is replaced by an external <c>&lt;sprite&gt;_&lt;slot&gt;</c> image
/// (<c>&lt;sprite&gt;_&lt;slot&gt;_&lt;n&gt;</c> for picture n of a group) when one exists - the name includes
/// the extension: <c>progs/s_explod.spr_0.tga</c>. Otherwise: a Quake sprite's 8-bit picture through the
/// session's Quake palette with index 255 transparent (no full-bright split: a sprite is drawn unlit
/// anyway), an SPR32's RGBA as stored, a Half-Life sprite's through its own palette and render mode.</para>
///
/// <para><b>Blending.</b> Additive for a Half-Life "additive" sprite or an entity with EF_ADDITIVE /
/// RF_ADDITIVE; alpha-blended when the picture has any texel that is not fully opaque, or the entity is
/// translucent; opaque otherwise. Always unlit - DarkPlaces lights a sprite only when its file name contains
/// '!', which is not reproduced. Always two-sided.</para>
/// </summary>
public sealed class SpriteShared
{
    private readonly Texture2D?[] _textures;
    private readonly bool[] _ownedTextures;
    private readonly bool[] _hasAlpha;
    private readonly Dictionary<(int Frame, SpriteBlend Mode, bool SelfFacing), ShaderMaterial> _materials = new();

    public SpriteData Data { get; }

    public SpriteShared(SpriteData sprite, AssetSystem? assets, string? vpath, QuakePalette? palette)
    {
        Data = sprite ?? throw new ArgumentNullException(nameof(sprite));
        palette ??= QuakePalette.Default;
        _textures = new Texture2D?[sprite.FrameCount];
        _ownedTextures = new bool[sprite.FrameCount];
        _hasAlpha = new bool[sprite.FrameCount];
        for (int slot = 0; slot < sprite.GroupRanges.Length; slot++)
        {
            SpriteGroup group = sprite.GroupRanges[slot];
            for (int n = 0; n < group.FrameCount; n++)
            {
                int index = group.FirstFrame + n;
                if ((uint)index >= (uint)_textures.Length)
                    continue;
                SpriteFrame frame = sprite.Frames[index];
                // "note: Nehahra's null.spr has width == 0 and height == 0": such a frame draws nothing.
                if (frame.Width <= 0 || frame.Height <= 0)
                    continue;
                Texture2D? texture = null;
                bool alpha = false;
                if (assets is not null)
                {
                    string? name = !string.IsNullOrEmpty(frame.ExternalImage) ? frame.ExternalImage
                        : string.IsNullOrEmpty(vpath) ? null
                        : group.FrameCount > 1 ? $"{vpath}_{slot}_{n}" : $"{vpath}_{slot}";
                    if (name is not null && SpriteBuilder.SafeLoadTexture(assets, name) is { } external)
                    {
                        texture = external;
                        // skinframe->hasalpha of an external image: any texel below full alpha.
                        // Prefer upload-time metadata over Texture2D.GetImage() to avoid synchronous GPU readbacks.
                        alpha = AssetSystem.MayHaveAlpha(external);
                    }
                }
                bool owned = false;
                if (texture is null && frame.ToRgba(palette) is { } rgba)
                {
                    texture = ImageTexture.CreateFromImage(Image.CreateFromData(frame.Width, frame.Height, false, Image.Format.Rgba8, rgba));
                    alpha = frame.HasAlpha;
                    owned = true;
                }
                _textures[index] = texture;
                _ownedTextures[index] = owned;
                _hasAlpha[index] = alpha;
            }
        }
    }

    public bool HasPicture(int frame) => (uint)frame < (uint)_textures.Length && _textures[frame] is not null;

    /// <param name="selfFacing">The vertex stage turns the quad to the view (the native game); otherwise the
    /// owner places it through <see cref="SpriteModel.Orient"/> (a legacy session).</param>
    internal ShaderMaterial? Material(int frame, bool additive, bool translucent, bool selfFacing)
    {
        if (!HasPicture(frame))
            return null;
        SpriteBlend mode = SpriteBlendRules.Classify(Data.Additive, additive, translucent, _hasAlpha[frame]);
        if (_materials.TryGetValue((frame, mode, selfFacing), out ShaderMaterial? material)
            && GodotObject.IsInstanceValid(material))
            return material;
        material = new ShaderMaterial { Shader = Shader(mode, selfFacing ? SpriteBlendRules.FacingOf(Data.SpriteType) : null) };
        material.SetShaderParameter("picture", _textures[frame]!);
        _materials[(frame, mode, selfFacing)] = material;
        return material;
    }

    /// <summary>Collects this sprite's cached materials and embedded frame textures for owner-first disposal
    /// when a private <see cref="AssetLoader"/> shuts down (external textures belong to <see cref="AssetSystem"/>).</summary>
    internal void ReleaseResources(ICollection<Resource> into)
    {
        foreach (ShaderMaterial mat in _materials.Values)
            if (GodotObject.IsInstanceValid(mat))
                into.Add(mat);
        _materials.Clear();
        for (int i = 0; i < _textures.Length; i++)
        {
            if (_ownedTextures[i] && _textures[i] is { } tex && GodotObject.IsInstanceValid(tex))
                into.Add(tex);
            _textures[i] = null;
            _ownedTextures[i] = false;
        }
    }

    internal static void ReleaseStaticShaders()
    {
        foreach (Shader shader in s_shaders.Values)
            if (GodotObject.IsInstanceValid(shader))
                shader.Dispose();
        s_shaders.Clear();
    }

    private static readonly Dictionary<(SpriteBlend, SpriteFacing?), Shader> s_shaders = new();

    // The stored texel times the entity's colour, written for the buffer's convention (dp_fb: display values
    // in a legacy session, linear light otherwise). MATERIALFLAG_ADD is GL_SRC_ALPHA GL_ONE,
    // MATERIALFLAG_ALPHA is GL_SRC_ALPHA GL_ONE_MINUS_SRC_ALPHA, neither writes depth; TEXF_CLAMP.
    private static Shader Shader(SpriteBlend mode, SpriteFacing? facing)
    {
        if (!s_shaders.TryGetValue((mode, facing), out Shader? shader))
            s_shaders[(mode, facing)] = shader = new Shader { Code = ShaderCode(mode, facing) };
        return shader;
    }

    internal static string ShaderCode(SpriteBlend mode, SpriteFacing? facing) =>
            "// VortexArena sprite shader (r_sprites.c). Generated in C#.\n" +
            "shader_type spatial;\n" +
            "render_mode unshaded, cull_disabled, shadows_disabled" +
            (mode == SpriteBlend.Add ? ", depth_draw_never, blend_add" : mode == SpriteBlend.Blend ? ", depth_draw_never, blend_mix" : "") +
            (facing is null ? "" : ", skip_vertex_transform") + ";\n" +
            "uniform sampler2D picture : hint_default_white, filter_linear_mipmap, repeat_disable;\n" +
            "instance uniform vec4 sprite_tint = vec4(1.0);\n" +
            VortexArena.Game.Client.DisplayFramebuffer.ShaderFunctions +
            (facing is { } f ? FacingVertex(f) : "") +
            "void fragment() {\n" +
            "    vec4 c = texture(picture, UV) * sprite_tint;\n" +
            (mode == SpriteBlend.Add ? "    ALBEDO = dp_fb(c.rgb * c.a);\n    ALPHA = 1.0;\n"
                : mode == SpriteBlend.Blend ? "    ALBEDO = dp_fb(c.rgb);\n    ALPHA = c.a;\n"
                : "    ALBEDO = dp_fb(c.rgb);\n") +
            "}\n";

    /// <summary>
    /// <see cref="SpriteOrientation.Axes"/> in the vertex stage, so each camera (the main view, a portal, a
    /// water reflection) sees the sprite turned to itself and no script has to follow the camera. The node
    /// carries the entity's origin, axes and scale; <c>sprite_rect</c> is the frame's rectangle about that
    /// origin (left, bottom, width, height). The Y axis is Quake's up.
    /// </summary>
    private static string FacingVertex(SpriteFacing facing) =>
        "instance uniform vec4 sprite_rect = vec4(-0.5, -0.5, 1.0, 1.0);\n" +
        "void vertex() {\n" +
        "    vec3 origin = MODEL_MATRIX[3].xyz;\n" +
        "    float size = length(MODEL_MATRIX[1].xyz);\n" +
        "    vec3 view_right = INV_VIEW_MATRIX[0].xyz, view_up = INV_VIEW_MATRIX[1].xyz, view_forward = -INV_VIEW_MATRIX[2].xyz;\n" +
        "    vec3 centre = origin - view_forward;   // nudged toward the view so it is not in a wall\n" +
        facing switch
        {
            SpriteFacing.UprightViewPlane =>
                "    vec3 right = vec3(-view_forward.z, 0.0, view_forward.x) / max(length(view_forward.xz), 1e-4) * size;\n" +
                "    vec3 up = vec3(0.0, size, 0.0);\n",
            SpriteFacing.UprightEye =>
                "    vec3 to = centre - INV_VIEW_MATRIX[3].xyz;\n" +
                "    vec3 right = vec3(-to.z, 0.0, to.x) / max(length(to.xz), 1e-4) * size;\n" +
                "    vec3 up = vec3(0.0, size, 0.0);\n",
            SpriteFacing.Entity =>
                "    vec3 right = MODEL_MATRIX[0].xyz, up = MODEL_MATRIX[1].xyz;\n",
            SpriteFacing.EntityInView =>
                "    // Quake's entity axes (forward, left, up) = Godot's (x, -z, y), read as (forward, left, up) of the view.\n" +
                "    vec3 er = MODEL_MATRIX[0].xyz, eu = MODEL_MATRIX[1].xyz;\n" +
                "    vec3 right = er.x * view_forward + er.z * view_right + er.y * view_up;\n" +
                "    vec3 up = eu.x * view_forward + eu.z * view_right + eu.y * view_up;\n",
            SpriteFacing.Overhead =>
                "    vec3 middle = normalize(centre - INV_VIEW_MATRIX[3].xyz);\n" +
                "    float angle = 5.0 * (1.0 - abs(dot(middle, view_forward)));\n" +
                "    vec3 right = view_right * size;\n" +
                "    vec3 up = normalize(view_up * size + vec3(0.0, angle, 0.0)) * size + vec3(0.0, angle * 0.3, 0.0) + view_forward * 0.07;\n" +
                "    centre -= middle * 15.0;   // r_overheadsprites_pushback\n",
            _ =>
                "    vec3 right = view_right * size, up = view_up * size;\n",
        } +
        "    vec2 at = sprite_rect.xy + (VERTEX.xy + 0.5) * sprite_rect.zw;\n" +
        "    VERTEX = (VIEW_MATRIX * vec4(centre + right * at.x + up * at.y, 1.0)).xyz;\n" +
        "}\n";
}

/// <summary>
/// One sprite in the scene, drawn as DarkPlaces draws it: a quad whose corners are
/// <c>origin + left * x + up * y</c> for the frame's stored rectangle, with <c>left</c> and <c>up</c>
/// recomputed against the view every frame by the sprite's type
/// (<see cref="SpriteOrientation.Axes"/>). The sprite turns itself, in its shader, until an owner calls
/// <see cref="Orient"/>; from then on (a legacy session, which knows its own view) the owner places it every
/// frame. <see cref="ShowFrame"/> is called when the entity's frame or look changes.
/// </summary>
public partial class SpriteModel : Node3D
{
    private static readonly StringName TintUniform = "sprite_tint";
    private static readonly StringName RectUniform = "sprite_rect";

    private SpriteShared _shared = null!;
    private MeshInstance3D _quad = null!;
    private int _frame = int.MinValue;
    private bool _additive, _translucent;
    private bool _selfFacing = true;
    private Color _tint = new(float.NaN, 0, 0, 0);

    public SpriteShared Shared => _shared;
    public SpriteData Data => _shared.Data;

    internal static SpriteModel Create(SpriteShared shared)
    {
        var node = new SpriteModel { _shared = shared, Name = "SpriteModel" };
        node._quad = new MeshInstance3D
        {
            Name = "SpriteQuad",
            Mesh = UnitQuad(),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
        node.AddChild(node._quad);
        node.ShowFrame(0, false, Colors.White);
        return node;
    }

    private static QuadMesh? s_unitQuad;
    private static QuadMesh UnitQuad()
    {
        if (s_unitQuad is null || !GodotObject.IsInstanceValid(s_unitQuad))
            s_unitQuad = new QuadMesh { Size = Vector2.One };
        return s_unitQuad;
    }

    /// <summary>True when <paramref name="r"/> is this type's process-lifetime shared unit quad mesh
    /// and must never be disposed by per-session scene teardown (<see cref="ResourceDisposer"/>).</summary>
    internal static bool IsShared(Resource? r) => r is not null && ReferenceEquals(r, s_unitQuad);

    /// <summary>Dispose process-lifetime sprite mesh/shader singletons cleanly at application exit.</summary>
    internal static void ReleaseStaticResources()
    {
        if (s_unitQuad is not null && GodotObject.IsInstanceValid(s_unitQuad))
            s_unitQuad.Dispose();
        s_unitQuad = null;
        SpriteShared.ReleaseStaticShaders();
    }

    /// <summary>
    /// Shows one picture (an index into <see cref="SpriteData.Frames"/>: a pose, not a <c>.frame</c> value)
    /// with the entity's colour and alpha. <paramref name="additive"/>: EF_ADDITIVE or RF_ADDITIVE.
    /// </summary>
    public void ShowFrame(int frame, bool additive, Color tint)
    {
        SpriteData data = _shared.Data;
        if (data.FrameCount == 0)
        {
            _quad.Visible = false;
            return;
        }
        frame = Math.Clamp(frame, 0, data.FrameCount - 1);
        bool translucent = tint.A < 1f;
        if (frame != _frame || additive != _additive || translucent != _translucent)
        {
            _frame = frame;
            _additive = additive;
            _translucent = translucent;
            SpriteFrame f = data.Frames[frame];
            ShaderMaterial? material = _shared.Material(frame, additive, translucent, _selfFacing);
            _quad.Visible = material is not null;
            _quad.MaterialOverride = material;
            // In the node's own space X is the sprite's RIGHT (minus DarkPlaces' "left") and Y its up, one
            // unit a texel. The picture's left edge is at left * QuadRight - that is, at -QuadRight along X.
            float x0 = -f.QuadRight, x1 = -f.QuadLeft, y0 = f.QuadDown, y1 = f.QuadUp;
            if (_selfFacing)
            {
                _quad.Transform = Transform3D.Identity;
                _quad.SetInstanceShaderParameter(RectUniform, new Vector4(x0, y0, x1 - x0, y1 - y0));
                // It can turn any way about its origin: DarkPlaces' own model box, plus the nudge and pushback.
                float reach = data.Radius + 16f;
                _quad.CustomAabb = new Aabb(new Vector3(-reach, -reach, -reach), new Vector3(2f * reach, 2f * reach, 2f * reach));
            }
            else
            {
                _quad.CustomAabb = default;
                _quad.Transform = new Transform3D(
                    new Basis(new Vector3(x1 - x0, 0, 0), new Vector3(0, y1 - y0, 0), Vector3.Back),
                    new Vector3((x0 + x1) * 0.5f, (y0 + y1) * 0.5f, 0));
            }
        }
        if (tint != _tint)
        {
            _tint = tint;
            _quad.SetInstanceShaderParameter(TintUniform, tint);
        }
    }

    /// <summary>
    /// Places the quad: <paramref name="origin"/> and the sprite's <paramref name="right"/> and
    /// <paramref name="up"/> axes (per texel, scale included), all in the parent's space.
    /// </summary>
    public void Orient(Vector3 origin, Vector3 right, Vector3 up)
    {
        if (_selfFacing)
        {
            _selfFacing = false;
            int frame = _frame;
            _frame = int.MinValue;   // rebuild the look for the owner-placed quad
            ShowFrame(frame, _additive, _tint);
        }
        Vector3 normal = right.Cross(up);
        float length = normal.Length();
        if (!(length > 1e-12f) || !float.IsFinite(length) || !origin.IsFinite())
            return;
        Transform = new Transform3D(new Basis(right, up, normal / length), origin);
    }
}
