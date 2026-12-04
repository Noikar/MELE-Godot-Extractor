# Reads a faces file (LexExport faces, FacesCommand.cs: version 2) and the face regions
# (Manifests/face_regions.json) for the face sliders (plan: alien-face-sliders.md, chunk 2).
# Shared by make_face_sliders.py and the developer previews; needs numpy.
import json
import os
import struct

import numpy as np

MANIFESTS_DIR = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "Manifests")


class Faces:
    """One species' faces file: the canonical head and every curated head's changes."""

    def __init__(self, path: str):
        with open(path, "rb") as f:
            data = f.read()
        self._data = data
        self._at = 0
        if self._bytes(4) != b"MEZF":
            raise ValueError(f"{path}: not a faces file")
        version = self._u32()
        if version != 2:
            raise ValueError(f"{path}: version {version}, expected 2 (re-export the faces)")
        self.species = self._string()
        vertices, bones, variants, heads, skin_bones, sections = (self._u32() for _ in range(6))

        # Bones some face moves, with their canonical local positions.
        self.bones = []
        self.bone_rest = np.zeros((bones, 3), np.float32)
        for b in range(bones):
            self.bones.append(self._string())
            self.bone_rest[b] = self._floats(3)
        self.skin_bones = [self._string() for _ in range(skin_bones)]
        self.base = self._floats(vertices * 3).reshape(vertices, 3)

        # Skinning: per vertex four (skin bone, weight) slots.
        skin = np.frombuffer(data, np.uint8, vertices * 8, self._at).reshape(vertices, 8)
        self._at += vertices * 8
        self.skin_index = skin[:, :4].astype(np.int32)
        self.skin_weight = skin[:, 4:].astype(np.float32) / 255.0

        self.sections = []
        for _ in range(sections):
            count = self._u32()
            self.sections.append(np.frombuffer(data, np.uint32, count * 3, self._at).reshape(count, 3).astype(np.int64))
            self._at += count * 12

        # Base heads: their keys, and each one's own vertices on the canonical surface (the maps
        # carry a slider onto LE3's heads and the other sex's base heads): key -> (N x 3 canonical
        # vertices, N x 3 weights), empty for the canonical mesh.
        self.variants = []
        self.variant_maps = {}
        for _ in range(variants):
            key = self._string()
            self.variants.append(key)
            count = self._u32()
            raw = np.frombuffer(data, np.uint8, count * 24, self._at).reshape(count, 24)
            self.variant_maps[key] = (raw[:, :12].copy().view(np.uint32).astype(np.int64),
                                      raw[:, 12:].copy().view(np.float32))
            self._at += count * 24

        self.ids = []
        self.variant_of = []
        self.drawn = np.zeros((heads, vertices, 3), np.float32)
        self.bone_change = np.zeros((heads, bones, 3), np.float32)
        for h in range(heads):
            self.ids.append(self._string())
            self.variant_of.append(struct.unpack_from("<H", data, self._at)[0])
            self._at += 2
            self.drawn[h] = self._floats(vertices * 3).reshape(vertices, 3)
            self.bone_change[h] = self._floats(bones * 3).reshape(bones, 3)
        del self._data

    def bone_weights(self) -> np.ndarray:
        """Per vertex, its weight on each skin bone (V x J)."""
        result = np.zeros((len(self.base), len(self.skin_bones)), np.float32)
        for k in range(4):
            np.add.at(result, (np.arange(len(self.base)), self.skin_index[:, k]), self.skin_weight[:, k])
        return result

    def triangles(self) -> np.ndarray:
        return np.concatenate(self.sections)

    def section_of(self) -> np.ndarray:
        """Each vertex's section (the first that draws it; -1 for none)."""
        result = np.full(len(self.base), -1, np.int32)
        for s in reversed(range(len(self.sections))):
            result[self.sections[s].reshape(-1)] = s
        return result

    def _bytes(self, n: int) -> bytes:
        value = self._data[self._at:self._at + n]
        self._at += n
        return value

    def _u32(self) -> int:
        value = struct.unpack_from("<I", self._data, self._at)[0]
        self._at += 4
        return value

    def _string(self) -> str:
        n = struct.unpack_from("<H", self._data, self._at)[0]
        self._at += 2
        return self._bytes(n).decode("utf-8")

    def _floats(self, n: int) -> np.ndarray:
        value = np.frombuffer(self._data, np.float32, n, self._at).copy()
        self._at += n * 4
        return value


def faces_path(parts_folder: str, species: str) -> str:
    return os.path.join(parts_folder, "faces", f"{species}.bin")


def load_regions() -> dict:
    with open(os.path.join(MANIFESTS_DIR, "face_regions.json"), encoding="utf-8") as f:
        return json.load(f)


def smoothstep(edge0: float, edge1: float, x: np.ndarray) -> np.ndarray:
    t = np.clip((x - edge0) / (edge1 - edge0), 0.0, 1.0)
    return t * t * (3.0 - 2.0 * t)


def volume_strength(points: np.ndarray, volume: dict, side: int = 0) -> np.ndarray:
    """A soft volume's strength at each point (0-1): an ellipsoid ("center", "radii", meters),
    full inside and fading to nothing over "falloff" meters past its surface; "mirror" adds
    the copy across Z = 0. side 1 or -1 keeps only the copy on that side of Z = 0 (the
    original is the side its center is on)."""
    centers = [np.array(volume["center"], np.float32)]
    if volume.get("mirror"):
        centers.append(centers[0] * np.array([1, 1, -1], np.float32))
    if side:
        centers = [c for c in centers if (1 if c[2] >= 0 else -1) == side]
    radii = np.array(volume["radii"], np.float32)
    result = np.zeros(len(points), np.float32)
    for center in centers:
        # Distance outside the ellipsoid, approximately: its scaled radius past 1, in meters
        # along its smallest radius.
        scaled = np.linalg.norm((points - center) / radii, axis=1)
        outside = np.maximum(scaled - 1.0, 0.0) * radii.min()
        result = np.maximum(result, 1.0 - smoothstep(0.0, volume.get("falloff", 0.02), outside))
    return result


def region_masks(faces: Faces, species_regions: dict) -> tuple[list[str], np.ndarray]:
    """Each region's share of each vertex (R x V), summing to at most 1 per vertex.

    Regions are soft volumes in the canonical base head's space: ellipsoids ("center",
    "radii", meters, glTF space: +X forward, +Y up, +Z the head's right), full inside and
    fading to nothing over "falloff" meters past their surface; "mirror" adds the copy across
    Z = 0. Where regions overlap they split the vertex by their strength; what no volume
    reaches stays with no region (the neck and the back of the skull: no slider moves them,
    and the neck keeps meeting the body). A region's "bones" claim the vertices weighted to
    them first, by their weight, so a part that moves as one (a turian's mandibles) stays in
    one region; the volumes share what's left. A section listed in "rigid_sections" (the
    eyeballs, an asari's lashes) goes wholly to its region, so it moves without bending away
    from its neighbors.
    """
    regions = species_regions["regions"]
    names = [r["id"] for r in regions]
    strength = np.zeros((len(regions), len(faces.base)), np.float32)
    for r, region in enumerate(regions):
        for volume in region["volumes"]:
            strength[r] = np.maximum(strength[r], volume_strength(faces.base, volume))
    total = strength.sum(axis=0)
    masks = np.where(total > 1.0, strength / np.maximum(total, 1e-9), strength)

    weights = faces.bone_weights()
    owned = np.zeros_like(masks)
    for r, region in enumerate(regions):
        for bone in region.get("bones", []):
            # A bone the head doesn't weigh (turians have no lip corners) claims nothing.
            if bone in faces.skin_bones:
                owned[r] += weights[:, faces.skin_bones.index(bone)]
    masks = owned + masks * np.clip(1.0 - owned.sum(axis=0), 0.0, 1.0)

    section = faces.section_of()
    for index, region in species_regions.get("rigid_sections", {}).items():
        rigid = section == int(index)
        masks[:, rigid] = 0.0
        masks[names.index(region), rigid] = 1.0
    return names, masks


def eyeball_rings(faces: Faces, species_regions: dict) -> list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]]:
    """Per eye, what holds the eyeball in its lids (face_regions.json "eyeballs"): its vertices,
    its ring (the vertices of the other drawn sections within "ring" meters of it on the average
    face: the lids' rims, and a krogan's deep socket), and both as offsets from the ring's middle
    on the average face. Empty when the species lists no eyeballs.

    The NPC faces' eyeballs sit where their rings put them: moved with the ring's middle and
    scaled by its spread, they land within 0.3-0.8 mm of each NPC's own (median), so the sliders
    place them that way too (follow_lids)."""
    setting = species_regions.get("eyeballs")
    if not setting:
        return []
    average = faces.base.astype(np.float64) + faces.drawn.mean(axis=0, dtype=np.float64)
    section = faces.section_of()
    eyeball = np.flatnonzero(section == int(setting["section"]))
    rigid = {int(k) for k in species_regions.get("rigid_sections", {})} | {int(setting["section"])}
    others = np.flatnonzero((section >= 0) & ~np.isin(section, list(rigid)))
    rings = []
    # One eye a side of the face (Z = 0).
    for side in (1.0, -1.0):
        ball = eyeball[average[eyeball, 2] * side > 0.0]
        nearest = np.full(len(others), np.inf)
        for b in ball:
            nearest = np.minimum(nearest, np.linalg.norm(average[others] - average[b], axis=1))
        ring = others[nearest < float(setting["ring"])]
        middle = average[ring].mean(axis=0)
        rings.append((ball, ring, average[ring] - middle, average[ball] - middle))
    return rings


def follow_lids(unit: np.ndarray, rings: list) -> None:
    """Replaces each eyeball's change in a slider's unit (or any linear change) with where its
    ring puts it: the ring's mean move plus its spread's change (the least-squares uniform scale
    about its middle) times the eyeball's offset from that middle. Linear in the change, so units
    still add up."""
    for ball, ring, ring_offsets, ball_offsets in rings:
        delta = unit[ring].astype(np.float64)
        move = delta.mean(axis=0)
        scale = float((ring_offsets * (delta - move)).sum() / (ring_offsets * ring_offsets).sum())
        unit[ball] = move + scale * ball_offsets


def teeth_rings(faces: Faces, species_regions: dict) -> list[tuple[np.ndarray, np.ndarray, np.ndarray]]:
    """Per tooth, what holds it (face_regions.json "teeth"): its vertices and, per vertex, its
    "neighbors" nearest vertices of the head surface on the average face, with inverse-square
    distance weights summing to 1. A tooth is an island of the head's first section, its seam
    copies welded by exact position, with at most "max_vertices" welded vertices; the head
    surface is the largest island. Empty when the species lists no teeth.

    A turian's upper teeth sit under the mouth plate: sliders that pull the plate in (Mouth
    protrusion down, Mouth height up, Mouth width down, Nose plate length up) left the teeth where
    they were, and their tips came through (QA qa-0-59-0-32, 2026-12-04). Moving each tooth whole
    with the gum around it wasn't enough (the plate over a tip moves more than the gum), so each
    vertex follows its own nearest surface: the tips the plate, the roots the gum (follow_teeth)."""
    setting = species_regions.get("teeth")
    if not setting:
        return []
    average = faces.base.astype(np.float64) + faces.drawn.mean(axis=0, dtype=np.float64)
    triangles = faces.sections[0]
    # Seam copies share their exact position: one welded id per position.
    _, welded = np.unique(faces.base, axis=0, return_inverse=True)
    welded = welded.ravel()
    parent = np.arange(int(welded.max()) + 1)

    def root(x: int) -> int:
        while parent[x] != x:
            parent[x] = parent[parent[x]]
            x = parent[x]
        return x

    for a, b, c in welded[triangles]:
        ra = root(int(a))
        parent[root(int(b))] = ra
        parent[root(int(c))] = ra
    # Islands in order of their first vertex, the order the game finds them in.
    used = np.unique(triangles.reshape(-1))
    roots = np.array([root(int(welded[v])) for v in used])
    _, first = np.unique(roots, return_index=True)
    islands = [used[roots == roots[i]] for i in sorted(first)]
    sizes = [len(np.unique(welded[island])) for island in islands]
    surface = islands[int(np.argmax(sizes))]
    count = int(setting["neighbors"])
    rings = []
    for island, size in zip(islands, sizes):
        if size > int(setting["max_vertices"]):
            continue
        distance = np.linalg.norm(average[island][:, None, :] - average[surface][None, :, :], axis=2)
        # Nearest first, ties by vertex index (stable), as the game sorts them.
        order = np.argsort(distance, axis=1, kind="stable")[:, :count]
        near = np.take_along_axis(distance, order, axis=1)
        share = 1.0 / np.maximum(near, 1e-6) ** 2
        rings.append((island, surface[order], share / share.sum(axis=1, keepdims=True)))
    return rings


def follow_teeth(unit: np.ndarray, rings: list) -> None:
    """Replaces each tooth vertex's change in a slider's unit (or any linear change) with its
    nearest surface vertices' weighted change (teeth_rings). Linear, so units still add up."""
    for tooth, neighbors, share in rings:
        unit[tooth] = (unit[neighbors].astype(np.float64) * share[:, :, None]).sum(axis=1)
