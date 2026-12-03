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
# on every run. Components whose whole range moves no vertex more than MIN_MOVE are cut, and
# so are those holding under MIN_SHARE of their region's variance unless they reach MIN_REACH,
# and those one NPC carries (OUTLIER); each region keeps at most MAX_PER_REGION (MAX_FOR_SPECIES).
#
# Run after the faces files are exported into the project's GameData/parts/ (needs numpy):
#   python Scripts/make_face_sliders.py [--parts <parts folder>] [--report]
import argparse
import json
import os
import sys

import numpy as np

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from face_data import MANIFESTS_DIR, Faces, faces_path, load_regions, region_masks  # noqa: E402

PROJECT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..")
SPECIES = ["turian", "salarian", "krogan", "asari"]
VERSION = 1

# Each slider's range: this times the most extreme NPC's value, either way.
RANGE_SCALE = 1.5
MAX_PER_REGION = 4
# Krogan have only 32 curated heads, and past the third component a region's changes barely
# show (contact sheets, 2026-11-30).
MAX_FOR_SPECIES = {"krogan": 3}
# A component is kept when it holds at least this share of its region's variance (less is one
# odd NPC, not a way faces differ) and its range moves some vertex at least MIN_MOVE meters.
MIN_SHARE = 0.04
MIN_MOVE = 0.003
# A smaller component is still kept when it reaches this far (a crest's second way of
# differing is a few percent of the first's variance but centimeters long) and holds at least
# MIN_SMALL_SHARE.
MIN_REACH = 0.012
MIN_SMALL_SHARE = 0.005
# A component whose most extreme NPC lies this many standard deviations out is that one NPC's
# oddity (asari jaw: one face at 7.3), and its range would pass the game's +-8 check.
OUTLIER = 5.0

# The labels per species, region, and kept component, named from the contact sheets. A component without one is "<Region> <n>". A label
# starting with "-" flips the slider, so its name reads left to right (more is wider, longer,
# higher).
LABELS: dict[str, dict[str, list[str]]] = {
    "turian": {
        "brow": ["Brow ridge", "Brow height", "Brow center", "Forehead plate"],
        "eyes": ["Eye depth", "Eye spacing"],
        "cheeks": ["Cheekbones", "Cheek fullness"],
        "nose": ["Nose plate length", "Nose tip width", "Nose ridge", "Nose width"],
        "mandibles": ["Mandible length", "Mandible spread", "-Mandible flare"],
        "mouth": ["Mouth protrusion", "Mouth plate drop", "-Mouth width"],
        "jaw": ["Chin"],
        "crest": ["Crest length", "Crest rise"],
    },
    "salarian": {
        "brow": ["Brow ridge", "Brow height", "Brow width"],
        "eyes": ["Eye size", "Eye openness", "Eye spacing"],
        "cheeks": ["Cheekbones", "Cheek fullness", "Cheek width"],
        "nose": ["Nose ridge", "Nose bridge", "Nose width"],
        "mouth": ["Mouth width", "Lip fullness"],
        "jaw": ["Jaw width"],
        "crest": ["Horn sweep", "Horn height", "-Horn curl"],
    },
    "krogan": {
        "brow": ["Brow ridge"],
        "eyes": ["Eye size"],
        "jaw": ["Jowls"],
        "crest": ["Headplate size", "-Headplate spikes"],
    },
    "asari": {
        "brow": ["Brow ridge", "Brow height"],
        "eyes": ["Eye size", "Eye openness"],
        "cheeks": ["Cheek fullness", "Cheekbones"],
        "nose": ["Nose size", "Nose bridge"],
        "mouth": ["Lip fullness", "Mouth width"],
        "jaw": ["-Jaw width"],
        "crest": ["Crest width"],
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
        "eyes_1": (-1.61, 0.16),
        "eyes_2": (-0.27, None),
        "cheeks_2": (-4.76, 0.96),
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
}


def limited(species: str, slider_id: str, low: float, high: float, score: np.ndarray) -> tuple[float, float]:
    """A slider's range after LIMITS (score: every head's value, final sign)."""
    floor, ceiling = LIMITS.get(species, {}).get(slider_id, (None, None))
    if floor == NPC:
        low = float(score.min())
    elif floor is not None:
        low = float(floor)
    if ceiling == NPC:
        high = float(score.max())
    elif ceiling is not None:
        high = float(ceiling)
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


def species_sliders(faces: Faces, regions: dict, report: bool) -> dict:
    names, masks = region_masks(faces, regions)
    labels = {r["id"]: r["label"] for r in regions["regions"]}
    normals = vertex_normals(faces)
    owner = bone_regions(faces, masks)
    heads = len(faces.ids)
    sliders = []
    values = np.zeros((heads, 0))
    for r, region in enumerate(names):
        masked = (faces.drawn * masks[r][None, :, None]).reshape(heads, -1).astype(np.float64)
        centered = masked - masked.mean(axis=0)
        u, s, vt = np.linalg.svd(centered, full_matrices=False)
        total = float((s ** 2).sum())
        kept = 0
        for k in range(len(s)):
            share = s[k] ** 2 / total
            if kept == MAX_FOR_SPECIES.get(faces.species, MAX_PER_REGION) or share < MIN_SMALL_SHARE:
                break
            sigma = s[k] / np.sqrt(heads - 1)
            # Per unit (one standard deviation): sigma * the unit direction, which is the
            # heads' centered shapes weighed by u / sqrt(H - 1). Those weights sum to zero, so
            # they apply to the raw shapes as they are.
            sign = 1.0 if float(((sigma * vt[k]).reshape(-1, 3) * normals).sum()) >= 0 else -1.0
            coefficients = sign * u[:, k] / np.sqrt(heads - 1)
            unit = sign * (sigma * vt[k]).reshape(-1, 3)
            # Each head's value: its projection, in standard deviations.
            score = sign * u[:, k] * np.sqrt(heads - 1)
            low, high = RANGE_SCALE * float(score.min()), RANGE_SCALE * float(score.max())
            move = float(np.linalg.norm(unit, axis=1).max()) * max(-low, high)
            if report:
                print(f"  {region:10s} {k}: {s[k] ** 2 / total:6.1%} of the region, range {low:+.2f}..{high:+.2f}, "
                      f"moves up to {move * 1000:5.1f} mm")
            if move < MIN_MOVE or (share < MIN_SHARE and move < MIN_REACH) or np.abs(score).max() > OUTLIER:
                continue
            region_labels = LABELS.get(faces.species, {}).get(region, [])
            label = region_labels[kept] if kept < len(region_labels) else f"{labels[region]} {kept + 1}"
            if label.startswith("-"):
                label = label[1:]
                coefficients, score = -coefficients, -score
                low, high = -high, -low
            slider_id = f"{region}_{kept + 1}"
            low, high = limited(faces.species, slider_id, low, high, score)
            sliders.append({
                "id": slider_id,
                "region": region,
                "label": label,
                "min": round(low, 2),
                "max": round(high, 2),
                "bones": [faces.bones[b] for b in range(len(faces.bones)) if owner[b] == r],
                "coefficients": {faces.ids[h]: float(f"{coefficients[h]:.6g}") for h in range(heads)},
            })
            values = np.concatenate([values, score[:, None]], axis=1)
            kept += 1
    return {
        "sliders": sliders,
        "values": {faces.ids[h]: [round(float(v), 3) for v in values[h]] for h in range(heads)},
    }


def slider_shape(faces: Faces, mask: np.ndarray, slider: dict) -> np.ndarray:
    """A slider's vertex change per unit, rebuilt from its coefficients as the game does."""
    total = np.zeros_like(faces.base, dtype=np.float64)
    for h, head in enumerate(faces.ids):
        coefficient = slider["coefficients"].get(head)
        if coefficient:
            total += coefficient * faces.drawn[h]
    return (mask[:, None] * total).astype(np.float32)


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
            unit = slider_shape(faces, masks[r], slider)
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
        unit = slider_shape(faces, masks[names.index(slider["region"])], slider)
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
