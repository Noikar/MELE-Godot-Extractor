# The armor looks' duplicate audit (inventory chunk 4), over `LexExport armor-audit`'s output:
#   py Tools/LexExport/Scripts/armor_audit.py <audit folder> [--threshold <rmse>]
# ME1's armor materials come in two families:
#   - tinted (`*_HGR_MASTER_MAT_USER`, ME1's TNT recipe): every look of a mesh shares its diffuse,
#     normal, and tint-mask stacks and differs only by color vectors (and a stripe mask), so a
#     family is one mesh exported with --tints plus each look's parameter values;
#   - painted (`*_ARM_MASTER_MAT_USER`): each look has its own hand-painted diffuse, normal, and
#     specular stacks.
# Painted looks are grouped per mesh into exact duplicates (the same textures by content hash,
# vectors, and scalars) and color-only groups: the same normal stack, with diffuse and specular
# stacks whose colors are a function of each other's within the threshold (fit_error: an affine map
# per color cluster, its residual as a share of the target's own color spread, fitted both ways,
# the worse kept; alpha compared too). The color-only grouping proved unreliable on ME1's armor
# (it mixed camo with solid colors at any threshold), so it isn't used to pick what to export.
# Writes report.txt, groups.json, and contact sheets (sheet_<frame>_<w>.png: a row per painted
# pattern, its color-only group's diffuse stacks side by side) into the audit folder.
import json
import sys
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw

SIZE = 128
THUMB = 192
LABEL = 34


def is_tinted(look: dict) -> bool:
    return "HGR_MASTER" in (look.get("base") or "") or any("tint" in k.lower() for k in look["textures"])


def color_param(name: str) -> bool:
    """Painted texture parameters that carry color (diffuse, specular), not structure."""
    low = name.lower()
    return "diff" in low or "spwr" in low or "spec" in low


def clusters(x: np.ndarray, k: int = 8, rounds: int = 12) -> np.ndarray:
    """k-means labels of RGB rows (seeded deterministically from the luminance order)."""
    order = np.argsort(x.sum(axis=1))
    centers = x[order[np.linspace(0, len(order) - 1, k).astype(int)]].copy()
    for _ in range(rounds):
        labels = np.argmin(((x[:, None, :] - centers[None, :, :]) ** 2).sum(axis=2), axis=1)
        for c in range(k):
            members = x[labels == c]
            if len(members):
                centers[c] = members.mean(axis=0)
    return labels


def fit_error(a: np.ndarray, b: np.ndarray) -> float:
    """How far b's colors are from being a function of a's: a's pixels split into color
    clusters, an affine map fitted per cluster, and the residual's RMS over b's own RMS
    deviation from its mean (0 = b is a recolor of a, 1 = no better than b's flat average).
    Alpha (a mask in ME1's stacks) is compared directly, over its own spread."""
    x = a[..., :3].reshape(-1, 3)
    y = b[..., :3].reshape(-1, 3)
    labels = clusters(x)
    residual = np.zeros_like(y)
    for c in np.unique(labels):
        rows = labels == c
        design = np.hstack([x[rows], np.ones((int(rows.sum()), 1))])
        coeffs, _, _, _ = np.linalg.lstsq(design, y[rows], rcond=None)
        residual[rows] = design @ coeffs - y[rows]
    spread = float(np.sqrt(np.mean((y - y.mean(axis=0)) ** 2))) or 1.0
    rgb = float(np.sqrt(np.mean(residual ** 2))) / spread
    alpha_a, alpha_b = a[..., 3].ravel(), b[..., 3].ravel()
    alpha = float(np.sqrt(np.mean((alpha_a - alpha_b) ** 2))) / max(float(np.std(alpha_b)), 8.0)
    return max(rgb, alpha)


def main() -> None:
    folder = Path(sys.argv[1])
    threshold = float(sys.argv[sys.argv.index("--threshold") + 1]) if "--threshold" in sys.argv else 0.35
    all_looks = json.loads((folder / "looks.json").read_text(encoding="utf-8"))
    missing = [l for l in all_looks if not l.get("mic") or not l.get("mesh")]
    looks = [l for l in all_looks if l.get("mic") and l.get("mesh")]
    by_key = {l["key"]: l for l in looks}

    # Exact duplicates (any family): one representative per identical look.
    exact: dict[str, list[dict]] = {}
    for look in looks:
        signature = json.dumps([look["mesh"], look.get("base"),
                                sorted((k, v["hash"]) for k, v in look["textures"].items()),
                                sorted(look["vectors"].items()), sorted(look["scalars"].items())])
        exact.setdefault(signature, []).append(look)
    exact_of = {group[0]["key"]: [l["key"] for l in group] for group in exact.values()}
    representatives = [group[0] for group in exact.values()]

    # Tinted families: the same mesh, master, and textures but the stripe mask.
    families: dict[str, list[dict]] = {}
    for look in (l for l in representatives if is_tinted(l)):
        shared = sorted((k, v["hash"]) for k, v in look["textures"].items() if "stripe" not in k.lower() and "strp" not in k.lower())
        families.setdefault(json.dumps([look["mesh"], look.get("base"), shared]), []).append(look)

    # Painted color-only groups.
    painted = [l for l in representatives if not is_tinted(l)]
    buckets: dict[str, list[dict]] = {}
    for look in painted:
        structure = sorted((k, v["hash"]) for k, v in look["textures"].items() if not color_param(k))
        colors = sorted(k for k in look["textures"] if color_param(k))
        buckets.setdefault(json.dumps([look["mesh"], look.get("base"), structure, colors]), []).append(look)

    cache: dict[str, np.ndarray] = {}

    def image(digest: str) -> np.ndarray:
        if digest not in cache:
            picture = Image.open(folder / "tex" / f"{digest}.png").convert("RGBA").resize((SIZE, SIZE), Image.BILINEAR)
            cache[digest] = np.asarray(picture, dtype=np.float64)
        return cache[digest]

    parent: dict[str, str] = {l["key"]: l["key"] for l in painted}

    def find(k: str) -> str:
        while parent[k] != k:
            parent[k] = parent[parent[k]]
            k = parent[k]
        return k

    pair_scores: list[tuple[float, str, str]] = []
    for bucket in buckets.values():
        for i, a in enumerate(bucket):
            for b in bucket[i + 1:]:
                worst = 0.0
                for name in a["textures"]:
                    if not color_param(name):
                        continue
                    ha, hb = a["textures"][name]["hash"], b["textures"][name]["hash"]
                    if ha != hb and ha is not None and hb is not None:
                        worst = max(worst, fit_error(image(ha), image(hb)), fit_error(image(hb), image(ha)))
                pair_scores.append((worst, a["key"], b["key"]))
                if worst <= threshold:
                    parent[find(a["key"])] = find(b["key"])

    groups: dict[str, list[str]] = {}
    for look in painted:
        groups.setdefault(find(look["key"]), []).append(look["key"])
    for members in groups.values():
        members.sort()

    def weight_of(keys: list[str]) -> tuple[str, str]:
        return by_key[keys[0]]["frame"], by_key[keys[0]]["weight"]

    # Report.
    lines: list[str] = []
    for look in missing:
        lines.append(f"Unresolved: {look['key']} ({', '.join(look['items'])})")
    borrowed = [l for l in looks if l.get("borrowed_from")]
    if borrowed:
        lines.append(f"Borrowed from the medium package ({len(borrowed)}): ME1 has no such light/heavy variant c: "
                     + ", ".join(l["key"] for l in borrowed))
    meshes = sorted({l["mesh"] for l in representatives})
    lines.append(f"{len(all_looks)} looks; {len(looks)} resolved, {len(representatives)} after exact duplicates, "
                 f"on {len(meshes)} meshes")
    lines.append(f"  tinted: {sum(len(f) for f in families.values())} looks in {len(families)} families "
                 f"(one --tints body each, the looks as parameter sets)")
    lines.append(f"  painted: {len(painted)} looks, {len(groups)} patterns at threshold {threshold} "
                 f"({sum(1 for g in groups.values() if len(g) > 1)} color-only groups covering "
                 f"{sum(len(g) for g in groups.values() if len(g) > 1)})")
    lines.append("")
    lines.append("Per frame and weight (looks / exact duplicates / tinted families / painted patterns):")
    for frame, weight in sorted({(l['frame'], l['weight']) for l in looks}):
        here = [l for l in looks if l["frame"] == frame and l["weight"] == weight]
        reps = [l for l in representatives if l["frame"] == frame and l["weight"] == weight]
        fams = [f for f in families.values() if f[0]["frame"] == frame and f[0]["weight"] == weight]
        pats = [g for g in groups.values() if weight_of(g) == (frame, weight)]
        lines.append(f"  {frame} {weight}: {len(here)} / {len(here) - len(reps)} / {len(fams)} "
                     f"({sum(len(f) for f in fams)} looks) / {len(pats)} ({sum(len(g) for g in pats)} looks)")
    lines.append("")
    lines.append("Exact duplicates:")
    for rep, members in exact_of.items():
        if len(members) > 1:
            lines.append(f"  {rep} = {', '.join(members[1:])}")
    lines.append("Tinted families:")
    for family in families.values():
        stripes = {v["hash"] for l in family for k, v in l["textures"].items() if "strp" in k.lower() or "stripe" in k.lower()}
        lines.append(f"  {family[0]['mesh'].split('.')[-1]}: {len(family)} looks, {len(stripes)} stripe masks: "
                     + ", ".join(l["key"] for l in family))
    lines.append("Painted color-only groups:")
    for members in groups.values():
        if len(members) > 1:
            lines.append(f"  {' + '.join(members)}")
    lines.append("Closest painted pairs not grouped (score, a, b):")
    for score, a, b in sorted(s for s in pair_scores if s[0] > threshold)[:20]:
        lines.append(f"  {score:6.3f}  {a}  {b}")
    lines.append("Loosest painted pairs grouped:")
    for score, a, b in sorted((s for s in pair_scores if s[0] <= threshold), reverse=True)[:15]:
        lines.append(f"  {score:6.3f}  {a}  {b}")
    (folder / "report.txt").write_text("\n".join(lines) + "\n", encoding="utf-8")
    print("\n".join(lines))

    (folder / "groups.json").write_text(json.dumps({
        "threshold": threshold,
        "exact": {k: v for k, v in exact_of.items() if len(v) > 1},
        "tinted_families": [[l["key"] for l in f] for f in families.values()],
        "painted_patterns": list(groups.values()),
        "unresolved": [l["key"] for l in missing],
    }, indent=1), encoding="utf-8")

    # Contact sheets of the painted patterns: a row each, its group's diffuse stacks side by side.
    for frame, weight in sorted({weight_of(g) for g in groups.values()}):
        rows = [g for g in groups.values() if weight_of(g) == (frame, weight)]
        rows.sort(key=lambda g: (-len(g), g[0]))
        columns = max(len(g) for g in rows)
        sheet = Image.new("RGB", (max(columns, 3) * THUMB, len(rows) * (THUMB + LABEL)), (30, 30, 30))
        draw = ImageDraw.Draw(sheet)
        for r, members in enumerate(rows):
            for c, key in enumerate(members):
                look = by_key[key]
                diffuse = next((v["hash"] for k, v in look["textures"].items() if "diff" in k.lower()), None)
                x, y = c * THUMB, r * (THUMB + LABEL)
                if diffuse:
                    sheet.paste(Image.open(folder / "tex" / f"{diffuse}.png").convert("RGB").resize((THUMB, THUMB)), (x, y + LABEL))
                dupes = len(exact_of.get(key, [key])) - 1
                names = sorted({i.split("_")[1] for k2 in exact_of.get(key, [key]) for i in by_key[k2]["items"]})
                draw.text((x + 3, y + 2), f"{key}" + (f" +{dupes}" if dupes else ""), fill=(255, 200, 120))
                draw.text((x + 3, y + 17), ", ".join(names)[:30], fill=(200, 200, 200))
        sheet.save(folder / f"sheet_{frame}_{weight}.png")


if __name__ == "__main__":
    main()
