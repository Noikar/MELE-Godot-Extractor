# The other sex's heads (plan: alien-face-sliders.md, chunks 3-4): applies Manifests/face_sexes.json
# and renders developer sheets. The reference for the game's port (chunk 5). Two kinds:
#
#   - Her own base head (Female; the female turian, Nyreen's head):
#       - Shape: the male sliders carried onto her through her variant in the faces file (each
#         of her vertices a point on the canonical surface: her change = the weighted canonical
#         changes), plus her own sliders ("sliders": a "curve" slider lengthens or shortens a
#         part found by its centerline, e.g. the cheek spur).
#       - Skin: a male head's skin drawn through the UV map (FaceSexes.cs): each of her texels
#         shows the male texture at the UV the map gives for that head's layout. The game
#         recolors the male skin shader that way; these sheets use the donor's baked albedo.
#   - Any male head (FromMale; "base": "male": the female krogan and salarian) as a skin: the
#     species' average face plus the look's slider values (the shape space), plus her offset
#     (male slider values, then warps on that shape: warp_change); her own sliders ("kind":
#     "warp", e.g. the krogan's crown height); the frame's male body with her body warps.
#
# Needs the species' faces file, the heads (and a UV map or base head) exported into
# <project>/GameData/parts, numpy, Pillow, and Blender (face_sheets.py):
#   python face_sexes.py <out folder> [--species turian] [--sex female]
#       (no option)                the default and premades, front, three quarters, profile
#       [--sliders]                every slider's extremes on her base head (or default head)
#       [--donors <head id>,...]   her own base head only: one sheet in each donor's skin
#       [--heads <head id>,...]    from a male head only: each head as the NPC and as her
#       [--body]                   from a male head only: his body and hers, side by side
import argparse
import io
import json
import os
import struct
import tempfile

import numpy as np
from PIL import Image

from face_data import MANIFESTS_DIR, Faces, faces_path, load_regions, region_masks, smoothstep, volume_strength
from face_sheets import render
from make_face_sliders import PROJECT, slider_shape

PARTS = os.path.join(PROJECT, "GameData", "parts")
# Framing per species: center (glTF) and half size.
FOCUS = {"turian": np.array([-0.04, 1.74, 0.0, 0.19], np.float32),
         "krogan": np.array([0.15, 1.76, 0.0, 0.27], np.float32),
         "salarian": np.array([0.1, 1.72, 0.0, 0.22], np.float32)}


def load_sexes() -> dict:
    with open(os.path.join(MANIFESTS_DIR, "face_sexes.json"), encoding="utf-8") as f:
        return json.load(f)["species"]


# ---------------------------------------------------------------
# FILES
# ---------------------------------------------------------------

class Glb:
    """A .glb's JSON and binary chunk, with accessors read as numpy arrays."""

    TYPES = {"SCALAR": 1, "VEC2": 2, "VEC3": 3, "VEC4": 4}
    COMPONENTS = {5121: np.uint8, 5123: np.uint16, 5125: np.uint32, 5126: np.float32}

    def __init__(self, path: str):
        with open(path, "rb") as f:
            data = f.read()
        length = struct.unpack_from("<I", data, 12)[0]
        self.json = json.loads(data[20:20 + length])
        at = 20 + length
        self.bin = data[at + 8:at + 8 + struct.unpack_from("<I", data, at)[0]]

    def accessor(self, index: int) -> np.ndarray:
        accessor = self.json["accessors"][index]
        view = self.json["bufferViews"][accessor["bufferView"]]
        kind = np.dtype(self.COMPONENTS[accessor["componentType"]])
        width = self.TYPES[accessor["type"]]
        offset = view.get("byteOffset", 0) + accessor.get("byteOffset", 0)
        stride = view.get("byteStride", kind.itemsize * width)
        count = accessor["count"]
        raw = np.frombuffer(self.bin, np.uint8, stride * (count - 1) + kind.itemsize * width, offset)
        rows = np.lib.stride_tricks.as_strided(raw, (count, kind.itemsize * width), (stride, 1)).copy()
        return rows.view(kind).reshape(count, width)

    def image(self, texture: int) -> Image.Image:
        entry = self.json["textures"][texture]
        source = entry.get("extensions", {}).get("MSFT_texture_dds", {}).get("source", entry.get("source"))
        view = self.json["bufferViews"][self.json["images"][source]["bufferView"]]
        start = view.get("byteOffset", 0)
        return Image.open(io.BytesIO(self.bin[start:start + view["byteLength"]]))


def head_in_game_order(path: str) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """A head .glb's positions, UVs, and triangles in the game's vertex order (its vertex ids,
    MeshCommand --vertex-ids)."""
    glb = Glb(path)
    positions, uvs, triangles = {}, {}, []
    for mesh in glb.json["meshes"]:
        for primitive in mesh["primitives"]:
            attributes = primitive["attributes"]
            if "TEXCOORD_1" not in attributes:
                continue
            ids_uv = glb.accessor(attributes["TEXCOORD_1"])
            ids = (np.round(ids_uv[:, 0]) + np.round(ids_uv[:, 1]) * 1024).astype(np.int64)
            for g, (p, uv) in enumerate(zip(glb.accessor(attributes["POSITION"]), glb.accessor(attributes["TEXCOORD_0"]))):
                positions[ids[g]] = p
                uvs[ids[g]] = uv
            triangles.append(ids[glb.accessor(primitive["indices"]).reshape(-1, 3)])
    count = max(positions) + 1
    p, uv = np.zeros((count, 3), np.float32), np.zeros((count, 2), np.float32)
    for v in positions:
        p[v], uv[v] = positions[v], uvs[v]
    return p, uv, np.concatenate(triangles)


def skin_albedo(path: str) -> np.ndarray:
    """A head .glb's baked skin albedo (its first material that isn't an eye's), 0-1 RGB."""
    glb = Glb(path)
    for material in glb.json["materials"]:
        if "eye" not in material["name"].lower():
            texture = material["pbrMetallicRoughness"]["baseColorTexture"]["index"]
            return np.asarray(glb.image(texture).convert("RGB"), np.float32) / 255.0
    raise ValueError(f"{path}: no skin material")


class UvMap:
    """A UV map (FaceSexes.cs): per texel of her layout, UVs in each male layout."""

    def __init__(self, path: str):
        with open(path, "rb") as f:
            data = f.read()
        self._data, self._at = data, 4
        if data[:4] != b"MEZU" or self._u32() != 1:
            raise ValueError(f"{path}: not a version 1 UV map")
        self.species, self.base = self._string(), self._string()
        width, height, layouts, keys = (self._u32() for _ in range(4))
        self.layout_of = {}
        for _ in range(keys):
            key = self._string()
            self.layout_of[key] = struct.unpack_from("<H", data, self._at)[0]
            self._at += 2
        self.uvs = np.frombuffer(data, np.uint16, width * height * layouts * 2, self._at) \
            .reshape(height, width, layouts, 2).astype(np.float32) / 65535.0
        self._at += width * height * layouts * 4
        self.covered = np.frombuffer(data, np.uint8, width * height, self._at).reshape(height, width) > 0

    def _u32(self) -> int:
        value = struct.unpack_from("<I", self._data, self._at)[0]
        self._at += 4
        return value

    def _string(self) -> str:
        n = struct.unpack_from("<H", self._data, self._at)[0]
        self._at += 2 + n
        return self._data[self._at - n:self._at].decode("utf-8")

    def draw(self, albedo: np.ndarray, layout: int) -> np.ndarray:
        """Her texture: the male albedo sampled (bilinear) through the map."""
        h, w, _ = albedo.shape
        x = self.uvs[:, :, layout, 0] * w - 0.5
        y = self.uvs[:, :, layout, 1] * h - 0.5
        x0, y0 = np.floor(x).astype(np.int64), np.floor(y).astype(np.int64)
        fx, fy = (x - x0)[..., None], (y - y0)[..., None]

        def at(yy: np.ndarray, xx: np.ndarray) -> np.ndarray:
            return albedo[np.clip(yy, 0, h - 1), np.clip(xx, 0, w - 1)]

        return (at(y0, x0) * (1 - fx) * (1 - fy) + at(y0, x0 + 1) * fx * (1 - fy)
                + at(y0 + 1, x0) * (1 - fx) * fy + at(y0 + 1, x0 + 1) * fx * fy)


# ---------------------------------------------------------------
# SHAPE
# ---------------------------------------------------------------

def curve_change(points: np.ndarray, slider: dict, value: float) -> np.ndarray:
    """A "curve" slider's change: the part around a centerline ("curve", from where it joins the
    head to its tip) stretched along its chord (first point to last) by 1 + value, from its
    root, so it grows or shrinks in length while its cross-section and sideways curve stay
    (sliding points along the curve instead crumpled the female turian's spur when shortened).
    A point is in the part by its distance to the centerline: fully within "radius", fading out
    over "falloff". "mirror" adds the copy across Z = 0 for points on that side."""
    line = np.array(slider["curve"], np.float32)
    result = np.zeros_like(points)
    sides = [(points[:, 2] >= 0, line)]
    if slider.get("mirror"):
        sides.append((points[:, 2] < 0, line * np.array([1, 1, -1], np.float32)))
    for side, curve in sides:
        p = points[side]
        best = np.full(len(p), np.inf)
        for a, b in zip(curve[:-1], curve[1:]):
            t = np.clip((p - a) @ (b - a) / np.dot(b - a, b - a), 0.0, 1.0)
            best = np.minimum(best, np.linalg.norm(p - (a + t[:, None] * (b - a)), axis=1))
        mask = 1.0 - smoothstep(slider["radius"], slider["radius"] + slider["falloff"], best)
        axis = (curve[-1] - curve[0]) / np.linalg.norm(curve[-1] - curve[0])
        along = np.maximum((p - curve[0]) @ axis, 0.0)
        result[side] = (mask * along * value)[:, None] * axis
    return result


MIRROR = np.array([1, 1, -1], np.float32)


def warp_change(points: np.ndarray, warp: dict) -> np.ndarray:
    """A warp's change (our own sculpt, e.g. the female krogan's lower headplate): each point
    moved toward pivot + scale * (point - pivot) + move, by the strength of the warp's soft
    volume there (face_data.volume_strength). A mirrored volume's copy across Z = 0 mirrors
    the pivot and the move too, and each point takes the copy on its own side, so the two
    never add up at the middle."""
    volume = warp["volume"]
    pivot = np.array(warp.get("pivot", volume["center"]), np.float32)
    scale = np.array(warp.get("scale", [1, 1, 1]), np.float32)
    move = np.array(warp.get("move", [0, 0, 0]), np.float32)
    result = np.zeros_like(points)
    sides = [(np.ones(len(points), bool), 0, pivot, move)]
    if volume.get("mirror"):
        own = 1 if volume["center"][2] >= 0 else -1
        on_own = points[:, 2] * own >= 0
        sides = [(on_own, own, pivot, move), (~on_own, -own, pivot * MIRROR, move * MIRROR)]
    for side, sign, at, shift in sides:
        p = points[side]
        strength = volume_strength(p, volume, sign)
        target = at + scale * (p - at) + shift
        if "dome" in warp:
            # A dome ("center", "radii"): points outside the ellipsoid come onto it along the
            # line to its center, so spikes and ridges smooth into one round crown.
            dome = warp["dome"]
            center = np.array(dome["center"], np.float32)
            scaled = np.linalg.norm((p - center) / np.array(dome["radii"], np.float32), axis=1)
            target = np.where((scaled > 1.0)[:, None], center + (p - center) / np.maximum(scaled, 1e-9)[:, None], p)
        result[side] = strength[:, None] * (target - p)
    return result


def warps_change(points: np.ndarray, warps: list[dict], rigid: list[np.ndarray] | None = None) -> np.ndarray:
    """Several warps' change, each applied to the points the earlier ones moved. A rigid group
    (an eyeball's vertices) moves as one by the change at its center, so it keeps its shape."""
    moved = points.copy()
    for warp in warps:
        change = warp_change(moved, warp)
        for group in rigid or []:
            change[group] = warp_change(moved[group].mean(axis=0, keepdims=True), warp)
        moved += change
    return moved - points


class Female:
    """A species' other-sex base head (the female turian's) with the male sliders and her own."""

    def __init__(self, species: str, sex: str):
        self.species, self.sex = species, sex
        self.data = load_sexes()[species][sex]
        self.faces = Faces(faces_path(PARTS, species))
        self.region_names, self.masks = region_masks(self.faces, load_regions()["species"][species])
        with open(os.path.join(MANIFESTS_DIR, "face_sliders.json"), encoding="utf-8") as f:
            self.male_sliders = json.load(f)["species"][species]["sliders"]
        base = self.data["base"]
        self.positions, self.uvs, self.triangles = head_in_game_order(os.path.join(PARTS, part_out(base)))
        self.uv_map = UvMap(os.path.join(PARTS, "faces", self.data["uv_map"]))
        indices, weights = self.faces.variant_maps[self.uv_map.base]
        self._map = (indices, weights)
        self._shapes: dict[str, np.ndarray] = {}

    def sliders(self) -> list[dict]:
        return self.male_sliders + self.data.get("sliders", [])

    def carried(self, slider: dict) -> np.ndarray:
        """A male slider's change per unit, on her vertices."""
        if slider["id"] not in self._shapes:
            shape = slider_shape(self.faces, self.region_names, self.masks, slider)
            indices, weights = self._map
            self._shapes[slider["id"]] = (shape[indices] * weights[:, :, None]).sum(axis=1)
        return self._shapes[slider["id"]]

    def shape(self, values: dict[str, float]) -> np.ndarray:
        result = self.positions.copy()
        own = {s["id"]: s for s in self.data.get("sliders", [])}
        for slider in self.male_sliders:
            if values.get(slider["id"]):
                result += self.carried(slider) * values[slider["id"]]
        for slider_id, value in values.items():
            if slider_id in own and value:
                result += curve_change(self.positions, own[slider_id], value)
        return result

    def skin(self, donor: str, folder: str) -> str:
        """Her texture in a male head's skin (his own colors), as a PNG in folder."""
        head = os.path.join(PARTS, "heads", self.species, donor + ".glb")
        game = donor.split("_")[1].upper()
        layout = next(l for key, l in self.uv_map.layout_of.items() if key.startswith(game + ":"))
        texture = self.uv_map.draw(skin_albedo(head), layout)
        path = os.path.join(folder, f"{donor}.png")
        Image.fromarray((np.clip(texture, 0, 1) * 255).astype(np.uint8)).save(path)
        return path


class FromMale:
    """A species' other sex made from any male head (the female krogan; the female salarian,
    whose offset is empty). The head is only a skin (the shape space, face-shape-space.md). Her
    head, in this order:
      1. within the regions, the species' average face plus the shape's male slider values
         (absolute) and her offset's "shape" values;
      2. her offset's warps, on that shape in the head's own space, so they always win (the
         krogan's cap flattens whatever plate the skin or a slider brings);
      3. her own sliders ("sliders", "kind": "warp"): value times their warp's change there.
    Male sliders in "hidden_sliders" aren't offered or applied (the krogan's Headplate ones: the
    cap replaces the plate). The body is the frame's male armor with "body_warps"."""

    def __init__(self, species: str, sex: str):
        self.species, self.sex = species, sex
        self.data = load_sexes()[species][sex]
        self.faces = Faces(faces_path(PARTS, species))
        regions = load_regions()["species"][species]
        self.region_names, self.masks = region_masks(self.faces, regions)
        with open(os.path.join(MANIFESTS_DIR, "face_sliders.json"), encoding="utf-8") as f:
            sliders = json.load(f)["species"][species]
        self.male_sliders, self.values = sliders["sliders"], sliders["values"]
        self.own_sliders = {s["id"]: s for s in self.data.get("sliders", [])}
        # The shape space: the average face, and how much of each vertex the regions cover.
        self.mean = self.faces.drawn.mean(axis=0)
        self.coverage = np.minimum(self.masks.sum(axis=0), 1.0)
        hidden = set(self.data.get("hidden_sliders", []))
        self.shown_male = [s for s in self.male_sliders if s["id"] not in hidden]
        self.rigid_sections = [int(index) for index in regions.get("rigid_sections", {})]
        self._units: dict[str, np.ndarray] = {}

    def sliders(self) -> list[dict]:
        return self.shown_male + list(self.own_sliders.values())

    def unit(self, slider_id: str) -> np.ndarray:
        """A male slider's change per unit, on the canonical head."""
        if slider_id not in self._units:
            slider = next(s for s in self.male_sliders if s["id"] == slider_id)
            self._units[slider_id] = slider_shape(self.faces, self.region_names, self.masks, slider)
        return self._units[slider_id]

    def carry(self, change: np.ndarray, head: str) -> np.ndarray:
        """A canonical change on a head's own vertices (LE3's krogan list them in another order)."""
        indices, weights = self._variant(head)
        if len(indices) == 0:
            return change
        return (change[indices] * weights[:, :, None]).sum(axis=1)

    def _variant(self, head: str) -> tuple[np.ndarray, np.ndarray]:
        return self.faces.variant_maps[self.faces.variants[self.faces.variant_of[self.faces.ids.index(head)]]]

    def rigid(self, head: str, positions: np.ndarray) -> list[np.ndarray]:
        """The head's rigid groups in its own order (each eyeball): its vertices carried mostly
        from a rigid section's, one group per side."""
        section = self.faces.section_of()
        inside = np.isin(section, self.rigid_sections).astype(np.float32)
        indices, weights = self._variant(head)
        if len(indices):
            inside = (inside[indices] * weights).sum(axis=1)
        groups = []
        for side in (positions[:, 2] >= 0, positions[:, 2] < 0):
            group = np.nonzero((inside > 0.5) & side)[0]
            if len(group):
                groups.append(group)
        return groups

    def head_values(self, head: str) -> dict[str, float]:
        """An NPC's own slider values (its Face preset)."""
        return {s["id"]: v for s, v in zip(self.male_sliders, self.values[head])}

    def head(self, skin: str, shape: dict[str, float] | None = None, female: bool = True) -> tuple:
        """A face on a head's skin, as her (or with female False, as a male): positions, UVs,
        triangles, in the skin's own vertex order, and the .glb's path. The shape space
        (face-shape-space.md): within the regions, the species' average face plus the shape's
        male sliders (absolute; hers skip "hidden_sliders"), plus her offset's values; then her
        offset's warps on that shape in the head's own space, then her own sliders' warps."""
        path = os.path.join(PARTS, "heads", self.species, skin + ".glb")
        positions, uvs, triangles = head_in_game_order(path)
        hidden = set(self.data.get("hidden_sliders", [])) if female else set()
        values = {k: v for k, v in (shape or {}).items() if k not in self.own_sliders and k not in hidden}
        offset = self.data.get("offset", {})
        if female:
            for slider_id, value in offset.get("shape", {}).items():
                values[slider_id] = values.get(slider_id, 0.0) + value
        own = self.faces.drawn[self.faces.ids.index(skin)]
        change = self.coverage[:, None] * (self.mean - own)
        for slider_id, value in values.items():
            if value:
                change += self.unit(slider_id) * value
        result = positions + self.carry(change, skin)
        if female:
            rigid = self.rigid(skin, result)
            result = result + warps_change(result, offset.get("warps", []), rigid)
            for slider_id, value in (shape or {}).items():
                if slider_id in self.own_sliders and value:
                    result = result + value * warps_change(result, [self.own_sliders[slider_id]["warp"]], rigid)
        return result, uvs, triangles, path

    def body(self, female: bool = True) -> tuple[np.ndarray, np.ndarray]:
        """The frame's default body in its bind pose (positions, triangles), hers or his."""
        glb = Glb(os.path.join(PARTS, part_out(self.data["body"])))
        positions, triangles = [], []
        for mesh in glb.json["meshes"]:
            for primitive in mesh["primitives"]:
                start = sum(len(p) for p in positions)
                positions.append(glb.accessor(primitive["attributes"]["POSITION"]))
                triangles.append(glb.accessor(primitive["indices"]).reshape(-1, 3).astype(np.int64) + start)
        points = np.concatenate(positions)
        if female:
            points = points + warps_change(points, self.data.get("body_warps", []))
        return points, np.concatenate(triangles)


class SexFit:
    """Another sex's fit file (FaceSexFile.cs, "MEZS" version 2): the male head fitted to her
    shape (her round eye rims and his pressed plate in), her face bones, Nyreen's mandible plate,
    her eye texture's UVs on his eyeballs, and her socket skin's UVs on his lids and floor."""

    def __init__(self, path: str):
        with open(path, "rb") as f:
            data = f.read()
        self._data, self._at = data, 4
        if data[:4] != b"MEZS" or self._u32() != 2:
            raise ValueError(f"{path}: not a version 2 fit file")
        self.species, self.sex, self.base = self._string(), self._string(), self._string()
        n = self._u32()
        self.offset = self._floats(n * 3).reshape(n, 3)
        self.almond = self._floats(n * 3).reshape(n, 3)
        self.eye_uvs = self._floats(n * 2).reshape(n, 2)
        self.floor_uvs = self._floats(n * 2).reshape(n, 2)
        self.floor_flags = np.frombuffer(data, np.uint8, n, self._at).astype(np.int32)
        self._at += n
        self.bones = {}
        for _ in range(self._u32()):
            name = self._string()
            self.bones[name] = self._floats(3)
        self.plate_bones = [self._string() for _ in range(self._u32())]
        p = self._u32()
        self.plate_positions = self._floats(p * 3).reshape(p, 3)
        self.plate_normals = self._floats(p * 3).reshape(p, 3)
        skin = np.frombuffer(data, np.uint8, p * 8, self._at).reshape(p, 8)
        self._at += p * 8
        self.plate_skin_index, self.plate_skin_weight = skin[:, :4].astype(np.int32), skin[:, 4:].astype(np.float32) / 255.0
        self.plate_uvs = self._floats(p * 2).reshape(p, 2)
        t = self._u32()
        self.plate_triangles = np.frombuffer(data, np.uint32, t * 3, self._at).reshape(t, 3).astype(np.int64)
        self._at += t * 12
        anchors = np.frombuffer(data, np.uint8, p * 4 * 8, self._at).reshape(p, 4, 8)
        self._at += p * 4 * 8
        self.plate_anchors = anchors[:, :, :4].copy().view(np.uint32)[:, :, 0].astype(np.int64)
        self.plate_anchor_weights = anchors[:, :, 4:].copy().view(np.float32)[:, :, 0]

    def _u32(self) -> int:
        value = struct.unpack_from("<I", self._data, self._at)[0]
        self._at += 4
        return value

    def _string(self) -> str:
        n = struct.unpack_from("<H", self._data, self._at)[0]
        self._at += 2 + n
        return self._data[self._at - n:self._at].decode("utf-8")

    def _floats(self, n: int) -> np.ndarray:
        values = np.frombuffer(self._data, np.float32, n, self._at).copy()
        self._at += n * 4
        return values


class Fitted(FromMale):
    """Another sex drawn on any male skin's own head mesh, fitted to her shape
    (plan-female-turian-from-male.md; the female turian). Her head, in the skin's own order:
      1. everywhere (not only the regions): the canonical base plus her offset, so the skin's
         own shape plays no part; the almond eyes scaled by her Eye shape (1: all of it);
      2. the male sliders' values (absolute) as on a male;
      3. Nyreen's mandible plate moved by the sliders' change at the pressed vertices it follows,
         then her curve sliders.
    Her face bones take the file's rests; her eyeballs show her eye texture at the file's UVs."""

    def __init__(self, species: str, sex: str, fit_file: str):
        super().__init__(species, sex)
        self.fit = SexFit(os.path.join(PARTS, "faces", fit_file))
        self.eyes = np.isin(self.faces.section_of(), self.rigid_sections)

    def head(self, skin: str, shape: dict[str, float] | None = None, female: bool = True) -> tuple:
        """Her head on a skin: positions, UVs, triangles (the skin's own order), the .glb's path,
        her mandible plate (positions, UVs in her own layout, triangles), which of the head's
        vertices are eyeballs with their eye texture UVs, and its socket floor (per vertex 0 off
        it, 1 on it, 2 on its edge; her head texture's UVs)."""
        path = os.path.join(PARTS, "heads", self.species, skin + ".glb")
        positions, uvs, triangles = head_in_game_order(path)
        shape = shape or {}
        own = self.faces.drawn[self.faces.ids.index(skin)]
        sliders = np.zeros_like(own)
        for slider_id, value in shape.items():
            if slider_id not in self.own_sliders and value:
                sliders += self.unit(slider_id) * value
        eye_shape = shape.get("eye_shape", 1.0)
        change = self.fit.offset - own + (eye_shape - 1.0) * self.fit.almond + sliders
        result = positions + self.carry(change, skin)

        # Her plate follows the sliders' change at the pressed vertices it's anchored to, then her
        # curve sliders (spur_length).
        plate = self.fit.plate_positions + (sliders[self.fit.plate_anchors] * self.fit.plate_anchor_weights[:, :, None]).sum(axis=1)
        base = self.fit.plate_positions
        for slider_id, value in shape.items():
            slider = self.own_sliders.get(slider_id)
            if slider is not None and slider.get("kind") == "curve" and value:
                plate = plate + curve_change(base, slider, value)
        eyes = self.carry(self.eyes[:, None].astype(np.float32), skin)[:, 0] > 0.5
        eye_uvs = self.carry(self.fit.eye_uvs, skin)
        floor = self.carry(self.fit.floor_flags[:, None].astype(np.float32), skin)[:, 0]
        floor_uvs = self.carry(self.fit.floor_uvs, skin)
        return (result, uvs, triangles, path, (plate, self.fit.plate_uvs, self.fit.plate_triangles), (eyes, eye_uvs),
                (np.round(floor).astype(np.int32), floor_uvs))


def part_out(part_id: str) -> str:
    with open(os.path.join(MANIFESTS_DIR, "parts.json"), encoding="utf-8") as f:
        return next(p["out"] for p in json.load(f)["parts"] if p["id"] == part_id)


# ---------------------------------------------------------------
# SHEETS
# ---------------------------------------------------------------

def textured(path: str, folder: str) -> str:
    """A head .glb's baked skin albedo as a PNG in folder."""
    out = os.path.join(folder, os.path.basename(path) + ".png")
    Image.fromarray((skin_albedo(path) * 255).astype(np.uint8)).save(out)
    return out


def her_eye_texture(base_part: str) -> Image.Image:
    """Her own base head's baked eye texture (the female turian's: Nyreen's)."""
    glb = Glb(os.path.join(PARTS, part_out(base_part)))
    for material in glb.json["materials"]:
        if "eye" in material["name"].lower():
            return glb.image(material["pbrMetallicRoughness"]["baseColorTexture"]["index"]).convert("RGB")
    raise ValueError(f"{base_part}: no eye material")


def fitted_sheets(args: argparse.Namespace, focus: np.ndarray, work: str, tag: str) -> None:
    """Sheets of a sex drawn on the male heads fitted to her (Fitted): each look in its skin, over
    a texture atlas of four (the skin; her eye; her head texture for her mandible plate; her head
    texture in the skin's underskin hue for her socket floor, the floor's triangles drawn as their
    own surface on copies of their vertices)."""
    data = load_sexes()[args.species][args.sex]
    female = Fitted(args.species, args.sex, args.fit)
    eye = her_eye_texture(data["base"]).resize((1024, 1024))
    her_albedo = skin_albedo(os.path.join(PARTS, part_out(data["base"])))
    her_tex = Image.fromarray((her_albedo * 255).astype(np.uint8)).resize((1024, 1024))
    looks = [data["default"]] + data.get("premades", [])
    if args.donors:
        looks = [{"label": d.replace(args.species + "_", ""), "skin_from": d, "shape": looks[0].get("shape", {})}
                 for d in args.donors.split(",")]
    views = args.views.split(",")
    quarter = np.array([0.25, 1.0], np.float32)
    for view in views:
        tiles = []
        for i, look in enumerate(looks):
            positions, uvs, triangles, path, (plate, plate_uvs, plate_triangles), (eyes, eye_uvs), (floor, floor_uvs) = female.head(
                look["skin_from"], look.get("shape"))
            atlas_uvs = uvs * quarter
            atlas_uvs[eyes] = eye_uvs[eyes] * quarter + np.array([0.25, 0.0], np.float32)
            # The floor: its triangles (all three on it, one not on its edge) on copies of their vertices.
            on_floor = (floor[triangles] > 0).all(axis=1) & (floor[triangles] == 1).any(axis=1)
            used = np.unique(triangles[on_floor])
            remap = np.full(len(positions), -1)
            remap[used] = len(positions) + np.arange(len(used))
            floor_start = len(positions) + len(used)
            points = np.concatenate([positions, positions[used], plate])
            all_uvs = np.concatenate([atlas_uvs, floor_uvs[used] * quarter + np.array([0.75, 0.0], np.float32),
                                      plate_uvs * quarter + np.array([0.5, 0.0], np.float32)])
            all_triangles = np.concatenate([triangles[~on_floor], remap[triangles[on_floor]], plate_triangles + floor_start])
            skin_tex = skin_albedo(path)
            # The skin's own underskin hue: its texels at the floor's own UVs, over their mean.
            th, tw = skin_tex.shape[:2]
            under = np.array([skin_tex[int(np.clip(uv[1] * th, 0, th - 1)), int(np.clip(uv[0] * tw, 0, tw - 1))] for uv in uvs[used]]).mean(axis=0)
            hue = under / max(under.mean(), 1e-6)
            tinted = np.clip(her_albedo.mean(axis=2)[..., None] * hue, 0, 1)
            atlas = Image.new("RGB", (4096, 1024))
            atlas.paste(Image.fromarray((skin_tex * 255).astype(np.uint8)).resize((1024, 1024)), (0, 0))
            atlas.paste(eye, (1024, 0))
            atlas.paste(her_tex, (2048, 0))
            atlas.paste(Image.fromarray((tinted * 255).astype(np.uint8)).resize((1024, 1024)), (3072, 0))
            texture = os.path.join(work, f"atlas_{i}.png")
            atlas.save(texture)
            tile = os.path.join(work, f"{view}_{i}.png")
            render(all_triangles, [points], [view], tile, labels=[look["label"]], size=args.size, focus=[focus], uvs=all_uvs,
                   textures=[texture])
            tiles.append(Image.open(tile).convert("RGB"))
        columns = min(len(tiles), 6)
        rows = (len(tiles) + columns - 1) // columns
        sheet = Image.new("RGB", (columns * tiles[0].width, rows * tiles[0].height))
        for i, tile in enumerate(tiles):
            sheet.paste(tile, ((i % columns) * tile.width, (i // columns) * tile.height))
        sheet.save(os.path.join(args.out, f"{tag}_fit_{view}.png"))


def male_sheets(args: argparse.Namespace, focus: np.ndarray, work: str, tag: str) -> None:
    """Sheets of a sex made from the male heads (FromMale)."""
    female = FromMale(args.species, args.sex)
    looks = [female.data["default"]] + female.data.get("premades", [])
    if args.heads:
        for head in args.heads.split(","):
            npc = female.head_values(head)
            his, uvs, triangles, path = female.head(head, npc, False)
            hers = female.head(head, npc)[0]
            texture = textured(path, work)
            render(triangles, [his, hers], ["front", "three_quarter", "profile"], os.path.join(args.out, f"{tag}_{head}.png"),
                   labels=["NPC", args.sex], size=300, focus=[focus] * 2, uvs=uvs, textures=[texture] * 2)
    if args.body:
        frames = []
        for hers in (False, True):
            head, _, head_triangles, _ = female.head(looks[0]["skin_from"], looks[0]["shape"], hers)
            body, body_triangles = female.body(hers)
            frames.append(np.concatenate([body, head]))
        triangles = np.concatenate([body_triangles, head_triangles + len(body)])
        render(triangles, frames, ["profile", "three_quarter", "front"], os.path.join(args.out, f"{tag}_body.png"), size=420,
               labels=["male", args.sex], focus=[np.array([0.0, 1.05, 0.0, 1.08], np.float32)] * 2)
    if args.sliders:
        frames, labels = [], []
        for slider in female.sliders():
            for end in ("min", "max"):
                positions, _, triangles, _ = female.head(looks[0]["skin_from"], {**looks[0]["shape"], slider["id"]: slider[end]})
                frames.append(positions)
                labels.append(f"{slider['label']} {end}")
        render(triangles, frames, [args.view], os.path.join(args.out, f"{tag}_sliders.png"), labels=labels,
               columns=8, size=220, focus=[focus] * len(frames))
    if not (args.heads or args.body or args.sliders):
        # The default and the premades, each in its own head's skin. Heads of other meshes
        # (LE3's krogan) render one at a time, then join into a row.
        for view in ("front", "three_quarter", "profile"):
            tiles = []
            for i, look in enumerate(looks):
                positions, uvs, triangles, path = female.head(look["skin_from"], look.get("shape"))
                tile = os.path.join(work, f"{view}_{i}.png")
                render(triangles, [positions], [view], tile, labels=[look["label"]], size=300, focus=[focus], uvs=uvs,
                       textures=[textured(path, work)])
                tiles.append(Image.open(tile).convert("RGB"))
            sheet = Image.new("RGB", (sum(t.width for t in tiles), tiles[0].height))
            for i, tile in enumerate(tiles):
                sheet.paste(tile, (i * tile.width, 0))
            sheet.save(os.path.join(args.out, f"{tag}_looks_{view}.png"))


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("out")
    parser.add_argument("--species", default="turian")
    parser.add_argument("--sex", default="female")
    parser.add_argument("--donors")
    parser.add_argument("--heads")
    parser.add_argument("--body", action="store_true")
    parser.add_argument("--sliders", action="store_true")
    parser.add_argument("--view", default="three_quarter")
    parser.add_argument("--fit", help="a fit file in faces/ (turian_female.bin): draw her on the male heads fitted to her")
    parser.add_argument("--views", default="front,three_quarter,profile")
    parser.add_argument("--size", type=int, default=300)
    parser.add_argument("--focus", help="x,y,z,half size (glTF meters): frame this instead of the head")
    args = parser.parse_args()
    focus = np.array([float(x) for x in args.focus.split(",")], np.float32) if args.focus else FOCUS.get(args.species)
    work = tempfile.mkdtemp(prefix="female_")
    tag = f"{args.species}_{args.sex}"
    if args.fit:
        fitted_sheets(args, focus, work, tag)
        return
    if load_sexes()[args.species][args.sex]["base"] == "male":
        male_sheets(args, focus, work, tag)
        return
    female = Female(args.species, args.sex)
    if args.donors:
        donors = args.donors.split(",")
        textures = [female.skin(d, work) for d in donors]
        render(female.triangles, [female.positions] * len(donors), [args.view], os.path.join(args.out, f"{tag}_donors.png"),
               labels=[d.replace(args.species + "_", "") for d in donors], columns=6, size=260,
               focus=[focus] * len(donors), uvs=female.uvs, textures=textures)
    if args.sliders:
        frames, labels = [], []
        for slider in female.sliders():
            for end in ("min", "max"):
                frames.append(female.shape({slider["id"]: slider[end]}))
                labels.append(f"{slider['label']} {end}")
        render(female.triangles, frames, [args.view], os.path.join(args.out, f"{tag}_sliders.png"), labels=labels,
               columns=8, size=220, focus=[focus] * len(frames))
    if not args.donors and not args.sliders:
        # The default and the premades, each in its skin donor's skin.
        looks = [female.data["default"]] + female.data.get("premades", [])
        frames = [female.shape(look.get("shape", {})) for look in looks]
        textures = [female.skin(look["skin_from"], work) for look in looks]
        for view in ("front", "three_quarter", "profile"):
            render(female.triangles, frames, [view], os.path.join(args.out, f"{tag}_looks_{view}.png"),
                   labels=[look["label"] for look in looks], columns=len(looks), size=300,
                   focus=[focus] * len(frames), uvs=female.uvs, textures=textures)


if __name__ == "__main__":
    main()
