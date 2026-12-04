# Writes face_sliders.json: the alien face sliders (plan: alien-face-sliders.md, chunk 2).
#
# Each region of face_regions.json gets the principal components of how the species' curated
# NPC faces differ there: the faces' drawn changes from the canonical head (faces/<species>.bin,
# LexExport faces), each cut to the region by its soft mask. A slider is stored as coefficients
# over head ids, never as vertex data, so nothing of EA's ships: every client rebuilds the same
# slider from the faces its own extractor wrote, as
#     vertex change per unit = mask(region) * sum(coefficient[head] * drawn change[head])
#     bone change per unit   = sum(coefficient[head] * bone change[head]), the region's bones
# (a face bone belongs to the region its weighted vertices mostly lie in). One unit is one
# standard deviation among the NPCs; each slider runs to 1.5 times the most extreme NPC either
# way (the plan's pick), and every head's own values are listed, so picking a head sets them.
#
# Signs are fixed (positive pushes the region outward on average), so the result is the same
# on every run. Each region keeps its components in order until they hold TARGET_SHARE of its
# variance, skipping those that barely move anything (MIN_TARGET_MOVE), plus later ones that
# still move a lot (MIN_REACH, MAX_WANTED); at most MAX_PER_REGION. A head far out on its own
# (OUTLIER) is left out of its region's components.
#
# Run after the faces files are exported into the project's GameData/parts/ (needs numpy):
#   python Scripts/make_face_sliders.py [--parts <parts folder>] [--report]
import argparse
import json
import os
import sys

import numpy as np

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from face_data import MANIFESTS_DIR, Faces, eyeball_rings, faces_path, follow_lids, follow_teeth, load_regions, region_masks, teeth_rings, volume_strength  # noqa: E402

PROJECT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..")
SPECIES = ["turian", "salarian", "krogan", "asari"]
# 2: a slider's "parts" (one per region it moves), for the merged sliders.
VERSION = 2

# Each slider's range: this times the most extreme NPC's value, either way.
RANGE_SCALE = 1.5
# Each region keeps components until its sliders hold TARGET_SHARE of its variance (the shape
# space plan: at least 90% of how the NPCs differ there), at most MAX_PER_REGION of them.
TARGET_SHARE = 0.90
MAX_PER_REGION = 5
# Past TARGET_SHARE, a component is still kept when its range moves some vertex MIN_REACH (a
# crest's second way of differing is a few percent of the first's variance but centimeters
# long), or while the region has fewer than MAX_WANTED sliders when it holds MIN_SHARE of the
# variance and moves some vertex MIN_MOVE. Components under MIN_SMALL_SHARE are one odd NPC,
# not a way faces differ.
MIN_REACH = 0.012
MIN_SHARE = 0.04
MIN_MOVE = 0.003
MIN_SMALL_SHARE = 0.005
# Krogan have only 32 curated heads, and past the third component a region's changes barely
# show (contact sheets, 2026-11-30).
MAX_WANTED = {"krogan": 3}
# A component the region needs to reach TARGET_SHARE is kept from this reach on (a turian's
# cheeks differ by a few millimeters in all).
MIN_TARGET_MOVE = 0.002
# A head this many standard deviations out on a component is that one NPC's oddity (asari jaw:
# one face at 7.3). It's left out of its region's components, so they describe the others, and
# its values are still its projection onto them.
OUTLIER = 5.0
# Components of different regions whose values across the NPCs correlate this strongly are
# one way faces differ that the regions cut apart (a salarian's brow ridge, eye size,
# cheekbones, and nose ridge all at 0.95-1.00): moved alone, one leaves the lids behind the
# eyeballs, so they merge into one slider with a part per region (the clipping audit,
# face_audit.py, 2026-12-02). A merged slider holds at most one component of
# each region.
COUPLED = 0.9
# Regions never merged with others, so their components stay sliders of their own (a krogan's
# nose plate: merged into the snout sliders, every snout slider bent the plate; our pick,
# 2026-12-04, keeps them as plate sliders, so presets still rebuild each NPC's plate).
UNCOUPLED: dict[str, tuple[str, ...]] = {"krogan": ("nose",)}

# Hand edits after naming every slider (2026-12-04, QA qa-0-59-0-25-4 to -6), by slider
# id after the merges above:
# Sliders that move together as one: (id kept, ids merged into it, range factor). Each member
# counts one standard deviation, so the merged slider moves all of them equally; a factor under
# 1 trims both ends (asari cheek widths: both at an end were too much).
HAND_MERGES: dict[str, list[tuple[str, list[str], float]]] = {
    "salarian": [("cheeks_4", ["cheeks_3"], 1.0)],
    "krogan": [("eyes_1", ["eyes_2"], 1.0)],
    "asari": [("cheeks_3", ["cheeks_4"], 0.85)],
}
# Sliders left out: they barely change the face (presets lose that little).
# Salarian Chin point and Chin projection only moved the area under the chin (found in QA, 2026-12-04);
# krogan Lip curl and Lower lip moved the mouth 3-6 mm rms (QA qa-0-59-0-30-4); turian Cheek hollows
# (QA qa-0-59-0-32).
REMOVED: dict[str, tuple[str, ...]] = {"turian": ("cheeks_4",), "salarian": ("jaw_1", "jaw_2"), "krogan": ("jaw_3", "mouth_4", "mouth_5"), "asari": ("nose_5", "jaw_1", "jaw_2")}
# Sliders shown on another region's tab (krogan: Plate angle, which bends the headplate's rim,
# on Headplate; asari: Eye socket on Eyes).
TABS: dict[str, dict[str, str]] = {"krogan": {"nose_3": "crest"}, "asari": {"cheeks_5": "eyes"}}
# Soft volumes (face_regions.json's kind) limiting a slider's own part, so it leaves the rest of
# its region alone: krogan Lower eye moved the jowl by the mouth corner too. A volume marked
# "exclude" works the other way: the part fades out inside it (part_strength).
# The krogan mouth sliders (Snout length, drop, and width until 0.59.0.31) bent the band between
# the upper lip and the headplate's rim, which the mouth region's falloff spans (52% of the move at its foot, 23% near the top; QA qa-0-59-0-29-2):
# they now fade out from the upper lip's top crease (y about 1.65-1.665), and leave the band to the
# nose sliders and Plate angle. A sharper fade (6 mm) tore the crease at Mouth height's ends.
KROGAN_UNDER_RIM = {"center": [0.29, 1.69, 0.0], "radii": [0.06, 0.03, 0.10], "falloff": 0.014, "exclude": True}
PART_VOLUMES: dict[str, dict[str, list[dict]]] = {
    "krogan": {"cheeks_5": [{"center": [0.235, 1.68, 0.085], "radii": [0.03, 0.018, 0.035], "falloff": 0.02, "mirror": True}],
               "mouth_1": [KROGAN_UNDER_RIM], "mouth_2": [KROGAN_UNDER_RIM], "mouth_3": [KROGAN_UNDER_RIM]},
    # A salarian's lower lip and chin are one bulb on one bone (jawBone): Lip size leaves its bottom
    # edge, the chin, alone (our pick, 2026-12-04, QA qa-0-59-0-25-4-retest).
    "salarian": {"mouth_3": [{"center": [0.04, 1.62, 0.0], "radii": [0.06, 0.028, 0.06], "falloff": 0.008, "exclude": True}]},
}

# Labels for merged sliders, by species and the slider's id (its primary part's), where the
# primary part's own label doesn't say what the whole does.
MERGED_LABELS: dict[str, dict[str, str]] = {
    "turian": {"eyes_1": "Eye protrusion", "mouth_1": "Mouth protrusion"},
    "salarian": {"eyes_1": "Eye height", "eyes_2": "Eye protrusion", "eyes_3": "Eye spacing"},
    "krogan": {"eyes_1": "Eye depth"},
    "asari": {"eyes_1": "Eye protrusion"},
}

# The labels per species, region, and kept component, named for what each does at its maximum
# (relabeled 2026-12-03 from measured moves per region and the contact sheets, after the
# merges). A component without one is "<Region> <n>". A label starting with "-" flips the
# slider, so its name reads left to right (more is wider, longer, higher); a flip changes the
# sign of saved values, LIMITS, AUDITED, and face_sexes.json's shapes for that slider. Merged
# sliders take their name from MERGED_LABELS and their sign from their primary part's label
# here; a merged-away component's label isn't shown.
LABELS: dict[str, dict[str, list[str]]] = {
    "turian": {
        "brow": ["Brow ridge", "Brow height", "Brow overhang", "Forehead height"],
        "eyes": ["Eye protrusion", "Eye spacing"],
        "cheeks": ["Cheekbones", "Cheek width", "Cheek fullness", "Cheek hollows"],
        "nose": ["Nose plate length", "Nose tip height", "Nose tip length", "Nose width"],
        "mandibles": ["Mandible length", "Mandible droop", "-Mandible flare"],
        "mouth": ["Mouth protrusion", "-Mouth height", "Mouth width"],
        "jaw": ["Chin"],
        "crest": ["Crest length", "Crest rise"],
    },
    "salarian": {
        "brow": ["Brow ridge", "Brow height", "Brow width"],
        "eyes": ["-Eye height", "Eye protrusion", "Eye spacing"],
        "cheeks": ["Cheekbones", "Cheek fullness", "-Cheek fullness", "Cheek width", "Cheekbone width"],
        "nose": ["Nose ridge", "Nose bridge", "Nose width", "-Nose width"],
        "mouth": ["Mouth protrusion", "Mouth height", "Lip size", "Mouth width"],
        "jaw": ["Chin point", "-Chin projection"],
        "crest": ["Horn angle", "Horn size", "-Horn shape"],
    },
    "krogan": {
        "brow": ["Brow drop", "Brow projection", "-Brow height", "Brow width"],
        "eyes": ["Eye bulge", "Eye height", "Eye spacing"],
        "cheeks": ["Cheek width", "Cheek spread", "Cheek drop", "Cheek lift", "Lower eye"],
        "nose": ["Nose length", "Nose droop", "Plate angle", "Nose width"],
        "mouth": ["Mouth protrusion", "-Mouth height", "Mouth width", "Lip curl", "Lower lip"],
        "jaw": ["Jowls", "Chin depth", "Chin projection"],
        "crest": ["Headplate size", "-Spike angle", "Headplate width", "Headplate shape"],
    },
    "asari": {
        "brow": ["Brow ridge", "Brow height", "Brow arch", "Brow width"],
        "eyes": ["Eye protrusion", "Eye height", "Eye spacing", "Eye size", "Eye shape"],
        "cheeks": ["Cheekbone protrusion", "-Cheekbone height", "Cheek width", "Upper cheek width", "Eye socket"],
        "nose": ["Nose angle", "Nose length", "Bridge angle", "Nose width", "Nostrils"],
        "mouth": ["Lip protrusion", "-Mouth height", "Mouth width"],
        "jaw": ["Jaw width", "Chin width"],
        "crest": ["Crest length", "Crest shape"],
    },
}


# Hand-picked limits per species and slider id (the face slider audit, 2026-12-02: picked in the
# creator with its editor-only Floor / Ceiling buttons), in the slider's final sign, replacing
# RANGE_SCALE's ends where they'd look uncanny. "npc" is the most extreme NPC itself (no 1.5x);
# None keeps the computed end.
# The salarian picks (eyes, Overbite, Jaw 1) were dropped on 2026-12-04: made while two engine bugs
# showed around the eyes (0.59.0.27-28), and the mouth and jaw sliders changed; limits are picked again.
NPC = "npc"
LIMITS: dict[str, dict[str, tuple[float | str | None, float | str | None]]] = {
    # The turian picks (2026-12-02) were dropped on 2026-12-04, made before the eyeballs followed their
    # lids and before two engine bugs around the eyes were fixed (0.59.0.27-28): every slider that had
    # one runs to the most extreme NPC (our pick) until it's picked again. The mouth's ends
    # were arbitrary, and helmets are to fit any crest the NPCs have.
    "turian": {slider_id: (NPC, NPC) for slider_id in (
        "brow_1", "cheeks_2", "cheeks_3", "nose_1", "nose_4", "mandibles_1", "mandibles_2", "mandibles_3",
        "mouth_1", "mouth_2", "mouth_3", "crest_1", "crest_2")},
    "salarian": {
        # New picks (2026-12-04, with both eye bugs fixed).
        "eyes_2": (-2.09, None),
        # Lip size past about +2 pushes the inner lower lip out through the skin when Mouth width is
        # below about -4.2 (renders, 2026-12-04); from -3.8 every Lip size looked clean with the rest at 0,
        # but in the creator it clipped until -2.52 (QA qa-0-59-0-30-2).
        # Combinations of three or more mouth sliders still clip, even at the NPCs' extremes: S3's.
        "mouth_4": (-2.52, None),
    },
    "krogan": {
        # Picked 2026-12-04 (QA qa-0-59-0-30-4): past these the lip textures stretch a lot. Mouth
        # height's pick was made before its flip (as "Snout drop" -1.48 / +2.37).
        "mouth_1": (None, 1.81),
        "mouth_2": (-2.37, 1.48),
    },
}

# Regions whose sliders never pass the most extreme NPC (the eyes break easily, and there's
# little room in the head).
NPC_CAPPED = ("eyes",)

# Each slider's clean interval alone, from face_audit.py's singles (0.59.0.21, eyeballs following
# their lids), rounded inward; None where nothing failed. Rerun the audit and refresh these when
# the sliders or the measures change.
AUDITED: dict[str, dict[str, tuple[float | None, float | None]]] = {
    "turian": {"brow_1": (-2.56, 1.95), "eyes_1": (-1.65, 2.16), "eyes_2": (-4.19, None), "nose_1": (-2.9, None),
               "mandibles_3": (None, 2.65), "mouth_1": (None, 3.39), "mouth_2": (None, 3.47)},
    # Salarian rerun 2026-12-04 (new mouth and jaw regions, merged cheeks); Mouth protrusion's
    # "collapsed" at +0.9 is one 21 mm² triangle passing through flat, under the NPCs' own folds until +2.4.
    "salarian": {"eyes_2": (-3.09, None), "eyes_3": (-3.13, 2.01), "cheeks_4": (-2.08, 3.62), "mouth_1": (-4.32, 2.25),
                 "mouth_2": (-3.59, None), "crest_2": (-2.89, None)},
    # Krogan rerun 2026-12-04 (Eye depth flipped back; the mouth sliders' fade under the rim: Mouth
    # height's crease collapses past +2.87, -2.87 before its flip).
    "krogan": {"brow_1": (-2.95, None), "brow_2": (-1.92, 1.93), "brow_3": (-2.4, 1.86), "brow_4": (None, 2.15),
               "eyes_1": (-2.16, 1.75), "eyes_3": (-1.51, 3.14), "cheeks_5": (-3.73, None),
               "mouth_2": (None, 2.87), "crest_1": (-2.28, None)},
    "asari": {"eyes_1": (-1.89, None), "brow_2": (None, 1.78), "brow_3": (None, 3.15), "eyes_2": (-1.16, None),
              "eyes_3": (-2.06, None), "eyes_5": (None, 1.54), "cheeks_1": (None, 2.95),
              "crest_1": (None, 2.16)},
}


def limited(species: str, slider_id: str, region: str, low: float, high: float, score: np.ndarray) -> tuple[float, float]:
    """A slider's range after LIMITS, then NPC_CAPPED and AUDITED, which only narrow it (score:
    every head's value, final sign)."""
    floor, ceiling = LIMITS.get(species, {}).get(slider_id, (None, None))
    if floor == NPC:
        low = float(score.min())
    elif floor is not None:
        low = float(floor)
    if ceiling == NPC:
        high = float(score.max())
    elif ceiling is not None:
        high = float(ceiling)
    if region in NPC_CAPPED:
        low, high = max(low, float(score.min())), min(high, float(score.max()))
    clean_low, clean_high = AUDITED.get(species, {}).get(slider_id, (None, None))
    if clean_low is not None:
        low = max(low, clean_low)
    if clean_high is not None:
        high = min(high, clean_high)
    return low, high


def vertex_normals(faces: Faces) -> np.ndarray:
    normals = np.zeros_like(faces.base)
    triangles = faces.triangles()
    a, b, c = (faces.base[triangles[:, k]] for k in range(3))
    face_normals = np.cross(b - a, c - a)
    for k in range(3):
        np.add.at(normals, triangles[:, k], face_normals)
    return normals / np.maximum(np.linalg.norm(normals, axis=1, keepdims=True), 1e-12)


def bone_regions(faces: Faces, masks: np.ndarray) -> list[int]:
    """Each moved bone's region: where its weighted vertices mostly lie (-1: none)."""
    weights = faces.bone_weights()
    result = []
    for bone in faces.bones:
        if bone not in faces.skin_bones:
            result.append(-1)
            continue
        share = masks @ weights[:, faces.skin_bones.index(bone)]
        result.append(int(share.argmax()) if share.max() > 1e-6 else -1)
    return result


def region_components(masked: np.ndarray) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """A region's principal components (u, s, vt over the heads kept) and which heads are kept:
    every head but the outliers, found by repeating the decomposition without them."""
    included = np.ones(len(masked), bool)
    while True:
        data = masked[included]
        u, s, vt = np.linalg.svd(data - data.mean(axis=0), full_matrices=False)
        share = s ** 2 / float((s ** 2).sum())
        scores = u[:, share >= MIN_SMALL_SHARE] * np.sqrt(len(data) - 1)
        odd = np.abs(scores).max(axis=1) > OUTLIER
        if not odd.any():
            return u, s, vt, included
        included[np.flatnonzero(included)[odd]] = False


def region_candidates(faces: Faces, names: list[str], masks: np.ndarray, labels: dict, normals: np.ndarray,
                      owner: list[int], report: bool) -> list[dict]:
    """Each region's kept components, as candidate sliders (id, label, range before LIMITS,
    bones, coefficients and every head's value as arrays over the heads, reach)."""
    heads = len(faces.ids)
    candidates = []
    for r, region in enumerate(names):
        masked = (faces.drawn * masks[r][None, :, None]).reshape(heads, -1).astype(np.float64)
        u, s, vt, included = region_components(masked)
        count = int(included.sum())
        # Values are measured from every head's average (the game's average face).
        centered = masked - masked.mean(axis=0)
        total = float((s ** 2).sum())
        if report and count < heads:
            left_out = ", ".join(faces.ids[h] for h in np.flatnonzero(~included))
            print(f"  {region:10s} leaves out {left_out}")
        kept = 0
        captured = 0.0
        for k in range(len(s)):
            share = s[k] ** 2 / total
            if kept == MAX_PER_REGION or share < MIN_SMALL_SHARE:
                break
            sigma = s[k] / np.sqrt(count - 1)
            # Per unit (one standard deviation): sigma * the unit direction, which is the kept
            # heads' centered shapes weighed by u / sqrt(n - 1). Those weights sum to zero, so
            # they apply to the raw shapes as they are; a head left out weighs nothing.
            sign = 1.0 if float(((sigma * vt[k]).reshape(-1, 3) * normals).sum()) >= 0 else -1.0
            coefficients = np.zeros(heads)
            coefficients[included] = sign * u[:, k] / np.sqrt(count - 1)
            unit = sign * (sigma * vt[k]).reshape(-1, 3)
            # Each head's value: its projection, in standard deviations. The range comes from
            # the heads the component was made from.
            score = sign * (centered @ vt[k]) / sigma
            reach = float(np.linalg.norm(unit, axis=1).max())
            low, high = RANGE_SCALE * float(score[included].min()), RANGE_SCALE * float(score[included].max())
            move = reach * max(-low, high)
            needed = captured < TARGET_SHARE and move >= MIN_TARGET_MOVE
            wanted = move >= MIN_REACH or (kept < MAX_WANTED.get(faces.species, MAX_PER_REGION - 1)
                                           and share >= MIN_SHARE and move >= MIN_MOVE)
            if report:
                print(f"  {region:10s} {k}: {share:6.1%} of the region, range {low:+.2f}..{high:+.2f}, "
                      f"moves up to {move * 1000:5.1f} mm{'' if wanted or needed else ' (cut)'}")
            if not (wanted or needed):
                continue
            captured += share
            region_labels = LABELS.get(faces.species, {}).get(region, [])
            label = region_labels[kept] if kept < len(region_labels) else f"{labels[region]} {kept + 1}"
            if label.startswith("-"):
                label = label[1:]
                coefficients, score = -coefficients, -score
            candidates.append({
                "id": f"{region}_{kept + 1}", "region": region, "label": label, "reach": reach,
                "bones": [faces.bones[b] for b in range(len(faces.bones)) if owner[b] == r],
                "coefficients": coefficients, "score": score, "included": included,
            })
            kept += 1
        if report:
            print(f"  {region:10s} {kept} sliders hold {captured:.1%} of the region")
    return candidates


def coupled_groups(candidates: list[dict], uncoupled: tuple[str, ...] = ()) -> list[list[int]]:
    """Candidates of different regions that move together (COUPLED), strongest pairs first, at
    most one per region in a group; every candidate is in exactly one group. Regions in
    uncoupled never join a group."""
    scores = np.stack([c["score"] for c in candidates])
    correlation = np.corrcoef(scores)
    group_of = list(range(len(candidates)))
    members = {i: [i] for i in range(len(candidates))}
    free = [c["region"] not in uncoupled for c in candidates]
    pairs = sorted(((abs(correlation[a, b]), a, b) for a in range(len(candidates)) for b in range(a + 1, len(candidates))
                    if candidates[a]["region"] != candidates[b]["region"] and free[a] and free[b]
                    and abs(correlation[a, b]) >= COUPLED), reverse=True)
    for _, a, b in pairs:
        ga, gb = group_of[a], group_of[b]
        if ga == gb:
            continue
        regions_a = {candidates[i]["region"] for i in members[ga]}
        if any(candidates[i]["region"] in regions_a for i in members[gb]):
            continue
        for i in members[gb]:
            group_of[i] = ga
        members[ga] += members.pop(gb)
    return [sorted(m) for m in members.values()]


def species_sliders(faces: Faces, regions: dict, report: bool) -> dict:
    names, masks = region_masks(faces, regions)
    labels = {r["id"]: r["label"] for r in regions["regions"]}
    candidates = region_candidates(faces, names, masks, labels, vertex_normals(faces), bone_regions(faces, masks), report)
    heads = len(faces.ids)
    entries = []
    # Each group becomes one slider, in the place of its first candidate.
    for group in sorted(coupled_groups(candidates, UNCOUPLED.get(faces.species, ())), key=lambda g: g[0]):
        members = [candidates[i] for i in group]
        if len(members) == 1:
            weights = np.ones(1)
            score = members[0]["score"]
        else:
            # The members' shared direction: the first principal component of their values,
            # one unit one standard deviation of it. Each part moves by its weight times that.
            stacked = np.stack([m["score"] for m in members], axis=1)
            weights = np.linalg.svd(stacked - stacked.mean(axis=0), full_matrices=False)[2][0]
            # The primary member (the one that moves most) reads positive and names it.
            primary = int(np.argmax(np.abs(weights) * np.array([m["reach"] for m in members])))
            weights = weights * np.sign(weights[primary])
            merged = stacked @ weights
            spread = float(merged.std(ddof=1))
            weights = weights * spread
            score = merged / spread
            members = [members[primary]] + [m for i, m in enumerate(members) if i != primary]
            weights = np.concatenate([[weights[primary]], np.delete(weights, primary)])
            if report:
                parts = ", ".join(f"{m['id']} {m['label']} x{w:.2f}" for m, w in zip(members, weights))
                print(f"  merged: {parts}")
        first = members[0]
        entries.append({
            "id": first["id"],
            "region": first["region"],
            "label": MERGED_LABELS.get(faces.species, {}).get(first["id"], first["label"]) if len(members) > 1 else first["label"],
            "score": score,
            "included": np.logical_and.reduce([m["included"] for m in members]),
            "factor": 1.0,
            # Per part: region, bones, and coefficients over every head (0 for a head left out).
            "parts": [{"region": m["region"], "bones": list(m["bones"]), "coefficients": m["coefficients"] * w * m["included"]}
                      for m, w in zip(members, weights)],
        })

    entries = hand_edits(faces, names, masks, entries, report)
    sliders = []
    for entry in entries:
        score, included = entry["score"], entry["included"]
        low, high = (entry["factor"] * RANGE_SCALE * float(score[included].min()),
                     entry["factor"] * RANGE_SCALE * float(score[included].max()))
        low, high = limited(faces.species, entry["id"], entry["region"], low, high, score[included])
        tab = TABS.get(faces.species, {}).get(entry["id"], entry["region"])
        sliders.append({
            "id": entry["id"],
            "region": tab,
            "label": entry["label"],
            "min": round(low, 2),
            "max": round(high, 2),
            "parts": [{
                "region": part["region"],
                "bones": part["bones"],
                **({"volumes": part["volumes"]} if "volumes" in part else {}),
                "coefficients": {faces.ids[h]: float(f"{part['coefficients'][h]:.6g}") for h in range(heads) if part["coefficients"][h] != 0.0},
            } for part in entry["parts"]],
        })
    values = np.stack([entry["score"] for entry in entries], axis=1)
    return {
        "sliders": sliders,
        "values": {faces.ids[h]: [round(float(v), 3) for v in values[h]] for h in range(heads)},
    }


def hand_edits(faces: Faces, names: list[str], masks: np.ndarray, entries: list[dict], report: bool) -> list[dict]:
    """Hand edits on the built sliders: HAND_MERGES, REMOVED, PART_VOLUMES, and the order
    by tab (TABS), each tab's own sliders first."""
    species = faces.species
    by_id = {entry["id"]: entry for entry in entries}
    for kept_id, merged_ids, factor in HAND_MERGES.get(species, []):
        group = [by_id[kept_id]] + [by_id.pop(i) for i in merged_ids]
        # Each member's score is one standard deviation; the merged one is their sum, rescaled
        # to one standard deviation, and a unit of it moves each member by its share of that.
        raw = np.sum([member["score"] for member in group], axis=0)
        spread = float(raw.std(ddof=1))
        parts: dict[str, dict] = {}
        for member in group:
            for part in member["parts"]:
                # Parts of one region add up: the mask is the same, and the unit is linear.
                into = parts.setdefault(part["region"], {"region": part["region"], "bones": [], "coefficients": np.zeros(len(faces.ids))})
                into["coefficients"] = into["coefficients"] + part["coefficients"] * (spread / len(group))
                into["bones"] += [bone for bone in part["bones"] if bone not in into["bones"]]
        kept = by_id[kept_id]
        kept["parts"] = list(parts.values())
        kept["score"] = raw / spread
        kept["included"] = np.logical_and.reduce([member["included"] for member in group])
        kept["factor"] = factor
        kept["label"] = MERGED_LABELS.get(species, {}).get(kept_id, kept["label"])
        if report:
            print(f"  hand merge: {kept_id} + {', '.join(merged_ids)} (spread {spread:.2f})")
    entries = [entry for entry in entries if entry["id"] in by_id and entry["id"] not in REMOVED.get(species, ())]

    weights = faces.bone_weights()
    for slider_id, volumes in PART_VOLUMES.get(species, {}).items():
        part = by_id[slider_id]["parts"][0]
        part["volumes"] = volumes
        strength = part_strength(faces.base, volumes)
        # The part keeps only the bones whose weighted vertices lie mostly inside its volumes.
        kept_bones = []
        for bone in part["bones"]:
            if bone in faces.skin_bones:
                column = weights[:, faces.skin_bones.index(bone)]
                if float((column * strength).sum()) >= 0.5 * float(column.sum()):
                    kept_bones.append(bone)
        part["bones"] = kept_bones

    region_order = {region: r for r, region in enumerate(names)}
    tabs = TABS.get(species, {})
    return sorted(entries, key=lambda entry: (region_order[tabs.get(entry["id"], entry["region"])], entry["id"] in tabs))


def part_strength(points: np.ndarray, volumes: list[dict]) -> np.ndarray:
    """A part's own volumes' strength at each point: the strongest of those it keeps (1 everywhere
    when all are "exclude"), times one less the strongest of those it excludes."""
    kept = [volume for volume in volumes if not volume.get("exclude")]
    strength = np.zeros(len(points), np.float32) if kept else np.ones(len(points), np.float32)
    for volume in kept:
        strength = np.maximum(strength, volume_strength(points, volume))
    excluded = np.zeros(len(points), np.float32)
    for volume in volumes:
        if volume.get("exclude"):
            excluded = np.maximum(excluded, volume_strength(points, volume))
    return strength * (1.0 - excluded)


def slider_shape(faces: Faces, names: list[str], masks: np.ndarray, slider: dict) -> np.ndarray:
    """A slider's vertex change per unit, rebuilt from its parts as the game does: per part, its
    region's mask times the heads' drawn changes weighed by its coefficients; then the eyeballs
    go where their lids put them (face_data.follow_lids), and the teeth with their gums
    (face_data.follow_teeth)."""
    total = np.zeros_like(faces.base, dtype=np.float64)
    for part in slider["parts"]:
        change = np.zeros_like(faces.base, dtype=np.float64)
        for h, head in enumerate(faces.ids):
            coefficient = part["coefficients"].get(head)
            if coefficient:
                change += coefficient * faces.drawn[h]
        mask = masks[names.index(part["region"])]
        if "volumes" in part:
            mask = mask * part_strength(faces.base, part["volumes"])
        total += mask[:, None] * change
    if not hasattr(faces, "eyeball_rings"):
        species_regions = load_regions()["species"][faces.species]
        faces.eyeball_rings = eyeball_rings(faces, species_regions)
        faces.teeth_rings = teeth_rings(faces, species_regions)
    follow_lids(total, faces.eyeball_rings)
    follow_teeth(total, faces.teeth_rings)
    return total.astype(np.float32)


def write_sheets(faces: Faces, regions: dict, sliders: dict, folder: str) -> None:
    """Contact sheets: per region, each slider at its minimum, the average NPC, and its maximum,
    from the front and the side, zoomed on the region and tinted by it."""
    from face_sheets import render, region_colors

    names, masks = region_masks(faces, regions)
    average = faces.base + faces.drawn.mean(axis=0)
    triangles = faces.triangles()
    tint = np.clip(0.25 * region_colors(masks) + 0.75 * 0.75, 0, 1)
    whole = np.concatenate([(average.min(axis=0) + average.max(axis=0)) / 2, [np.ptp(average, axis=0).max() / 2 + 0.01]])
    for r, region in enumerate(names):
        mine = [s for s in sliders["sliders"] if s["region"] == region]
        if not mine:
            continue
        inside = average[masks[r] > 0.3]
        focus = np.concatenate([(inside.min(axis=0) + inside.max(axis=0)) / 2, [min(np.ptp(inside, axis=0).max() / 2 + 0.045, whole[3])]])
        if region == "crest":
            focus = whole * np.array([1, 1, 1, 1.25])
        views = ["three_quarter", "profile"] if region == "crest" else ["front", "profile"]
        frames, labels = [], []
        for slider in mine:
            unit = slider_shape(faces, names, masks, slider)
            for value, name in ((slider["min"], "min"), (0.0, "avg"), (slider["max"], "max")):
                frames.append(average + unit * value)
                labels.append(f"{slider['id']} {slider['label']} {name} {value:+.1f}")
        render(triangles, frames, views, os.path.join(folder, f"{faces.species}_{r}_{region}.png"), labels=labels,
               colors=[tint] * len(frames), columns=6, size=300, focus=[focus] * len(frames),
               title=f"{faces.species} {region}: per slider min / average / max, {' and '.join(views)} (tiles in pairs)")


def write_compact_sheet(faces: Faces, regions: dict, sliders: dict, folder: str, view: str = "front") -> None:
    """One sheet per species: every slider at its minimum and maximum, three to a row, from the
    front (the crest from three quarters)."""
    from face_sheets import render

    names, masks = region_masks(faces, regions)
    average = faces.base + faces.drawn.mean(axis=0)
    face = average[masks[[i for i, n in enumerate(names) if n != "crest"]].sum(axis=0) > 0.3]
    face_focus = np.concatenate([(face.min(axis=0) + face.max(axis=0)) / 2, [np.ptp(face, axis=0).max() / 2 + 0.04]])
    whole = np.concatenate([(average.min(axis=0) + average.max(axis=0)) / 2, [np.ptp(average, axis=0).max() / 2 * 1.2]])
    frames, labels, focus = [], [], []
    for slider in sliders["sliders"]:
        unit = slider_shape(faces, names, masks, slider)
        for value in (slider["min"], slider["max"]):
            frames.append(average + unit * value)
            labels.append(f"{slider['id']} {value:+.1f}")
            focus.append(whole if slider["region"] == "crest" else face_focus)
    render(faces.triangles(), frames, [view], os.path.join(folder, f"{faces.species}_compact_{view}.png"), labels=labels,
           columns=6, size=200, focus=focus, title=f"{faces.species}: each slider min | max, three to a row")


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--parts", default=os.path.join(PROJECT, "GameData", "parts"))
    parser.add_argument("--report", action="store_true", help="print every component's share and reach")
    parser.add_argument("--sheets", help="write contact sheets of every slider into this folder")
    parser.add_argument("--species", help="sheets for this species only (the file is still written whole)")
    parser.add_argument("--compact", action="store_true", help="one sheet per species, every slider's min and max")
    parser.add_argument("--view", default="front", help="the compact sheet's view: front, profile, three_quarter, top")
    args = parser.parse_args()
    regions = load_regions()["species"]
    result = {"version": VERSION, "species": {}}
    for species in SPECIES:
        faces = Faces(faces_path(args.parts, species))
        if args.report:
            print(f"{species}: {len(faces.ids)} heads")
        result["species"][species] = species_sliders(faces, regions[species], args.report)
        print(f"{species}: {len(result['species'][species]['sliders'])} sliders")
        if args.sheets and args.species in (None, species):
            if args.compact:
                write_compact_sheet(faces, regions[species], result["species"][species], args.sheets, args.view)
            else:
                write_sheets(faces, regions[species], result["species"][species], args.sheets)
    with open(os.path.join(MANIFESTS_DIR, "face_sliders.json"), "w", encoding="utf-8", newline="\n") as out:
        json.dump(result, out, separators=(",", ":"))
        out.write("\n")


if __name__ == "__main__":
    main()
