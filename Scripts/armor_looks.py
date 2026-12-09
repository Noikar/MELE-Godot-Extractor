# Writes Manifests/armor_looks.json: which body each armor item draws, per wearer (inventory
# chunk 4; plan: inventory-armor-weapons.md). Reads `LexExport armor-audit`'s looks.json (every
# look armor.json names, resolved to ME1's package, mesh, and material instance, with its
# parameters) and Core/Items/Data/armor.json:
#   dotnet run -c Release -- armor-audit ../../Core/Items/Data/armor.json <audit folder>
#   py Tools/LexExport/Scripts/armor_looks.py <audit folder>
# then run make_parts.py, which exports every body the file lists.
#
# The file (committed, shipped beside parts.json; ids, paths, and numbers only):
#   items:  item id -> wearer -> look id. Wearers are ours: human_male and human_female take ME1's
#           player rows (Onyx is the N7 armor there, a plain look on henchmen), asari HenchAsari's,
#           turian and krogan their henchman's. Salarians and quarians have no rows (chunks 5-6).
#   looks:  look id (<frame>_<kind><letter><material>, from the resolved instance, so ME1's gaps
#           that borrow the medium look share its id) -> frame, body (a parts.json id), the ME1
#           instance, and for a tinted look its parameter values (tints: name -> value, as the
#           body's --tints extras name them), which the game bakes onto the body (CharacterTint).
#   bodies: body id -> what make_parts.py exports: frame, package, mesh, instance, and tints true
#           for a tinted body. Painted looks get one body each; a tinted family (ME1's HGR master:
#           shared diffuse, normal, and tint stacks, colors per look) gets one body per stripe mask
#           (the mask is a texture, not a parameter), exported with its first look's instance.
#           A painted look that is the frame's default armor (make_parts.py FRAMES) uses that body.
import json
import re
import sys
from pathlib import Path

from make_parts import FRAMES

SCRIPTS = Path(__file__).resolve().parent
MANIFESTS = SCRIPTS.parent / "Manifests"
ARMOR = SCRIPTS.parents[2] / "Core" / "Items" / "Data" / "armor.json"

VERSION = 1

# HGR parameters that only scale the specular: the base-pass translation the game recolors with
# never reads them (its tints are the colors, params, stripe, and CubeMap_Intensity_Scalar), and
# the body's specular map is baked once from its own instance, so a look's own values can't
# apply. Some turian instances leave one unset (the master's default), so they're left out.
SPECULAR_ONLY = {"HGR_Base_Spec", "HGR_Spec_Control"}

# Our wearers, each with ME1's appearance rows in order of preference, and its frame.
WEARERS = {
    "human_male": (["PlayerMale", "HenchMale"], "hmm"),
    "human_female": (["PlayerFemale", "HenchFemale"], "hmf"),
    "asari": (["HenchAsari"], "hmf"),
    "turian": (["HenchTurian"], "tur"),
    "krogan": (["HenchKrogan"], "kro"),
}


def is_tinted(look: dict) -> bool:
    return "HGR_MASTER" in (look.get("base") or "")


def kind_of(mesh: str) -> str:
    """'MEDc.HMM_ARM_MEDc_MDL' -> 'medc'."""
    return re.search(r"_ARM_([A-Z]{3}[a-z])_MDL$", mesh).group(1).lower()


def material_of(mic: str) -> int:
    """'MEDc.HMM_ARM_MEDc_MAT_4a' -> 4 (one turian instance is _Mat_1a)."""
    return int(re.search(r"_MAT_(\d+)a$", mic, re.IGNORECASE).group(1))


def stripe_of(look: dict) -> str:
    return next(v["path"] for k, v in look["textures"].items() if "stripe" in k.lower())


def rounded(value):
    if isinstance(value, list):
        return [round(v, 6) for v in value]
    return round(value, 6)


def main() -> None:
    audit = json.loads((Path(sys.argv[1]) / "looks.json").read_text(encoding="utf-8"))
    armor = json.loads(ARMOR.read_text(encoding="utf-8"))["items"]
    by_key = {l["key"]: l for l in audit}
    unresolved = [l["key"] for l in audit if not l.get("mesh") or not l.get("mic")]
    if unresolved:
        sys.exit(f"Unresolved looks (fix armor-audit first): {', '.join(unresolved)}")

    # Items -> wearer -> the audit's look, keeping only looks one of our wearers uses.
    items: dict[str, dict[str, str]] = {}
    used: dict[str, dict] = {}
    for item_id, item in sorted(armor.items()):
        rows = item.get("looks") or {}
        for wearer, (sources, frame) in WEARERS.items():
            row = next((rows[s] for s in sources if s in rows), None)
            if row is None:
                continue
            look = by_key[f"{frame}_{item['weight']}_{row[0]}_{row[1]}"]
            look_id = f"{frame}_{kind_of(look['mesh'])}{material_of(look['mic'])}"
            if look_id in used and (used[look_id]["mesh"], used[look_id]["mic"]) != (look["mesh"], look["mic"]):
                sys.exit(f"{look_id}: two instances share an id")
            used.setdefault(look_id, look)
            items.setdefault(item_id, {})[wearer] = look_id

    # Bodies: painted looks one each (the default armor's own body where it matches), tinted
    # families one per stripe mask.
    looks: dict[str, dict] = {}
    bodies: dict[str, dict] = {}
    stripes: dict[tuple[str, str], list[str]] = {}
    for look_id, look in sorted(used.items(), key=lambda kv: (kv[1]["frame"], kv[1]["mesh"], material_of(kv[1]["mic"]))):
        frame, kind = look["frame"], kind_of(look["mesh"])
        entry = {"frame": frame, "package": look["package"], "mesh": look["mesh"], "mic": look["mic"]}
        if is_tinted(look):
            family = stripes.setdefault((frame, look["mesh"]), [])
            if stripe_of(look) not in family:
                family.append(stripe_of(look))
                body_id = f"body_{frame}_{kind}_tint{len(family)}"
                bodies[body_id] = {**entry, "tints": True}
            body_id = f"body_{frame}_{kind}_tint{family.index(stripe_of(look)) + 1}"
            tints = {**look["vectors"], **look["scalars"]}
            entry.update(body=body_id, tints={name: rounded(tints[name]) for name in sorted(tints) if name not in SPECULAR_ONLY})
        else:
            default = FRAMES.get(frame, {})
            if (look["package"], look["mesh"], look["mic"]) == (default.get("package"), default.get("mesh"), default.get("mat")):
                body_id = f"body_{frame}_explorer"
            else:
                body_id = f"body_{frame}_{kind}{material_of(look['mic'])}"
                bodies[body_id] = entry.copy()
            entry["body"] = body_id
        looks[look_id] = entry

    # Every look of a tinted body must set the same parameters, so its values define it fully.
    for body_id in (b for b in bodies if bodies[b].get("tints")):
        names = {json.dumps(sorted(l["tints"])) for l in looks.values() if l["body"] == body_id}
        if len(names) != 1:
            sys.exit(f"{body_id}: its looks set different parameters")

    out = MANIFESTS / "armor_looks.json"
    with open(out, "w", encoding="utf-8", newline="\n") as f:
        f.write('{\n "version": %d,\n' % VERSION)
        for name, table in (("items", items), ("looks", looks), ("bodies", bodies)):
            f.write(' "%s": {\n' % name)
            f.write(",\n".join(f"  {json.dumps(k)}: {json.dumps(v)}" for k, v in table.items()))
            f.write("\n }" + (",\n" if name != "bodies" else "\n"))
        f.write("}\n")
    tinted = sum(1 for b in bodies.values() if b.get("tints"))
    print(f"{out.name}: {len(items)} items, {len(looks)} looks, {len(bodies)} bodies "
          f"({len(bodies) - tinted} painted, {tinted} tinted), "
          f"{sum(1 for l in looks.values() if l['body'].endswith('_explorer'))} on the default bodies")


if __name__ == "__main__":
    main()
