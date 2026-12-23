extends SceneTree

# Each shot references a little-endian mesh file. Keep like meshes adjacent to
# reuse their upload. Geometry, camera and environment live in this project only.
const SCALE := 1.0 / 32.0
const STRIDE := 7
var world := Node3D.new()
var camera := Camera3D.new()
var surface := MeshInstance3D.new()
var bounce := OmniLight3D.new()


func _initialize() -> void:
    run.call_deferred()


func point(q: Array) -> Vector3:
    return Vector3(q[0], q[2], -q[1]) * SCALE


func read_mesh(path: String) -> ArrayMesh:
    var file := FileAccess.open(path, FileAccess.READ)
    if file == null:
        return null
    var count := file.get_32() * 3
    if count == 0 or file.get_length() != 4 + count * STRIDE * 4:
        return null
    var src := file.get_buffer(file.get_length() - 4).to_float32_array()
    var vertices := PackedVector3Array()
    var normals := PackedVector3Array()
    var colors := PackedColorArray()
    vertices.resize(count)
    normals.resize(count)
    colors.resize(count)
    for i in count:
        var j := i * STRIDE
        vertices[i] = Vector3(src[j], src[j+2], -src[j+1]) * SCALE
        colors[i] = Color(src[j+3], src[j+4], src[j+5], src[j+6])
    for i in range(0, count, 3):
        var normal := (vertices[i+2] - vertices[i]).cross(vertices[i+1] - vertices[i]).normalized()
        normals[i] = normal
        normals[i+1] = normal
        normals[i+2] = normal
    var arrays := []
    arrays.resize(Mesh.ARRAY_MAX)
    arrays[Mesh.ARRAY_VERTEX] = vertices
    arrays[Mesh.ARRAY_NORMAL] = normals
    arrays[Mesh.ARRAY_COLOR] = colors
    var result := ArrayMesh.new()
    result.add_surface_from_arrays(Mesh.PRIMITIVE_TRIANGLES, arrays)
    return result


func light_source(angle: Vector3, tint: Color, power: float, shadows: bool) -> void:
    var lamp := DirectionalLight3D.new()
    lamp.rotation_degrees = angle
    lamp.light_color = tint
    lamp.light_energy = power
    lamp.shadow_enabled = shadows
    lamp.directional_shadow_max_distance = 48
    lamp.shadow_bias = 0.04
    lamp.shadow_normal_bias = 0.8
    lamp.shadow_blur = 1.5
    world.add_child(lamp)


func setup() -> void:
    root.add_child(world)
    world.add_child(camera)
    world.add_child(surface)
    var shader := Shader.new()
    shader.code = FileAccess.get_file_as_string("res://surface.gdshader")
    var mat := ShaderMaterial.new()
    mat.shader = shader
    surface.material_override = mat
    surface.cast_shadow = GeometryInstance3D.SHADOW_CASTING_SETTING_DOUBLE_SIDED
    var env := Environment.new()
    env.background_mode = Environment.BG_SKY
    env.sky = Sky.new()
    var sky := ProceduralSkyMaterial.new()
    sky.sky_top_color = Color(0.18, 0.39, 0.56)
    sky.sky_horizon_color = Color(0.83, 0.91, 0.95)
    sky.ground_horizon_color = sky.sky_horizon_color
    sky.ground_bottom_color = Color(0.32, 0.42, 0.46)
    env.sky.sky_material = sky
    env.ambient_light_source = Environment.AMBIENT_SOURCE_COLOR
    env.ambient_light_color = Color(0.84, 0.87, 0.93)
    env.ambient_light_energy = 0.27
    env.tonemap_mode = Environment.TONE_MAPPER_ACES
    env.tonemap_exposure = 0.91
    env.ssao_enabled = true
    env.ssao_radius = 0.79
    env.ssao_intensity = 2.45
    env.ssao_power = 1.6
    env.ssao_detail = 0.78
    env.ssao_light_affect = 0.86
    env.glow_enabled = true
    env.glow_intensity = 0.46
    env.glow_bloom = 0.0
    env.glow_hdr_threshold = 1.45
    env.glow_blend_mode = Environment.GLOW_BLEND_MODE_ADDITIVE
    env.fog_enabled = true
    env.fog_density = 0.004
    env.fog_light_color = Color(0.65, 0.76, 0.85)
    camera.environment = env
    camera.near = 2.0 * SCALE
    camera.far = 32000.0 * SCALE
    camera.current = true
    light_source(Vector3(-52, -37, 0), Color(1.0, 0.89, 0.76), 3.35, true)
    light_source(Vector3(-28, 136, 0), Color(0.68, 0.83, 1.0), 0.20, false)
    bounce.light_color = Color(1.0, 0.85, 0.66)
    bounce.light_energy = 3.2
    bounce.omni_range = 10.0
    bounce.omni_attenuation = 1.28
    bounce.shadow_enabled = true
    bounce.shadow_bias = 0.04
    bounce.shadow_normal_bias = 0.45
    world.add_child(bounce)


func run() -> void:
    var job: Variant = JSON.parse_string(FileAccess.get_file_as_string("res://study.json"))
    if not (job is Dictionary) or not (job.get("shots") is Array) or job.shots.is_empty():
        push_error("Missing or malformed study.json")
        quit(1)
        return
    setup()
    var active := ""
    for shot: Dictionary in job.shots:
        var name_in: String = shot.mesh
        var name_out: String = shot.path
        if name_in.is_absolute_path() or name_out.is_absolute_path() or ".." in name_in or ".." in name_out:
            push_error("Expected project-relative paths")
            quit(1)
            return
        var changed := active != name_in
        if changed:
            surface.mesh = null
            surface.mesh = read_mesh("res://" + name_in)
            if surface.mesh == null:
                push_error("Missing or malformed mesh " + name_in)
                quit(1)
                return
            active = name_in
        camera.fov = float(shot.fov)
        camera.look_at_from_position(point(shot.eye), point(shot.target), Vector3.UP)
        # One fixed light for the three views of the same flight. Other
        # survey views use a fill light between eye and aim, fixed across arms.
        if name_out.begins_with("finalrage-") and name_out.get_slice("-", 1) in ["stairs", "landing", "descent"]:
            bounce.position = point([928, 309, 197])
        else:
            bounce.position = point(shot.eye).lerp(point(shot.target), 0.62) + Vector3.UP * 1.75
        if changed:
            await RenderingServer.frame_post_draw
        await RenderingServer.frame_post_draw
        var image := root.get_texture().get_image()
        if image == null or image.is_empty() or image.save_png("res://" + name_out) != OK:
            push_error("Image capture failed " + name_out)
            quit(1)
            return
        print("Captured ", name_out, " ", image.get_size())
    quit(0)
