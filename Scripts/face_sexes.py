# The other sex's heads (plan: alien-face-sliders.md, chunks 3-4): applies Manifests/face_sexes.json
# to a species' other-sex base head and renders developer sheets. The reference for the game's
# port (chunk 5):
#
#   - Shape: the male sliders carried onto her through her variant in the faces file (each of her
#     vertices a point on the canonical surface: her change = the weighted canonical changes),
#     plus her own sliders ("sliders": a "curve" slider lengthens or shortens a part found by its
#     centerline, e.g. the female turian's cheek spur).
#   - Skin: a male head's skin drawn through the UV map (FaceSexes.cs): each of her texels shows
#     the male texture at the UV the map gives for that head's layout. The game recolors the
#     male skin shader that way; these sheets use the donor's baked albedo (his own colors).
#
# Needs the species' faces file, UV map, base head, and male heads exported into
# <project>/GameData/parts, numpy, Pillow, and Blender (face_sheets.py):
#   python face_sexes.py <out folder> [--species turian] [--sex female]
#       [--donors <head id>,...]   one sheet of the base head in each donor's skin
#       [--sliders]                every slider's extremes on her base head
import argparse
import io
import json
import os
import struct
import tempfile

import numpy as np
from PIL import Image

from face_data import MANIFESTS_DIR, Faces, faces_path, load_regions, region_masks, smoothstep
from face_sheets import render
from make_face_sliders import PROJECT, slider_shape

PARTS = os.path.join(PROJECT, "GameData", "parts")
# Framing per species: center (glTF) and half size.
FOCUS = {"turian": np.array([-0.04, 1.74, 0.0, 0.19], np.float32)}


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


class Female:
    """A species' other-sex base head with the male sliders and her own."""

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
            shape = slider_shape(self.faces, self.masks[self.region_names.index(slider["region"])], slider)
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


def part_out(part_id: str) -> str:
    with open(os.path.join(MANIFESTS_DIR, "parts.json"), encoding="utf-8") as f:
        return next(p["out"] for p in json.load(f)["parts"] if p["id"] == part_id)


# ---------------------------------------------------------------
# SHEETS
# ---------------------------------------------------------------

def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("out")
    parser.add_argument("--species", default="turian")
    parser.add_argument("--sex", default="female")
    parser.add_argument("--donors")
    parser.add_argument("--sliders", action="store_true")
    parser.add_argument("--view", default="three_quarter")
    args = parser.parse_args()
    female = Female(args.species, args.sex)
    focus = FOCUS.get(args.species)
    work = tempfile.mkdtemp(prefix="female_")
    tag = f"{args.species}_{args.sex}"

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
