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
from face_data import MANIFESTS_DIR, Faces, eyeball_rings, faces_path, follow_lids, load_regions, region_masks  # noqa: E402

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

# Labels for merged sliders, by species and the slider's id (its primary part's), where the
# primary part's own label doesn't say what the whole does.
MERGED_LABELS: dict[str, dict[str, str]] = {
    "turian": {"eyes_1": "Eye protrusion", "mouth_1": "Mouth protrusion"},
    "salarian": {"eyes_1": "Eye height", "eyes_2": "Eye protrusion", "eyes_3": "Eye spacing"},
    "krogan": {"mouth_1": "Snout length", "mouth_2": "Snout drop", "mouth_3": "Snout width"},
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
        "mouth": ["Mouth protrusion", "Mouth plate drop", "Mouth width"],
        "jaw": ["Chin"],
        "crest": ["Crest length", "Crest rise"],
    },
    "salarian": {
        "brow": ["Brow ridge", "Brow height", "Brow width"],
        "eyes": ["-Eye height", "Eye protrusion", "Eye spacing"],
        "cheeks": ["Cheekbones", "Cheek fullness", "Cheek width", "Cheek fullness", "Cheekbone height"],
        "nose": ["Nose ridge", "Nose bridge", "Nose width", "-Nose width"],
        "mouth": ["Snout length", "Mouth height", "Mouth width", "-Overbite"],
        "jaw": ["Chin length", "-Chin projection", "Chin fullness", "Chin shape"],
        "crest": ["Horn sweep", "Horn height", "-Horn spread"],
    },
    "krogan": {
        "brow": ["Brow drop", "Brow projection", "Brow height", "Brow width"],
        "eyes": ["Eye bulge", "Eye height", "Eye spacing"],
        "cheeks": ["Cheek width", "Cheek spread", "Cheek drop", "Cheek lift", "Deep-set eyes"],
        "nose": ["Snout 1", "Snout 2", "Nose droop", "Snout 4"],
        "mouth": ["Snout length", "Snout drop", "Snout width", "Lip curl", "Lower lip"],
        "jaw": ["Jowls", "Chin depth", "Chin projection"],
        "crest": ["Headplate size", "-Headplate spikes", "Headplate flare", "Headplate shape"],
    },
    "asari": {
        "brow": ["Brow ridge", "Brow height", "Brow arch", "Brow width"],
        "eyes": ["Eye protrusion", "Eye height", "Eye spacing", "Eye size", "Eye bulge"],
        "cheeks": ["Cheek fullness", "Cheek drop", "Cheek width", "Upper cheek width", "Cheek shape"],
        "nose": ["Nose length", "Nose projection", "Nose tip", "Nose width", "Nostrils"],
        "mouth": ["Lip fullness", "Mouth drop", "Mouth width"],
        "jaw": ["Jaw width", "Chin width"],
        "crest": ["Crest length", "Crest width"],
    },
}


# Hand-picked limits per species and slider id (the face slider audit, 2026-12-02: picked in the
# creator with its editor-only Floor / Ceiling buttons), in the slider's final sign, replacing
# RANGE_SCALE's ends where they'd look uncanny. "npc" is the most extreme NPC itself (no 1.5x);
# None keeps the computed end.
NPC = "npc"
LIMITS: dict[str, dict[str, tuple[float | str | None, float | str | None]]] = {
    "turian": {
        "brow_1": (None, 0.98),
        # The eye sliders' picks were dropped in 0.59.0.21: made before the eyeballs followed their
        # lids, they were tighter than needed; the eyes now take NPC_CAPPED and AUDITED until they're
        # picked again.
        "cheeks_2": (-2.78, None),
        "cheeks_3": (-3.84, 0.96),
        "nose_1": (-1.78, None),
        "nose_4": (-2.26, 3.40),
        "mandibles_1": (None, 2.28),
        "mandibles_2": (-1.65, None),
        "mandibles_3": (-1.14, None),
        # The mouth's ends were arbitrary, and helmets are to fit any crest the NPCs have.
        "mouth_1": (NPC, NPC),
        "mouth_2": (NPC, NPC),
        "mouth_3": (NPC, NPC),
        "crest_1": (NPC, NPC),
        "crest_2": (None, 3.61),
    },
    "salarian": {
        # Picked in the creator on 2026-12-03, with the eyeballs following their lids: lowered past its
        # floor, Eye height opens a dark gap under the eyes (with the others at 0; combined with
        # more Eye protrusion it starts sooner, which S3's envelope covers), and Eye spacing looks
        # goofy past its ends. Eye height's pick was made before its flip (as "Eye size" +0.53).
        "eyes_1": (-0.53, None),
        "eyes_3": (-2.0, 0.73),
        # The jaw sliders move the upper lip too; past these, Overbite misaligns the lips (picked as
        # "Mouth 4" -3.18 / +1.84 before its flip).
        "mouth_4": (-1.84, 3.18),
        # Something inside pokes out under the jaw past here (the clipping audit's renders; the
        # audit itself only measures the eyes).
        "jaw_1": (None, 1.74),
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
               "mandibles_3": (None, 2.65), "mouth_1": (None, 3.39), "mouth_2": (-3.47, None)},
    "salarian": {"eyes_2": (-3.08, None), "eyes_3": (-3.12, 2.0), "cheeks_3": (-2.47, 3.05), "cheeks_4": (-2.99, 5.06),
                 "cheeks_5": (-3.21, None), "mouth_1": (-4.18, 2.59), "mouth_2": (-2.95, None), "jaw_3": (-3.04, 2.76),
                 "crest_2": (-2.88, None)},
    "krogan": {"brow_1": (-2.95, None), "brow_2": (-1.92, 1.93), "brow_3": (-1.86, 2.4), "brow_4": (None, 2.15),
               "eyes_1": (-2.32, 1.08), "eyes_2": (None, 0.95), "eyes_3": (-1.51, 3.14), "cheeks_5": (-3.86, None),
               "crest_1": (-2.28, None)},
    "asari": {"eyes_1": (-1.89, None), "brow_2": (None, 1.78), "brow_3": (None, 3.15), "eyes_2": (-1.16, None),
              "eyes_3": (-2.06, None), "eyes_5": (None, 1.54), "cheeks_1": (None, 2.95), "cheeks_4": (None, 3.64),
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


def coupled_groups(candidates: list[dict]) -> list[list[int]]:
    """Candidates of different regions that move together (COUPLED), strongest pairs first, at
    most one per region in a group; every candidate is in exactly one group."""
    scores = np.stack([c["score"] for c in candidates])
    correlation = np.corrcoef(scores)
    group_of = list(range(len(candidates)))
    members = {i: [i] for i in range(len(candidates))}
    pairs = sorted(((abs(correlation[a, b]), a, b) for a in range(len(candidates)) for b in range(a + 1, len(candidates))
                    if candidates[a]["region"] != candidates[b]["region"] and abs(correlation[a, b]) >= COUPLED), reverse=True)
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
    sliders = []
    values = []
    # Each group becomes one slider, in the place of its first candidate.
    for group in sorted(coupled_groups(candidates), key=lambda g: g[0]):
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
        included = np.logical_and.reduce([m["included"] for m in members])
        low, high = RANGE_SCALE * float(score[included].min()), RANGE_SCALE * float(score[included].max())
        low, high = limited(faces.species, first["id"], first["region"], low, high, score[included])
        label = MERGED_LABELS.get(faces.species, {}).get(first["id"], first["label"]) if len(members) > 1 else first["label"]
        sliders.append({
            "id": first["id"],
            "region": first["region"],
            "label": label,
            "min": round(low, 2),
            "max": round(high, 2),
            "parts": [{
                "region": m["region"],
                "bones": m["bones"],
                "coefficients": {faces.ids[h]: float(f"{m['coefficients'][h] * w:.6g}") for h in range(heads) if m["included"][h]},
            } for m, w in zip(members, weights)],
        })
        values.append(score)
    values = np.stack(values, axis=1)
    return {
        "sliders": sliders,
        "values": {faces.ids[h]: [round(float(v), 3) for v in values[h]] for h in range(heads)},
    }


def slider_shape(faces: Faces, names: list[str], masks: np.ndarray, slider: dict) -> np.ndarray:
    """A slider's vertex change per unit, rebuilt from its parts as the game does: per part, its
    region's mask times the heads' drawn changes weighed by its coefficients; then the eyeballs
    go where their lids put them (face_data.follow_lids)."""
    total = np.zeros_like(faces.base, dtype=np.float64)
    for part in slider["parts"]:
        change = np.zeros_like(faces.base, dtype=np.float64)
        for h, head in enumerate(faces.ids):
            coefficient = part["coefficients"].get(head)
            if coefficient:
                change += coefficient * faces.drawn[h]
        total += masks[names.index(part["region"])][:, None] * change
    if not hasattr(faces, "eyeball_rings"):
        faces.eyeball_rings = eyeball_rings(faces, load_regions()["species"][faces.species])
    follow_lids(total, faces.eyeball_rings)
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
