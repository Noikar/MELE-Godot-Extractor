# Tests the alien face sliders for clipping and folds (plan: face-shape-space.md, chunk 2).
#
# Every shape tested is the species' average face plus slider values, in drawn positions
# (faces/<species>.bin and face_sliders.json, rebuilt as the game does). The measures are about
# what can be seen, because the heads intersect themselves by design (a turian's mandible
# plates sink into his cheeks, and that overlap slides from face to face). A triangle is seen
# when some camera around the head (VIEWS) faces it with nothing in between. Against the NPCs'
# real faces (made by artists, so what they show is allowed):
#   - revealed: the area (square millimeters) of triangles around the eyes (SCOPE) no NPC face
#     shows that this shape shows (a lid pulled off its eyeball, the socket behind it);
#   - covered: the area of triangles around the eyes every NPC face shows that this shape hides
#     (a lid swallowed by the brow);
#   - eye: the share of the eyeballs' area that's seen (sunk into the socket, or bulging);
#   - poke: the share of the eyeballs' area no NPC face shows that this shape shows (an eyeball
#     through its lid);
#   - flipped and collapsed: the area of seen triangles anywhere whose normal turns past 90
#     degrees from the average face's, or that shrink below a tenth of their area there.
# Revealed and covered stay around the eyes because elsewhere they flagged only harmless things
# (2026-12-02's visual pass: the mouth's inside through the gaps, a krogan's cheek creases turning,
# an asari's crest strands overlapping); the one clipping found away from the eyes, a salarian's
# jaw, is judged from renders.
# A shape fails when a measure goes past what the NPCs' faces show among themselves (each
# against all the others: calibrate).
#
# Phases (each needs the ones before it; results go to <out>/<species>_<phase>.json):
#   calibrate  what the NPCs' real faces show, and each one's measures against the others (the
#              bounds), and each preset's (the average plus its slider values: these should pass)
#   singles    each slider alone across its range: its clean interval around 0
#   pairs      a grid over each pair of sliders that can touch (same or neighboring regions),
#              inside both clean intervals: the pairs that fail together (coupled)
#   random     faces drawn at random inside the clean intervals: problems needing three sliders
#
# Runs in headless Blender (mathutils.bvhtree), one species and phase per process:
#   blender -b --python Scripts/face_audit.py -- <species> <phase> [--out <folder>] [--parts <parts>]
import argparse
import json
import os
import sys
import time

import numpy as np
from mathutils.bvhtree import BVHTree

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from face_data import MANIFESTS_DIR, Faces, faces_path, load_regions, region_masks  # noqa: E402
from make_face_sliders import PROJECT, RANGE_SCALE, slider_shape  # noqa: E402

# Regions whose sliders can push into each other's (the pairs phase also tests every pair
# inside one region).
NEIGHBORS = [("eyes", "brow"), ("eyes", "cheeks"), ("nose", "mouth"), ("mandibles", "mouth"), ("mandibles", "jaw"),
             ("mouth", "jaw"), ("cheeks", "mandibles"), ("brow", "nose"), ("cheeks", "nose"), ("cheeks", "jaw"),
             ("brow", "crest")]
SINGLE_STEPS = 61
PAIR_STEPS = 13
RANDOM_FACES = 2000
# Square millimeters any area measure may move by without failing (a 3 mm patch).
NOISE = 10.0
# The share of the eyeballs' area the poke measure may move by (about a triangle).
EYE_NOISE = 0.01
# The regions whose revealed and covered area counts (a triangle counts when they hold half of it).
SCOPE = ("eyes", "brow")
# How far past the NPCs' extremes the seen share of the eyeballs may go, in their spread.
EYE_MARGIN = 1.5


def view_directions() -> np.ndarray:
    """Cameras around the head (glTF: +X forward, +Y up): eight around at three heights, and
    one above; none from below, which looks into the neck."""
    views = [(0.0, 1.0, 0.0)]
    for elevation in (-25.0, 15.0, 50.0):
        for azimuth in range(0, 360, 45):
            e, a = np.radians(elevation), np.radians(azimuth)
            views.append((np.cos(e) * np.cos(a), np.sin(e), np.cos(e) * np.sin(a)))
    return np.array(views)


VIEWS = view_directions()


class Audit:
    def __init__(self, species: str, parts: str):
        self.species = species
        self.faces = faces = Faces(faces_path(parts, species))
        regions = load_regions()["species"][species]
        with open(os.path.join(MANIFESTS_DIR, "face_sliders.json"), encoding="utf-8") as f:
            self.data = json.load(f)["species"][species]
        names, masks = region_masks(faces, regions)
        self.sliders = self.data["sliders"]
        self.ids = [s["id"] for s in self.sliders]
        self.units = np.stack([slider_shape(faces, names, masks, s).astype(np.float64) for s in self.sliders])
        self.average = (faces.base + faces.drawn.mean(axis=0)).astype(np.float64)
        self.values = {head: np.array(v, np.float64) for head, v in self.data["values"].items()}

        self.triangles = faces.triangles()
        self.tri_list = self.triangles.tolist()
        section = np.concatenate([np.full(len(s), i) for i, s in enumerate(faces.sections)])
        eye_sections = [int(k) for k, v in regions.get("rigid_sections", {}).items() if v == "eyes"]
        # The eyeballs: the largest rigid eye section (an asari's other one is her lashes).
        eyeball = max(eye_sections, key=lambda s: len(faces.sections[s]))
        self.eyeball = section == eyeball
        self.normal0, self.area0 = self._normals(self.average)
        # The triangles whose revealed and covered area counts.
        scope = masks[[names.index(n) for n in SCOPE if n in names]].sum(axis=0)
        self.scope = scope[self.triangles].mean(axis=1) >= 0.5
        # What the NPCs' faces show, set by calibrate (seen_by: per triangle, how many show it).
        self.seen_by = np.zeros(len(self.triangles), np.int32)
        self.seen_count = 0

    def shape(self, values: np.ndarray) -> np.ndarray:
        return self.average + np.tensordot(values, self.units, axes=1)

    def npc_face(self, h: int) -> np.ndarray:
        return (self.faces.base + self.faces.drawn[h]).astype(np.float64)

    def _normals(self, points: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
        a, b, c = (points[self.triangles[:, k]] for k in range(3))
        cross = np.cross(b - a, c - a)
        area = np.linalg.norm(cross, axis=1)
        return cross / np.maximum(area, 1e-20)[:, None], area / 2

    def seen(self, points: np.ndarray, which: np.ndarray) -> np.ndarray:
        """Which of the triangles asked about (a mask) some camera sees."""
        normal, _ = self._normals(points)
        centers = points[self.triangles].mean(axis=1) + normal * 1e-4
        tree = BVHTree.FromPolygons(points.tolist(), self.tri_list, all_triangles=True)
        asked = np.flatnonzero(which)
        facing = normal[asked] @ VIEWS.T > 0.05
        views = VIEWS.tolist()
        result = np.zeros(len(self.triangles), bool)
        for t, faces_view in zip(asked.tolist(), facing):
            origin = centers[t].tolist()
            for v in np.flatnonzero(faces_view).tolist():
                if tree.ray_cast(origin, views[v], 2.0)[0] is None:
                    result[t] = True
                    break
        return result

    def measure(self, points: np.ndarray, seen_by: np.ndarray | None = None, count: int = 0) -> dict:
        """The measures against what the NPC faces show (seen_by over count faces; by default
        all of them)."""
        if seen_by is None:
            seen_by, count = self.seen_by, self.seen_count
        # The eyeballs have their own measure (their triangles are large: a lid moving a
        # millimeter covers several).
        never = (seen_by == 0) & ~self.eyeball & self.scope
        always = (seen_by == count) & ~self.eyeball & self.scope
        seen = self.seen(points, never | always | self.eyeball)
        normal, area = self._normals(points)
        solid = (seen_by > 0) & (self.area0 > 1e-12)
        flipped = solid & ((normal * self.normal0).sum(axis=1) < 0)
        collapsed = solid & (area < 0.1 * self.area0)
        return {
            "revealed": round(float(area[never & seen].sum()) * 1e6, 2),
            "covered": round(float(area[always & ~seen].sum()) * 1e6, 2),
            "eye": round(float(area[self.eyeball & seen].sum() / max(area[self.eyeball].sum(), 1e-12)), 4),
            "poke": round(float(area[self.eyeball & seen & (seen_by == 0)].sum() / max(area[self.eyeball].sum(), 1e-12)), 4),
            "flipped": round(float(self.area0[flipped].sum()) * 1e6, 2),
            "collapsed": round(float(self.area0[collapsed].sum()) * 1e6, 2),
        }


def bounds(calibration: dict) -> dict:
    """What a shape may show: past what most NPC faces show against the others (the 95th
    percentile: a few NPC faces are odd ones out), with some room and at least NOISE square
    millimeters (EYE_NOISE of the eyeballs for poke); the eye's share between the NPCs' extremes
    and EYE_MARGIN of their spread. Narrower flagged turian brows that read fine: a turian
    eyeball is a few big triangles, so its seen share jumps in steps of about 0.014. An eyeball
    through its lid is the poke measure."""
    faces = list(calibration["faces"].values())
    eye = [f["eye"] for f in faces]
    spread = max(eye) - min(eye)

    def typical(key: str, noise: float = NOISE) -> float:
        return round(1.25 * float(np.percentile([f[key] for f in faces], 95)) + noise, 4)

    return {key: typical(key) for key in ("revealed", "covered", "flipped", "collapsed")} | {
        "poke": typical("poke", EYE_NOISE),
        "eye": [round(min(eye) - EYE_MARGIN * spread, 4), round(max(eye) + EYE_MARGIN * spread, 4)],
    }


def failures(result: dict, limit: dict) -> list[str]:
    reasons = [k for k in ("revealed", "covered", "poke", "flipped", "collapsed") if result[k] > limit[k]]
    if not limit["eye"][0] <= result["eye"] <= limit["eye"][1]:
        reasons.append("eye sunk" if result["eye"] < limit["eye"][0] else "eye bulging")
    return reasons


def load(out: str, species: str, phase: str) -> dict:
    with open(os.path.join(out, f"{species}_{phase}.json"), encoding="utf-8") as f:
        return json.load(f)


def save(out: str, species: str, phase: str, result: dict) -> None:
    os.makedirs(out, exist_ok=True)
    with open(os.path.join(out, f"{species}_{phase}.json"), "w", encoding="utf-8", newline="\n") as f:
        json.dump(result, f, indent=1)


def calibrate(audit: Audit) -> dict:
    faces = audit.faces
    every = np.ones(len(audit.triangles), bool)
    shown = np.stack([audit.seen(audit.npc_face(h), every) for h in range(len(faces.ids))])
    audit.seen_by, audit.seen_count = shown.sum(axis=0).astype(np.int32), len(faces.ids)
    result = {"seen_by": audit.seen_by.tolist(), "seen_count": audit.seen_count, "faces": {}, "presets": {}}
    for h, head in enumerate(faces.ids):
        # Each NPC face against the others.
        result["faces"][head] = audit.measure(audit.npc_face(h), audit.seen_by - shown[h], audit.seen_count - 1)
    result["bounds"] = limit = bounds(result)
    result["average"] = audit.measure(audit.average)
    for head in faces.ids:
        measured = audit.measure(audit.shape(audit.values[head]))
        result["presets"][head] = {**measured, "fails": failures(measured, limit)}
    return result


def slider_span(audit: Audit, k: int) -> tuple[float, float]:
    """The span to sweep: the slider's range and 1.5x its NPCs' extremes, whichever is wider."""
    slider = audit.sliders[k]
    npc = np.array([audit.values[h][k] for h in slider["parts"][0]["coefficients"]])
    return min(slider["min"], RANGE_SCALE * float(npc.min())), max(slider["max"], RANGE_SCALE * float(npc.max()))


def singles(audit: Audit, limit: dict) -> dict:
    result = {}
    for k, slider_id in enumerate(audit.ids):
        low, high = slider_span(audit, k)
        steps = np.unique(np.concatenate([np.linspace(low, 0, SINGLE_STEPS // 2 + 1), np.linspace(0, high, SINGLE_STEPS // 2 + 1)]))
        samples = []
        for value in steps:
            values = np.zeros(len(audit.ids))
            values[k] = value
            measured = audit.measure(audit.shape(values))
            samples.append({"value": round(float(value), 3), **measured, "fails": failures(measured, limit)})
        # The clean interval: from 0 outward to the last passing step before the first failure.
        clean = [0.0, 0.0]
        for direction, end in ((-1, 0), (1, 1)):
            ordered = sorted((s for s in samples if s["value"] * direction >= 0), key=lambda s: abs(s["value"]))
            for sample in ordered:
                if sample["fails"]:
                    break
                clean[end] = sample["value"]
        result[slider_id] = {"span": [round(low, 3), round(high, 3)], "range": [audit.sliders[k]["min"], audit.sliders[k]["max"]],
                             "clean": clean, "samples": samples}
        print(f"{audit.species} {slider_id}: clean {clean[0]:+.2f}..{clean[1]:+.2f} (range {audit.sliders[k]['min']:+.2f}.."
              f"{audit.sliders[k]['max']:+.2f})", flush=True)
    return result


def pair_list(audit: Audit) -> list[tuple[int, int]]:
    regions = [s["region"] for s in audit.sliders]
    touching = {frozenset(p) for p in NEIGHBORS}
    pairs = []
    for a in range(len(regions)):
        for b in range(a + 1, len(regions)):
            if regions[a] == regions[b] or frozenset((regions[a], regions[b])) in touching:
                pairs.append((a, b))
    return pairs


def clean_ranges(audit: Audit, single: dict) -> np.ndarray:
    """Each slider's clean interval, inside its range (K x 2)."""
    return np.array([[max(single[i]["clean"][0], s["min"]), min(single[i]["clean"][1], s["max"])]
                     for i, s in zip(audit.ids, audit.sliders)])


def pairs(audit: Audit, limit: dict, single: dict) -> dict:
    clean = clean_ranges(audit, single)
    result = {}
    for a, b in pair_list(audit):
        grid_a = np.linspace(clean[a, 0], clean[a, 1], PAIR_STEPS)
        grid_b = np.linspace(clean[b, 0], clean[b, 1], PAIR_STEPS)
        fails = np.zeros((PAIR_STEPS, PAIR_STEPS), np.int8)
        reasons: dict[str, int] = {}
        for i, va in enumerate(grid_a):
            for j, vb in enumerate(grid_b):
                values = np.zeros(len(audit.ids))
                values[a], values[b] = va, vb
                why = failures(audit.measure(audit.shape(values)), limit)
                fails[i, j] = bool(why)
                for reason in why:
                    reasons[reason] = reasons.get(reason, 0) + 1
        key = f"{audit.ids[a]}+{audit.ids[b]}"
        result[key] = {"a": [round(float(v), 3) for v in grid_a], "b": [round(float(v), 3) for v in grid_b],
                       "fails": fails.tolist(), "reasons": reasons}
        if fails.any():
            print(f"{audit.species} {key}: {int(fails.sum())} of {fails.size} fail {reasons}", flush=True)
    return result


def random_faces(audit: Audit, limit: dict, single: dict) -> dict:
    clean = clean_ranges(audit, single)
    rng = np.random.default_rng(7)
    failed = []
    counts: dict[str, int] = {}
    for n in range(RANDOM_FACES):
        values = rng.uniform(clean[:, 0], clean[:, 1])
        measured = audit.measure(audit.shape(values))
        why = failures(measured, limit)
        for reason in why:
            counts[reason] = counts.get(reason, 0) + 1
        if why:
            failed.append({"values": [round(float(v), 3) for v in values], **measured, "fails": why})
    print(f"{audit.species} random: {len(failed)} of {RANDOM_FACES} fail {counts}", flush=True)
    return {"faces": RANDOM_FACES, "counts": counts, "failed": failed}


def main() -> None:
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    parser = argparse.ArgumentParser()
    parser.add_argument("species")
    parser.add_argument("phase", choices=["calibrate", "singles", "pairs", "random"])
    parser.add_argument("--parts", default=os.path.join(PROJECT, "GameData", "parts"))
    parser.add_argument("--out", default=os.path.join(PROJECT, "Tools", "LexExport", "Audit"))
    args = parser.parse_args(argv)
    started = time.time()
    audit = Audit(args.species, args.parts)
    if args.phase == "calibrate":
        result = calibrate(audit)
        failing = {h: p["fails"] for h, p in result["presets"].items() if p["fails"]}
        print(json.dumps({"average": result["average"], "bounds": result["bounds"], "failing presets": failing}))
    else:
        calibration = load(args.out, args.species, "calibrate")
        audit.seen_by, audit.seen_count = np.array(calibration["seen_by"], np.int32), calibration["seen_count"]
        limit = calibration["bounds"]
        if args.phase == "singles":
            result = singles(audit, limit)
        else:
            single = load(args.out, args.species, "singles")
            result = pairs(audit, limit, single) if args.phase == "pairs" else random_faces(audit, limit, single)
    result["sliders"] = audit.ids
    save(args.out, args.species, args.phase, result)
    print(f"{args.species} {args.phase}: done in {time.time() - started:.0f} s", flush=True)


if __name__ == "__main__":
    main()
