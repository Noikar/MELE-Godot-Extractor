# Renders face slider previews in Blender (developer contact sheets for make_face_sliders.py;
# plan: alien-face-sliders.md, chunk 2). Run headless:
#   blender -b --python face_preview_blender.py -- <frames.npz> <out folder>
# The .npz holds "triangles" (T x 3), "frames" (F x V x 3, glTF space: meters, Y up, the face
# looking along +X), optional "colors" (F x V x 3, 0-1), optional "focus" (F x 4: a center in
# glTF space and the half size to frame), and "views" (names among front, profile,
# three_quarter, top), and optionally "uvs" (V x 2) with "textures" (F PNG paths): each frame
# drawn with its texture instead of the colors (the female heads' mapped skins, face_sexes.py).
# Each frame renders once per view as <out>/<frame>_<view>.png.
import math
import os
import sys

import bpy
import numpy as np
from mathutils import Vector

args = sys.argv[sys.argv.index("--") + 1:]
data = np.load(args[0])
out = args[1]
os.makedirs(out, exist_ok=True)
size = int(args[2]) if len(args) > 2 else 320

triangles = data["triangles"].astype(np.int64)
frames = data["frames"].astype(np.float32)
colors = data["colors"].astype(np.float32) if "colors" in data else None
views = [str(v) for v in data["views"]]
# Optional per-frame framing: center (glTF) and half size, else the first frame's bounds.
focus = data["focus"].astype(np.float32) if "focus" in data else None
uvs = data["uvs"].astype(np.float32) if "uvs" in data else None
textures = [str(t) for t in data["textures"]] if "textures" in data else None

bpy.ops.wm.read_factory_settings(use_empty=True)
scene = bpy.context.scene
scene.render.engine = "BLENDER_WORKBENCH"
scene.render.resolution_x = size
scene.render.resolution_y = size
scene.render.film_transparent = False
scene.display.shading.light = "STUDIO"
scene.display.shading.color_type = "TEXTURE" if textures else "VERTEX" if colors is not None else "SINGLE"
scene.display.shading.single_color = (0.72, 0.72, 0.72)
scene.display.shading.show_cavity = True
scene.display.shading.cavity_type = "WORLD"
scene.view_settings.view_transform = "Standard"
world = bpy.data.worlds.new("World")
world.color = (0.12, 0.12, 0.14)
scene.world = world


def to_blender(points: np.ndarray) -> np.ndarray:
    # glTF (x, y up, z) to Blender (x, -z, y up).
    return np.stack([points[:, 0], -points[:, 2], points[:, 1]], axis=1)


mesh = bpy.data.meshes.new("Face")
first = to_blender(frames[0])
mesh.vertices.add(len(first))
mesh.vertices.foreach_set("co", first.reshape(-1))
mesh.loops.add(len(triangles) * 3)
mesh.loops.foreach_set("vertex_index", triangles.reshape(-1))
mesh.polygons.add(len(triangles))
mesh.polygons.foreach_set("loop_start", np.arange(0, len(triangles) * 3, 3))
mesh.polygons.foreach_set("loop_total", np.full(len(triangles), 3))
mesh.update()
mesh.validate()
for polygon in mesh.polygons:
    polygon.use_smooth = True
attribute = None
if colors is not None:
    attribute = mesh.color_attributes.new("Region", "FLOAT_COLOR", "POINT")
    mesh.color_attributes.active_color = attribute
image_node = None
if textures:
    # glTF UVs have v down; Blender's go up.
    layer = mesh.uv_layers.new(name="UV")
    loop_uvs = uvs[triangles.reshape(-1)].copy()
    loop_uvs[:, 1] = 1.0 - loop_uvs[:, 1]
    layer.data.foreach_set("uv", loop_uvs.reshape(-1))
    material = bpy.data.materials.new("Skin")
    material.use_nodes = True
    image_node = material.node_tree.nodes.new("ShaderNodeTexImage")
    material.node_tree.links.new(image_node.outputs["Color"], material.node_tree.nodes["Principled BSDF"].inputs["Base Color"])
    mesh.materials.append(material)
obj = bpy.data.objects.new("Face", mesh)
scene.collection.objects.link(obj)

# Frame the head from the base frame's bounds.
low, high = first.min(axis=0), first.max(axis=0)
center = Vector(((low + high) / 2).tolist())
radius = float(np.linalg.norm(high - low)) / 2
camera_data = bpy.data.cameras.new("Camera")
camera_data.type = "ORTHO"
camera_data.ortho_scale = radius * 2.05
camera = bpy.data.objects.new("Camera", camera_data)
scene.collection.objects.link(camera)
scene.camera = camera

# The face looks along +X (Blender +X); profile looks from its left (Blender +Y is glTF -Z).
DIRECTIONS = {
    "front": Vector((1, 0, 0)),
    "profile": Vector((0, 1, 0)),
    "three_quarter": Vector((math.cos(math.radians(40)), math.sin(math.radians(40)), 0.15)),
    "top": Vector((0.25, 0, 1)),
    # The audit's other cameras (face_audit.VIEWS): the other side, from below, from behind.
    "other_profile": Vector((0, -1, 0)),
    "low": Vector((0.64, 0.64, -0.42)),
    "low_back": Vector((-0.64, 0.64, -0.42)),
    "back": Vector((-0.7, 0.7, 0.15)),
    # The glTF +Z side's three-quarter and low views (the female turian's eye-rim sheets).
    "other_three_quarter": Vector((math.cos(math.radians(40)), -math.sin(math.radians(40)), 0.15)),
    "other_low": Vector((0.64, -0.64, -0.42)),
}

for f in range(len(frames)):
    mesh.vertices.foreach_set("co", to_blender(frames[f]).reshape(-1))
    if image_node is not None:
        image_node.image = bpy.data.images.load(textures[f], check_existing=True)
    if attribute is not None:
        rgba = np.concatenate([colors[f], np.ones((len(colors[f]), 1), np.float32)], axis=1)
        attribute.data.foreach_set("color", rgba.reshape(-1))
    mesh.update()
    frame_center, frame_radius = center, radius
    if focus is not None:
        frame_center = Vector(to_blender(focus[f:f + 1, :3])[0].tolist())
        frame_radius = float(focus[f, 3])
    camera_data.ortho_scale = frame_radius * 2.05
    for view in views:
        direction = DIRECTIONS[view].normalized()
        camera.location = frame_center + direction * max(radius, frame_radius) * 4
        camera.rotation_euler = (-direction).to_track_quat("-Z", "Y").to_euler()
        scene.render.filepath = os.path.join(out, f"{f:03d}_{view}.png")
        bpy.ops.render.render(write_still=True)
print(f"rendered {len(frames)} frames x {len(views)} views -> {out}")
