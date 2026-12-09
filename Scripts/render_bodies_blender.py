# Blender: renders each .glb in a folder from the front and the side, flat-lit by its base
# color, to <folder>/render/<name>_front.png and _side.png.
#   blender -b --python render_bodies_blender.py -- <folder>   (bodies named *_png.glb, from glb_dds_to_png.py)
import math
import os
import sys

import bpy
from mathutils import Vector

folder = sys.argv[sys.argv.index("--") + 1]
out = os.path.join(folder, "render")
os.makedirs(out, exist_ok=True)

for name in sorted(f for f in os.listdir(folder) if f.endswith("_png.glb")):
    bpy.ops.wm.read_factory_settings(use_empty=True)
    scene = bpy.context.scene
    scene.render.engine = "BLENDER_EEVEE_NEXT" if "BLENDER_EEVEE_NEXT" in [e.identifier for e in bpy.types.RenderSettings.bl_rna.properties["engine"].enum_items] else "BLENDER_EEVEE"
    scene.render.resolution_x = 360
    scene.render.resolution_y = 600
    scene.view_settings.view_transform = "Standard"
    bpy.ops.import_scene.gltf(filepath=os.path.join(folder, name))

    # World light: a soft even fill, plus a sun from the front-left for shape.
    world = bpy.data.worlds.new("w")
    scene.world = world
    world.use_nodes = True
    world.node_tree.nodes["Background"].inputs[0].default_value = (0.55, 0.55, 0.55, 1)
    world.node_tree.nodes["Background"].inputs[1].default_value = 1.0
    sun = bpy.data.objects.new("sun", bpy.data.lights.new("sun", "SUN"))
    sun.data.energy = 2.0
    sun.rotation_euler = (math.radians(50), 0, math.radians(-30))
    scene.collection.objects.link(sun)

    meshes = [o for o in scene.objects if o.type == "MESH"]
    corners = [o.matrix_world @ Vector(c) for o in meshes for c in o.bound_box]
    low = Vector((min(c.x for c in corners), min(c.y for c in corners), min(c.z for c in corners)))
    high = Vector((max(c.x for c in corners), max(c.y for c in corners), max(c.z for c in corners)))
    center = (low + high) / 2
    height = high.z - low.z

    camera = bpy.data.objects.new("cam", bpy.data.cameras.new("cam"))
    camera.data.type = "ORTHO"
    camera.data.ortho_scale = height * 1.1
    scene.collection.objects.link(camera)
    scene.camera = camera
    stem = name[:-len("_png.glb")]
    # The exported bodies face +X after import.
    for view, direction in (("front", Vector((1, 0, 0))), ("side", Vector((0, -1, 0)))):
        camera.location = center + direction * 10
        camera.rotation_euler = (center - camera.location).to_track_quat("-Z", "Y").to_euler()
        scene.render.filepath = os.path.join(out, f"{stem}_{view}.png")
        bpy.ops.render.render(write_still=True)
