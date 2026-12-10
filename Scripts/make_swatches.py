# Writes swatches.json: the curated character creator's color picks (plan: curated-character-creator.md, chunk 4).
#
# Each species' slots come from the values ME's own NPCs wore on the curated heads (parts.json):
# every head's resolved tints (its exported .glb, CharacterTint's "tints"), and over them every other
# unnamed wearer's own head instances (the gitignored heads.values.json). One species uses the same
# parameter names in LE1, LE2, and LE3, so each species has one pool across the three games.
#
#   - A swatch is one NPC's whole set of a slot's parameters, moved together, so every combination
#     is one ME actually used: a turian's skin is its SkinTone, Bone, Socket, Teeth, second diffuse,
#     and detail color.
#   - A marking is a preset: the marking texture (by its shared file, textures/<hash>.dds) with its
#     channel selectors and face-mask regions, from one NPC. Its color is a separate slot. The first
#     marking is always "none" (both layers' selectors zeroed). A preset lists the games whose NPCs
#     wore it ("games"): each game's face shader draws the same values its own way.
#   - Near-duplicates (OKLab distance under MERGE) are merged, then farthest-point sampling keeps up
#     to PER_SLOT (about 24, a 6 x 4 grid), extremes included. Each slot is
#     sorted by hue band, then lightness.
#   - Stock looks (STOCK): the games' default instance values, which no harvested NPC wears, are
#     always kept; one may be marked "start", the creator's first pick for its slot.
#   - "suits": the quarian suits' colors (quarian creator, chunk 2): each suit's unnamed wearers'
#     whole sets (its 4 tint regions and the visor), the creator's starts and Randomize, and the
#     pooled palettes its color picker offers as quick chips (suit_colors below).
#   - "skins": each head's look as Complexion sees it, so the creator can step only through heads
#     that bake differently with the current picks (skin_looks below); "hidden" marks the looks
#     Complexion leaves out (HIDDEN_SKINS).
#
# Values are linear, as ME stores them. Numbers and our own ids only: no EA asset is copied.
#
# Run after the heads are exported into the project's GameData/parts/; reads and writes
# Manifests/ from any folder:
#   python Scripts/make_swatches.py
import hashlib
import json
import math
import os
import struct

# The manifests this reads and writes, and the exported heads (relative to the manifests).
MANIFESTS_DIR = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "Manifests")
PARTS_DIR = "../../../GameData/parts"
PER_SLOT = 24
# OKLab distance under which two swatches count as one (a just-visible difference is about 0.02).
MERGE = 0.02
# A marking preset whose strongest wearer is under this draws nothing visible, so it's left out.
MIN_MARKING_STRENGTH = 0.01
# An accent wearer counts only at this strength or more (below it the color barely shows).
MIN_ACCENT_STRENGTH = 0.1

# Marking presets that draw another kept preset's marks at another strength (the Marking Strength
# slider covers that), by marking prefix: each the preset's identity (texture file and drawn
# layers, marking_swatches). Found with Tools/visual_qa.ps1 -Sheet marking_maps: the baked face
# albedos' marking differences, cosine 0.98 or more across one head per game.
DUPLICATE_MARKINGS: dict[str, list[str]] = {
    "ASA_HED_": [
        '["c83710fdfc0cbc5c.dds", ["100/1000"]]',
    ],
    "TUR_HED_": [
        '["14b85aaaba898a43.dds", ["001/0000", "100/1110"]]',
        '["57f3706126de023f.dds", ["100/0101"]]',
        '["57f3706126de023f.dds", ["001/0101"]]',
    ],
    "SAL_HED_": [
        '["98d8b6f401ab510a.dds", ["001/1100"]]',
        '["98d8b6f401ab510a.dds", ["010/1010"]]',
        '["98d8b6f401ab510a.dds", ["101/0100"]]',
        '["98d8b6f401ab510a.dds", ["110/0010"]]',
        '["98d8b6f401ab510a.dds", ["010/0010"]]',
    ],
}
VERSION = 1

# Skins Complexion never offers (picked in QA), by any head wearing the look: every head
# with the same look is hidden too (it bakes the same). Their face shapes stay as NPC presets.
HIDDEN_SKINS = {
    # Male turian step 20 of 39 (0.61.0.3): a white smear across the middle of the face.
    "turian": ["turian_me3_citprs_ambis_cafe_csec_42f9"],
    # Asari steps 9, 13, 14, 15, and 21 of 40 (0.67.0.1): dark patches over the face.
    "asari": [
        "asari_me2_bioface_bosasavanguard_738a",
        "asari_me2_cithub_ad_burial_54a5",
        "asari_me2_cithub_rpplot4_d66d",
        "asari_me2_cithub_rpplot_contact4_428f",
        "asari_me2_bioface_side_sad_asari_872f",
    ],
}

# Each species' slots: the parameters that move together, the first being the swatch's main color
# (what the grid shows and sorts by). "kind" is "colors" for a set of colors and scalars, "marking"
# for a preset. Parameters a head keeps whatever its pick (the detail texture's channel selector,
# Addn_Mask_*) are in no slot.
SLOTS = {
    "turian": {
        "skin": {"kind": "colors", "params": [
            "SkinTone", "TUR_HED_Diff_Tint_Bone", "TUR_HED_Diff_Tint_Socket", "TUR_HED_Diff_Tint_Teeth",
            "TUR_HED_Diff_02_Colour", "TUR_HED_Diffuse02_Scalar", "TUR_HED_Addn_Colour"],
            "show": ["SkinTone", "TUR_HED_Diff_Tint_Bone"]},
        "eyes": {"kind": "colors", "params": ["EYE_Tint"]},
        "marking": {"kind": "marking", "texture": "TUR_HED_Tatt", "prefix": "TUR_HED_"},
        "marking_color": {"kind": "colors", "params": ["TUR_HED_Tatt_Colour"]},
    },
    "salarian": {
        "skin": {"kind": "colors", "params": [
            "SkinTone", "SAL_HED_Diff_02_Colour", "SAL_HED_Diffuse02_Scalar", "SAL_HED_Addn_Colour",
            "SAL_HED_Addn_Blend_Scalar"],
            "show": ["SkinTone", "SAL_HED_Diff_02_Colour"]},
        "eyes": {"kind": "colors", "params": ["SAL_HED_EYE_Iris_Vector", "SAL_HED_EYE_Pupil_Vector"]},
        "marking": {"kind": "marking", "texture": "SAL_HED_Tatt", "prefix": "SAL_HED_"},
        "marking_color": {"kind": "colors", "params": ["SAL_HED_Tatt_Colour"]},
    },
    "asari": {
        "skin": {"kind": "colors", "params": [
            "SkinTone", "ASA_HED_Diffuse_02_Colour", "ASA_HED_Diffuse_02_Colour_Scalar",
            "ASA_HED_Teeth_Colour_Vector"],
            "show": ["SkinTone", "ASA_HED_Diffuse_02_Colour"]},
        # The skin's accent (ASA_HED_Addn: the head's own pattern, scales or ridge streaks, picked by
        # its Addn_Mask_Vector) is a slot of its own (since 0.67.0.4): inside Skin Tone,
        # another NPC's accent color painted gold, white, or green over the pattern. "strength"
        # names its one scalar, which the creator's Accent Strength slider sets (starting at 0);
        # only wearers who show it (that scalar at MIN_ACCENT_STRENGTH or more) give colors.
        "accent": {"kind": "colors", "params": ["ASA_HED_Addn_Colour", "ASA_HED_Addn_Colour_Scalar"],
                   "strength": "ASA_HED_Addn_Colour_Scalar"},
        "eyes": {"kind": "colors", "params": ["EYE_Iris_Colour_Vector", "EYE_White_Colour_Vector"]},
        # Asari makeup is a slot of its own.
        "makeup": {"kind": "colors", "params": [
            "ASA_HED_MakeUp_Eyes", "ASA_HED_MakeUp_Lips", "ASA_HED_MakeUp_Switch_Scalar",
            "ASA_HED_Makeup_Blender_Vector"],
            "show": ["ASA_HED_MakeUp_Eyes", "ASA_HED_MakeUp_Lips"]},
        "marking": {"kind": "marking", "texture": "ASA_HED_Tatt", "prefix": "ASA_HED_",
                    "extra": ["ASA_HED_Tatt_Blender_Scalar"]},
        "marking_color": {"kind": "colors", "params": ["ASA_HED_Tatt_Colour"]},
    },
    "krogan": {
        "skin": {"kind": "colors", "params": [
            "SkinTone", "KRO_HED_Face_Grad_Vector", "KRO_HED_Face_Grad_Scalar", "KRO_HED_Lips_Grad_Vector",
            "KRO_HED_Lips_Grad_Scalar", "KRO_HED_Teeth_Vector", "KRO_HED_Addn_Colour_Vector",
            "KRO_HED_Addn_Colour_Scalar"],
            "show": ["SkinTone", "KRO_HED_Face_Grad_Vector"]},
        "eyes": {"kind": "colors", "params": ["EYE_Tint"]},
        # Krogan have no marking texture: their third slot is the plate.
        "headplate": {"kind": "colors", "params": [
            "KRO_HED_Helmet_Tint", "KRO_HED_Shell_Grad_Vector", "KRO_HED_Shell_Grad_Scalar"],
            "show": ["KRO_HED_Helmet_Tint", "KRO_HED_Shell_Grad_Vector"]},
    },
}
# Stock looks: a slot's values on the games' own default material instances, which every NPC
# wearing the stock head (no morph face, so never harvested) shows, and so the look players know
# best. Always kept, ahead of the NPCs' swatches; "start" marks the creator's first pick for
# that slot. Values read with `LexExport props <level> <instance>` (linear).
STOCK = {
    # No harvested NPC of these three wears their defaults either (2026-12-05): kept, with
    # no "start", so the creator still starts their eyes at random.
    "turian": {
        "eyes": [
            # TUR_HED_PROEye_Mat_1a (LE1), TUR_HED_Eye_Mat_1a (LE3): the same green.
            {"from": "stock_le1_le3", "tints": {"EYE_Tint": [0.399293, 0.70117, 0.404541, 1.0]}},
            # LE2's turians build on TUR_EYE_PROGarrus_Mat_1a, each overriding its tint;
            # its own tint is kept as LE2's default.
            {"from": "stock_le2", "tints": {"EYE_Tint": [0.21952, 0.197516, 0.436813, 1.0]}},
        ],
    },
    "krogan": {
        # KRO_EYE_PROBASE_MAT_1a: red in every game, a different strength in each.
        "eyes": [
            {"from": "stock_le1", "tints": {"EYE_Tint": [0.84337, 0.024223, 0.042987, 1.0]}},
            {"from": "stock_le2", "tints": {"EYE_Tint": [1.0, 0.0, 0.0, 1.0]}},
            {"from": "stock_le3", "tints": {"EYE_Tint": [0.529523, 0.011881, 0.000262, 1.0]}},
        ],
    },
    "asari": {
        # ASA_HED_EYE_MAT_1a (LE1, LE2) and ASA_HED_PROBase_EYE_MAT_1a (LE3): the same values.
        "eyes": [
            {"from": "stock_le1_le2_le3", "tints": {
                "EYE_Iris_Colour_Vector": [0.056374, 0.002263, 0.000057, 1.0],
                "EYE_White_Colour_Vector": [0.835528, 0.766744, 0.737205, 1.0]}},
        ],
    },
    "salarian": {
        # SAL_HED_EYE_Mat_1a. LE2 and LE3 share theirs: a gray iris around a near-black pupil (the
        # Dantius Towers workers, LE2). LE1's iris is near black too.
        "eyes": [
            {"from": "stock_le2_le3", "start": True, "tints": {
                "SAL_HED_EYE_Iris_Vector": [0.164552, 0.167965, 0.172967, 1.0],
                "SAL_HED_EYE_Pupil_Vector": [0.007155, 0.014311, 0.025371, 1.0]}},
            {"from": "stock_le1", "tints": {
                "SAL_HED_EYE_Iris_Vector": [0.017936, 0.020951, 0.025371, 1.0],
                "SAL_HED_EYE_Pupil_Vector": [0.007155, 0.014311, 0.025371, 1.0]}},
        ],
    },
}
# A marking's two layers: each a channel of the marking texture (Tatt_0N) over face-mask regions
# (Tatt_0N_Vector picks the mask's channels, Tatt_0N_Scalar its alpha).
LAYERS = ["Tatt_01", "Tatt_02"]
# LE3's stand-in marking texture on unmarked faces, all black.
BLACK = ".GBL_ARM_ALL_Black"


# ---------------------------------------------------------------
# READING
# ---------------------------------------------------------------

def glb_json(path: str) -> dict:
    """A .glb's JSON chunk (it starts at byte 20)."""
    with open(path, "rb") as f:
        header = f.read(20)
        length = struct.unpack_from("<I", header, 12)[0]
        return json.loads(f.read(length).decode("utf-8"))


def carried_files(gltf: dict) -> dict:
    """The head's shared textures: texture path -> its file, from the head's folder."""
    for node in gltf.get("nodes", []):
        if node.get("name") == "Carried":
            return node.get("extras", {}).get("tint_textures", {})
    return {}


def head_materials(gltf: dict) -> list[dict]:
    """The head's recolorable materials: { tints: name -> value, textures: parameter -> texture path }."""
    out = []
    for material in gltf.get("materials", []):
        me = material.get("extras", {}).get("me_material", {})
        if "tints" not in me:
            continue
        parameters = me.get("parameters", {})
        textures = {}
        for slot, parameter in (me.get("texture_parameters") or {}).items():
            if slot in parameters:
                textures[parameter] = parameters[slot]
        out.append({"tints": {k: v["value"] for k, v in me["tints"].items()}, "textures": textures})
    return out


def wearer_sets(entry: dict, harvested: dict, proper_names: set[str]) -> list[dict]:
    """Each unnamed wearer's own head-instance values: { vectors, scalars, textures }."""
    sets = []
    for lean, full in zip(harvested["users"], entry["users"]):
        if lean.get("name") in proper_names or str(lean.get("tag", "")).lower().startswith("hench_"):
            continue
        for material in full.get("head_materials") or []:
            if material:
                sets.append(material)
    return sets


# ---------------------------------------------------------------
# COLOR
# ---------------------------------------------------------------

def oklab(rgb: list[float]) -> tuple[float, float, float]:
    """OKLab of a linear sRGB color (values over 1 allowed)."""
    r, g, b = (max(0.0, c) for c in rgb[:3])
    l = 0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b
    m = 0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b
    s = 0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b
    l, m, s = (c ** (1.0 / 3.0) for c in (l, m, s))
    return (0.2104542553 * l + 0.7936177850 * m - 0.0040720468 * s,
            1.9779984951 * l - 2.4285922050 * m + 0.4505937099 * s,
            0.0259040371 * l + 0.7827717662 * m - 0.8086757660 * s)


def features(tints: dict, params: list[str]) -> list[float]:
    """A swatch as numbers to measure distance on: OKLab per color (the first counting most), scalars
    scaled down."""
    out = []
    for i, name in enumerate(params):
        value = tints.get(name)
        weight = 1.0 if i == 0 else 0.5
        if isinstance(value, list):
            out += [c * weight for c in oklab(value)]
        elif value is not None:
            out.append(float(value) * 0.1)
        else:
            out += [0.0, 0.0, 0.0]
    return out


def distance(a: list[float], b: list[float]) -> float:
    return math.sqrt(sum((x - y) ** 2 for x, y in zip(a, b)))


def curate(candidates: list[dict], key, seeds: int = 0) -> list[dict]:
    """Merges near-duplicates, then keeps PER_SLOT by farthest-point sampling (the most common
    swatch first, then always the one farthest from those kept). The first `seeds` candidates
    (stock looks) are always kept, and NPC swatches close to one merge into it."""
    merged = []
    for c in candidates:
        f = key(c)
        for m in merged:
            if distance(f, m["f"]) < MERGE:
                m["count"] += 1
                break
        else:
            merged.append({"c": c, "f": f, "count": 1})
    if len(merged) <= PER_SLOT:
        return [m["c"] for m in merged]
    # Seeds never merge with each other (they're distinct by design), so they're the first entries.
    kept = merged[:seeds] if seeds else [max(merged, key=lambda m: m["count"])]
    nearest = [min(distance(m["f"], k["f"]) for k in kept) for m in merged]
    while len(kept) < PER_SLOT:
        i = max(range(len(merged)), key=lambda j: nearest[j])
        kept.append(merged[i])
        nearest = [min(nearest[j], distance(merged[j]["f"], merged[i]["f"])) for j in range(len(merged))]
    return [m["c"] for m in kept]


def sort_key(color: list[float]) -> tuple:
    """Neutrals first, then 8 hue bands of 45 degrees, each light to dark."""
    lightness, a, b = oklab(color)
    chroma = math.hypot(a, b)
    band = -1 if chroma < 0.03 else int(((math.degrees(math.atan2(b, a)) + 360.0) % 360.0) // 45.0)
    return (band, -lightness)


def rounded(value):
    if isinstance(value, list):
        return [round(float(c), 4) for c in value]
    return round(float(value), 4)


# ---------------------------------------------------------------
# SLOTS
# ---------------------------------------------------------------

def color_swatches(sources: list[dict], spec: dict, stock: list[dict]) -> list[dict]:
    params = spec["params"]
    show = spec.get("show", [params[0]])
    strength = spec.get("strength")
    candidates = [dict(s, tints={p: rounded(v) for p, v in s["tints"].items()}) for s in stock]
    for source in sources:
        tints = source["tints"]
        if params[0] not in tints:
            continue
        # A wearer whose accent is off shows no color.
        if strength and float(tints.get(strength, 0.0)) < MIN_ACCENT_STRENGTH:
            continue
        candidates.append({"tints": {p: rounded(tints[p]) for p in params if p in tints}, "from": source["from"]})
    kept = curate(candidates, lambda c: features(c["tints"], params), len(stock))
    swatches = [dict(c, show=[c["tints"][s][:3] for s in show if s in c["tints"]]) for c in kept]
    swatches.sort(key=lambda s: sort_key(s["show"][0]))
    return swatches


def marking_params(spec: dict) -> list[str]:
    prefix = spec["prefix"]
    names = []
    for layer in LAYERS:
        names += [prefix + layer, prefix + layer + "_Vector", prefix + layer + "_Scalar"]
    return names + spec.get("extra", [])


def marking_strength(tints: dict, prefix: str) -> float:
    """A marking's overall strength, as the creator's Marking Strength slider reads it
    (CharacterSwatches.marking_strength): the blend scalar where the species has one (asari),
    else the strongest texture channel either layer picks."""
    blend = prefix + "Tatt_Blender_Scalar"
    if blend in tints:
        return float(tints[blend])
    return max(max(tints.get(prefix + layer, [0, 0, 0])[:3]) for layer in LAYERS)


def marking_on(tints: dict, prefix: str) -> bool:
    """Whether either layer draws: a texture channel picked over some mask region."""
    for layer in LAYERS:
        channel = tints.get(prefix + layer, [0, 0, 0])
        region = tints.get(prefix + layer + "_Vector", [0, 0, 0])
        strength = float(tints.get(prefix + layer + "_Scalar", 0.0))
        if max(channel[:3]) > 0.01 and (max(region[:3]) > 0.01 or strength > 0.01):
            return True
    return False


def marking_swatches(sources: list[dict], spec: dict, files: dict) -> list[dict]:
    prefix = spec["prefix"]
    params = marking_params(spec)
    none_tints = {}
    for name in params:
        none_tints[name] = 0.0 if name.endswith("_Scalar") else [0.0, 0.0, 0.0, 1.0]
    for name in spec.get("extra", []):
        none_tints[name] = 0.0
    # Presets by what they draw: the texture and each drawn layer's texture channel and mask
    # regions. Strengths and blends differ in small steps between NPCs, so presets drawing the same
    # pattern count as one, and the most worn are kept. Each keeps its strongest wearer's values
    # (the creator's Marking Strength slider starts there; 0.67.0.3: asari NPCs wearing a pattern
    # at strength 0 made it look missing), and one nobody wears visibly is dropped.
    duplicates = set(DUPLICATE_MARKINGS.get(prefix, []))
    presets: dict[str, dict] = {}
    for source in sources:
        tints, path = source["tints"], source["textures"].get(spec["texture"])
        texture = files.get((source["game"], path))
        # LE3 gives unmarked faces a plain black marking texture: that draws nothing.
        if texture is None or path.endswith(BLACK) or not all(p in tints for p in params[:6]) or not marking_on(tints, prefix):
            continue
        values = {p: rounded(tints[p]) for p in params if p in tints}
        identity = json.dumps([texture, sorted(drawn_layers(values, prefix))])
        if identity in duplicates:
            continue
        strength = marking_strength(values, prefix)
        if identity in presets:
            preset = presets[identity]
            preset["count"] += 1
            if strength > preset["strength"]:
                preset.update({"tints": values, "from": source["from"], "strength": strength})
        else:
            presets[identity] = {"tints": values, "textures": {spec["texture"]: texture}, "from": source["from"],
                                 "games": [], "count": 1, "strength": strength}
        # Each game's face shader draws a preset its own way (an LE1 asari's white cells are dots
        # on LE2's and LE3's heads): the games whose NPCs wore it, for the creator to filter by.
        if source["game"] not in presets[identity]["games"]:
            presets[identity]["games"] = sorted(presets[identity]["games"] + [source["game"]])
    visible = [p for p in presets.values() if p["strength"] >= MIN_MARKING_STRENGTH]
    found = sorted(visible, key=lambda p: -p["count"])[:PER_SLOT - 1]
    found.sort(key=lambda p: (p["textures"][spec["texture"]], sorted(drawn_layers(p["tints"], prefix))))
    for p in found:
        del p["count"]
        del p["strength"]
    return [{"tints": none_tints, "none": True}] + found


def drawn_layers(tints: dict, prefix: str) -> list[str]:
    """Each drawn layer as text: its texture channel and mask regions (channels over half on)."""
    layers = []
    for layer in LAYERS:
        channel = tints[prefix + layer][:3]
        region = tints[prefix + layer + "_Vector"][:3] + [float(tints[prefix + layer + "_Scalar"])]
        if max(channel) > 0.01 and max(region) > 0.01:
            layers.append("".join("1" if c > 0.5 else "0" for c in channel) + "/" + "".join("1" if c > 0.5 else "0" for c in region))
    return layers


# ---------------------------------------------------------------
# SKINS (Complexion)
# ---------------------------------------------------------------

def slot_owned(spec: dict) -> list[str]:
    """The parameters a slot's pick writes over the head's own (a marking's texture too)."""
    if spec["kind"] == "marking":
        return marking_params(spec) + [spec["texture"]]
    return spec["params"]


def short_hash(value) -> str:
    return hashlib.sha1(json.dumps(value, sort_keys=True).encode("utf-8")).hexdigest()[:10]


def skin_looks(gltf: dict, slots: dict) -> dict:
    """A head's skin as hashes of what its bake reads: { "look": the textures and values no slot
    owns, "own": slot -> the head's own values for that slot }. Two heads with the same look (and,
    for each slot left unpicked, the same own values) bake the same skin with any picks.

    Values no slot owns are the detail and region selectors (Addn_Mask_Vector and the like), which
    every species' shader reads as a dot with a mask's rgb only (checked 2026-12-04 on LE1, LE2,
    and LE3 heads), so their fourth component is left out: heads differing only there bake alike."""
    files = carried_files(gltf)
    owned = {name for spec in slots.values() for name in slot_owned(spec)}
    look = []
    own: dict[str, list] = {slot: [] for slot in slots}
    for material in head_materials(gltf):
        textures = {parameter: os.path.basename(files.get(path, path)) for parameter, path in material["textures"].items()}
        tints = {name: rounded(value) for name, value in material["tints"].items()}
        free = {name: (value[:3] if isinstance(value, list) else value) for name, value in tints.items() if name not in owned}
        look.append([{k: v for k, v in textures.items() if k not in owned}, free])
        for slot, spec in slots.items():
            names = slot_owned(spec)
            own[slot].append([{k: v for k, v in textures.items() if k in names}, {k: v for k, v in tints.items() if k in names}])
    return {"look": short_hash(look), "own": {slot: short_hash(values) for slot, values in own.items()}}


# ---------------------------------------------------------------
# QUARIAN SUITS
# ---------------------------------------------------------------

## The suit colors a creator set holds (Species.SUIT_TINTS): the 4 regions, then the visor.
SUIT_REGIONS = ["TNT_Colour_01", "TNT_Colour_02", "TNT_Colour_03", "TNT_Colour_04"]
VISOR_COLOR = "VSR_Colour_01"
## Named wearers' tags (Tali's crew, admirals, Veetor, Kenn, Tali's test pawn), left out like the
## heads' proper names; Tali's own meshes (*_TLI_*) are never the generic suits anyway.
SUIT_NAMED_TAGS = ("hench_", "global_admiral", "global_xen", "global_han", "global_koris",
                   "profre_veetor", "omghub_kenn", "temp_tali")
## The generic suit meshes by sex: female LGTa, male MEDa.
SUIT_MESHES = {"female": "QRN_FAC_ARM_LGTa_MDL", "male": "QRN_FAC_ARM_MEDa_MDL"}
## The picker's quick chips: at most this many suit colors and visor colors.
SUIT_CHIPS = 20
VISOR_CHIPS = 8


def suit_wearer_colors(harvest: dict, values: dict) -> list[dict]:
    """Each unnamed generic-suit wearer's own colors: { sex, game, colors: name -> [r, g, b] }."""
    out = []
    for wearer in harvest.get("suits", []):
        tag = str(wearer.get("tag", "")).lower()
        if tag.startswith(SUIT_NAMED_TAGS):
            continue
        sex = next((s for s, mesh in SUIT_MESHES.items() if wearer["body"].endswith("." + mesh)), None)
        if sex is None:
            continue
        colors = {}
        for material in (values.get(wearer["id"], {}).get("materials") or []):
            for name, value in ((material or {}).get("vectors") or {}).items():
                if name in SUIT_REGIONS or name == VISOR_COLOR:
                    colors[name] = rounded(value[:3])
        if colors:
            out.append({"sex": sex, "game": wearer["package"][:3], "colors": colors})
    return out


def suit_own_colors(gltf: dict) -> dict:
    """An exported suit's own colors (its NPC's): the regions from its tints, the visor's from me_visor."""
    colors = {}
    for material in head_materials(gltf):
        for name in SUIT_REGIONS:
            if name in material["tints"]:
                colors[name] = rounded(material["tints"][name][:3])
    for material in gltf.get("materials", []):
        visor = material.get("extras", {}).get("me_visor")
        if visor and "colour_01" in visor:
            colors[VISOR_COLOR] = rounded(visor["colour_01"][:3])
    return colors


def palette(colors: list[list[float]], limit: int) -> list[list[float]]:
    """Colors merged under MERGE in OKLab, the most worn first, then farthest-point sampled to
    `limit`, sorted as the swatch grids are."""
    global PER_SLOT
    kept_limit, PER_SLOT = PER_SLOT, limit
    try:
        kept = curate([{"color": c} for c in colors], lambda c: list(oklab(c["color"])))
    finally:
        PER_SLOT = kept_limit
    return sorted((k["color"] for k in kept), key=sort_key)


def suit_colors(parts: list[dict], harvest: dict, values: dict) -> dict:
    """The creator's suit colors: per suit part its wearers' whole sets ("sets": the suit's own
    NPC's first, then each distinct unnamed wearer's of that sex, and for a female suit of that
    pattern's game; a color a wearer doesn't set is the suit's own), and the pooled "palette" (every
    region color) and "visors" the picker offers."""
    wearers = suit_wearer_colors(harvest, values)
    sets = {}
    for part in parts:
        if part.get("part") != "suit":
            continue
        path = os.path.join(PARTS_DIR, part["out"])
        if not os.path.exists(path):
            print(f"{part['id']} not exported yet: skipped")
            continue
        own = suit_own_colors(glb_json(path))
        game = {"me2": "ME2", "me3": "ME3"}.get(part.get("pattern", ""))
        found = [own]
        for wearer in wearers:
            if wearer["sex"] != part["sex"] or (game and wearer["game"] != game):
                continue
            colors = dict(own)
            colors.update(wearer["colors"])
            if colors not in found:
                found.append(colors)
        sets[part["id"]] = [{name: c[name] for name in SUIT_REGIONS + [VISOR_COLOR] if name in c} for c in found]
    region_colors = [c[name] for found in sets.values() for c in found for name in SUIT_REGIONS if name in c]
    region_colors += [w["colors"][name] for w in wearers for name in SUIT_REGIONS if name in w["colors"]]
    visor_colors = [c[VISOR_COLOR] for found in sets.values() for c in found if VISOR_COLOR in c]
    visor_colors += [w["colors"][VISOR_COLOR] for w in wearers if VISOR_COLOR in w["colors"]]
    print("suits:", ", ".join(f"{suit} {len(found)} sets" for suit, found in sets.items()))
    return {"sets": sets, "palette": palette(region_colors, SUIT_CHIPS), "visors": palette(visor_colors, VISOR_CHIPS)}


# ---------------------------------------------------------------
# MAIN
# ---------------------------------------------------------------

def main() -> None:
    os.chdir(MANIFESTS_DIR)
    parts = json.load(open("parts.json", encoding="utf-8"))["parts"]
    harvest = json.load(open("heads.json", encoding="utf-8"))
    harvested = {h["id"]: h for h in harvest["heads"]}
    proper_names = set(harvest["proper_names"])
    all_values = json.load(open("heads.values.json", encoding="utf-8"))
    values = all_values["heads"]

    sources_by_species: dict[str, list[dict]] = {}
    # Species -> head id -> skin_looks.
    skins: dict[str, dict] = {}
    # (game, texture path) -> shared file name: the same path names other textures in each game.
    files: dict[tuple[str, str], str] = {}
    missing = 0
    for part in parts:
        if part["part"] != "head":
            continue
        path = os.path.join(PARTS_DIR, part["out"])
        if not os.path.exists(path):
            missing += 1
            continue
        sources = sources_by_species.setdefault(part["species"], [])
        game = harvested[part["id"]]["game"]
        gltf = glb_json(path)
        for key, file in carried_files(gltf).items():
            files[(game, key)] = os.path.basename(file)
        materials = head_materials(gltf)
        if part["species"] in SLOTS:
            skins.setdefault(part["species"], {})[part["id"]] = skin_looks(gltf, SLOTS[part["species"]])
        for material in materials:
            sources.append({"tints": material["tints"], "textures": material["textures"], "from": part["id"], "game": game})
        # Every other wearer's own values over the head's resolved ones, material by material: a
        # wearer's instance goes on the head material whose parameters it sets.
        for wearer in wearer_sets(values[part["id"]], harvested[part["id"]], proper_names):
            own = dict(wearer.get("vectors") or {})
            own.update(wearer.get("scalars") or {})
            if not own:
                continue
            for material in materials:
                if not set(own) & set(material["tints"]):
                    continue
                tints = dict(material["tints"])
                tints.update({k: v for k, v in own.items() if k in tints})
                textures = dict(material["textures"])
                textures.update({k: v for k, v in (wearer.get("textures") or {}).items() if k in textures})
                sources.append({"tints": tints, "textures": textures, "from": part["id"], "game": game})

    species_out = {}
    for species, slots in SLOTS.items():
        sources = sources_by_species.get(species, [])
        species_out[species] = {}
        for slot, spec in slots.items():
            if spec["kind"] == "marking":
                species_out[species][slot] = marking_swatches(sources, spec, files)
            else:
                species_out[species][slot] = color_swatches(sources, spec, STOCK.get(species, {}).get(slot, []))
        print(species, ", ".join(f"{slot} {len(s)}" for slot, s in species_out[species].items()),
              f"(from {len(sources)} material sets)")
    if missing:
        print(f"{missing} heads not exported yet were skipped")

    # Mark the hidden looks on every head that wears them.
    for species, hidden_heads in HIDDEN_SKINS.items():
        heads = skins.get(species, {})
        looks = {heads[head_id]["look"] for head_id in hidden_heads if head_id in heads}
        for head_id, look in heads.items():
            if look["look"] in looks:
                look["hidden"] = True
                print(f"{species}: skin of {head_id} hidden")

    suits = suit_colors(parts, harvest, all_values.get("suits", {}))
    print(f"suit palette {len(suits['palette'])}, visor palette {len(suits['visors'])}")

    with open("swatches.json", "w", encoding="utf-8", newline="\n") as out:
        out.write('{\n "version": %d,\n "species": {\n' % VERSION)
        blocks = []
        for species, slots in species_out.items():
            lines = []
            for slot, swatches in slots.items():
                lines.append('   "%s": [\n%s\n   ]' % (slot, ",\n".join("    " + json.dumps(s) for s in swatches)))
            blocks.append('  "%s": {\n%s\n  }' % (species, ",\n".join(lines)))
        out.write(",\n".join(blocks))
        # Each head's skin_looks, one line a head.
        out.write('\n },\n "skins": {\n')
        skin_blocks = []
        for species, heads in skins.items():
            rows = ",\n".join('   "%s": %s' % (head_id, json.dumps(look)) for head_id, look in heads.items())
            skin_blocks.append('  "%s": {\n%s\n  }' % (species, rows))
        out.write(",\n".join(skin_blocks))
        # The quarian suits' sets (one line a set) and palettes.
        out.write('\n },\n "suits": {\n  "sets": {\n')
        set_blocks = []
        for suit, found in suits["sets"].items():
            rows = ",\n".join("    " + json.dumps(colors) for colors in found)
            set_blocks.append('   "%s": [\n%s\n   ]' % (suit, rows))
        out.write(",\n".join(set_blocks))
        out.write('\n  },\n  "palette": %s,\n  "visors": %s\n }\n}\n' % (json.dumps(suits["palette"]), json.dumps(suits["visors"])))


if __name__ == "__main__":
    main()
