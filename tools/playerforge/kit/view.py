"""Cycles previews of meshes held in numpy arrays: orthographic or perspective, tiled, with an optional ruler."""

import math

import bpy
import numpy as np
from mathutils import Vector

FRONT, BACK, LEFT, RIGHT = 0, 180, 90, -90  # degrees the camera swings round the model from its front (-Y)


def reset(samples=32, world=(0.05, 0.055, 0.065), strength=1.0):
    bpy.ops.wm.read_factory_settings(use_empty=True)
    sc = bpy.context.scene
    sc.render.engine = "CYCLES"
    sc.cycles.samples = samples
    sc.cycles.use_denoising = True
    sc.cycles.max_bounces = 4
    prefs = bpy.context.preferences.addons["cycles"].preferences
    prefs.compute_device_type = "OPTIX"
    prefs.get_devices()
    for d in prefs.devices:
        d.use = d.type == "OPTIX"
    sc.cycles.device = "GPU"
    sc.view_settings.view_transform = "AgX"
    sc.view_settings.look = "AgX - Medium High Contrast"
    w = bpy.data.worlds.new("w")
    sc.world = w
    w.use_nodes = True
    w.node_tree.nodes["Background"].inputs[0].default_value = (*world, 1)
    w.node_tree.nodes["Background"].inputs[1].default_value = strength
    return sc


def clay(name, color=(0.42, 0.42, 0.43), rough=0.5, metal=0.0, emit=None):
    m = bpy.data.materials.new(name)
    m.use_nodes = True
    b = m.node_tree.nodes["Principled BSDF"]
    b.inputs["Base Color"].default_value = (*color, 1)
    b.inputs["Roughness"].default_value = rough
    b.inputs["Metallic"].default_value = metal
    if emit:
        b.inputs["Emission Color"].default_value = (*emit, 1)
        b.inputs["Emission Strength"].default_value = 3
    return m


def mesh(name, v, f, mat=None, smooth=True, normals=None, uv=None):
    me = bpy.data.meshes.new(name)
    v = np.asarray(v, "f4")
    f = np.asarray(f, "i4")
    me.vertices.add(len(v))
    me.vertices.foreach_set("co", v.ravel())
    me.loops.add(f.size)
    me.loops.foreach_set("vertex_index", f.ravel())
    me.polygons.add(len(f))
    me.polygons.foreach_set("loop_start", np.arange(0, f.size, f.shape[1], dtype="i4"))
    if uv is not None:
        me.uv_layers.new(name="UVMap").data.foreach_set("uv", np.asarray(uv, "f4")[f.ravel()].ravel())
    me.update(calc_edges=True)
    if smooth:
        me.polygons.foreach_set("use_smooth", np.ones(len(f), bool))
    if normals is not None:
        me.normals_split_custom_set_from_vertices(np.asarray(normals, "f4"))
    o = bpy.data.objects.new(name, me)
    bpy.context.scene.collection.objects.link(o)
    if mat:
        me.materials.append(mat)
    return o


def area(loc, target, energy, size, color=(1, 1, 1)):
    l = bpy.data.lights.new("l", "AREA")
    l.energy, l.size, l.color = energy, size, color
    o = bpy.data.objects.new("l", l)
    bpy.context.scene.collection.objects.link(o)
    o.location = loc
    o.rotation_euler = (Vector(target) - o.location).to_track_quat("-Z", "Y").to_euler()
    return o


def studio(center=(0, 0, 5), scale=66.0, power=1.0):
    """Key, fill and two rims that turn with the camera (parented to an empty)."""
    rig = bpy.data.objects.new("lights", None)
    bpy.context.scene.collection.objects.link(rig)
    s = scale / 66
    c = Vector(center)
    e = power * s * s * 1e4
    for loc, k, size, col in (
        ((-55, -75, 60), 26, 40, (1, 0.96, 0.9)),
        ((75, -55, 10), 7, 60, (0.8, 0.88, 1)),
        ((60, 70, 50), 30, 30, (0.75, 0.87, 1)),
        ((-70, 60, 30), 20, 30, (1, 0.9, 0.8)),
    ):
        o = area(c + Vector(loc) * s, c, e * k, size * s, col)
        o.parent = rig
    return rig


def shoot(path, angles=(FRONT, LEFT, BACK), center=(0, 0, 5.7), height=70.0, width=None, px=900, rig=None,
          pitch=0.0, ruler=None, lens=None):
    """Render each angle, tile left to right and save. ruler: spacing of tick lines in units."""
    from PIL import Image, ImageDraw

    sc = bpy.context.scene
    width = width or height * 0.8
    cam = bpy.data.cameras.new("c")
    co = bpy.data.objects.new("c", cam)
    sc.collection.objects.link(co)
    sc.camera = co
    h, w = px, round(px * width / height)
    sc.render.resolution_x, sc.render.resolution_y = w, h
    if lens:
        cam.lens = lens
        cam.sensor_fit = "VERTICAL"
        dist = height / 2 / math.tan(math.atan(12 / lens))
    else:
        cam.type = "ORTHO"
        cam.ortho_scale = max(width, height)
        dist = 200
    cam.clip_end = 2000
    tiles = []
    for i, a in enumerate(angles):
        a, p = (a, pitch) if np.isscalar(a) else a
        r, q = math.radians(a), math.radians(p)
        d = Vector((math.sin(r) * math.cos(q), -math.cos(r) * math.cos(q), math.sin(q)))
        co.location = Vector(center) + d * dist
        co.rotation_euler = (-d).to_track_quat("-Z", "Y").to_euler()
        if rig:
            rig.rotation_euler = (0, 0, r)
        f = f"{path}.{i}.png"
        sc.render.filepath = f
        bpy.ops.render.render(write_still=True)
        im = Image.open(f).convert("RGB")
        if ruler:
            dr = ImageDraw.Draw(im)
            s = h / height
            along = np.array([math.cos(r), math.sin(r)])
            c0 = along @ np.array(center[:2])
            for axis, c, n in (("x", c0, width), ("z", center[2], height)):
                k = math.ceil((c - n / 2) / ruler)
                while k * ruler < c + n / 2:
                    t = k * ruler
                    if axis == "x":
                        u = (t - c) * s + w / 2
                        dr.line((u, 0, u, h), fill=(70, 110, 130) if k % 5 else (190, 120, 60))
                        dr.text((u + 1, 1), f"{t:g}", fill=(255, 255, 0))
                    else:
                        u = h / 2 - (t - c) * s
                        dr.line((0, u, w, u), fill=(70, 110, 130) if k % 5 else (190, 120, 60))
                        dr.text((1, u + 1), f"{t:g}", fill=(255, 255, 0))
                    k += 1
        tiles.append(im)
        import os

        os.remove(f)
    out = Image.new("RGB", (sum(t.width for t in tiles) + 6 * (len(tiles) - 1), h))
    x = 0
    for t in tiles:
        out.paste(t, (x, 0))
        x += t.width + 6
    out.save(path)
    bpy.data.objects.remove(co)
