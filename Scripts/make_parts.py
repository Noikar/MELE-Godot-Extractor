# Writes parts.json: the curated character creator's parts (plan: curated-character-creator.md).
#
#   - clips: one clip library per skeleton frame, the skeleton and clips only (mesh --clips-only),
#     baked on that frame's default-armor body with the clips its whole-NPC model in
#     characters.json plays
#   - body: one default-armor body per frame, with no head (ME1's Devlon Explorer, resolved per
#     wearer through ME1's Items_ItemEffectLevels; ME1 has no salarian rows, so salarians wear
#     ME1's own SAL_ARM_LGTa, and krogan have no light rows, so they wear Explorer's medium)
#   - head: every harvested alien head left after the cull (heads.json: not named, not
#     excluded), exported alone with its first wearer's head instances (--morph-mat), carrying
#     its materials' shaders translated for the game's recoloring bake (--tints, CharacterTint),
#     whose raw textures it shares with every other head in textures/ (--shared-textures),
#     and each vertex's index in the game's mesh (--vertex-ids, for the face sliders)
#   - faces: one per species, every curated head's shape as a difference from the species'
#     canonical base head (ME1's), in its vertex order, for the face sliders (LexExport
#     FacesCommand; plan: alien-face-sliders.md). Each lists its heads' packages and faces, and
#     its other sex's base heads ("sexes", FaceSexes.cs: her shape and skin mapped onto his)
#   - base: a species' other-sex base head (SEX_BASES), a plain head mesh the male sliders and
#     skin are carried onto; not a "head" part, so it never lists among the male heads
#
# Frames: hmm (human men), hmf (human women and asari: asari wear HMF bodies), tur, sal, kro,
# tuf (female turians: LE3's Nyreen, the only female turian in the trilogy, from the Omega DLC).
# Every head and body of a frame shares its bind pose (Neck and Head within 2 mm, no rotation
# difference, across LE1-3; checked 2026-11-28), so any head goes on any body of its frame.
#
# Run after a harvest (needs the gitignored Manifests/heads.values.json); reads and writes
# Manifests/ from any folder:
#   python Scripts/make_parts.py
import json
import os

# The faces files' version (FacesCommand.FileVersion).
FACES_FORMAT = 2
# Bumped when the human creator's export changes (2: hair keeps its opacity), so it extracts again.
CREATOR_FORMAT = 2

# LE3's Omega DLC package with Nyreen's head, armor, and clips (paths ME3/<DLC>/<file>).
NYREEN = "ME3/DLC_EXP_Pack002/BioH_Nyreen_00.pcc"

# The manifests this reads and writes.
MANIFESTS_DIR = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "Manifests")

# Explorer's ME1 material id n is the _MAT_<n+1>a instance.
FRAMES = {
    "hmm": {"package": "ME1/BIOG_HMM_ARM_LGT_R.pcc", "mesh": "LGTa.HMM_ARM_LGTa_MDL",
            "mat": "LGTa.HMM_ARM_LGTa_MAT_3a", "clips_from": "human_wards_a"},
    "hmf": {"package": "ME1/BIOG_HMF_ARM_LGT_R.pcc", "mesh": "LGTa.HMF_ARM_LGTa_MDL",
            "mat": "LGTa.HMF_ARM_LGTa_MAT_3a", "clips_from": "human_civilian"},
    "tur": {"package": "ME1/BIOG_TUR_ARM_LGT_R.pcc", "mesh": "LGTa.TUR_ARM_LGTa_MDL",
            "mat": "LGTa.TUR_ARM_LGTa_MAT_2a", "clips_from": "turian_presidium_a"},
    # ME1's salarian light armor is only in levels: Virmire's STG camp.
    "sal": {"package": "ME1/BIOA_JUG20_08_DSG.pcc", "mesh": "biog_sal_arm_lgt_r.LGTa.SAL_ARM_LGTa_MDL",
            "mat": "biog_sal_arm_lgt_r.LGTa.SAL_ARM_LGTa_MAT_3a", "clips_from": "salarian_choras"},
    "kro": {"package": "ME1/BIOG_KRO_ARM_MED_R.pcc", "mesh": "MEDa.KRO_ARM_MEDa_MDL",
            "mat": "MEDa.KRO_ARM_MEDa_MAT_2a", "clips_from": "krogan_choras"},
    # Nyreen's armor (her hooded civilian outfit is NYRb), the default until the armor system.
    # Her skeleton is the male turian's (110 bones, every bone within 1 mm), so she plays the
    # male turian clips as LE3 has her do, but holsters with the HMF clip LE3 gives her.
    "tuf": {"package": NYREEN, "mesh": "BIOG_TUF_ARM_NYR.NYRa.TUF_ARM_NYR_MDL",
            "mat": "BIOG_TUF_ARM_NYR.NYRa.TUF_ARM_NYRa_MAT_1a", "clips_from": "turian_presidium_a", "armor": "nyreen",
            "clip_swaps": {"Holster": "BIOG_HMF_CB_A.HMF_CB_PistolHolster_CB_Holster=Holster@" + NYREEN}},
}
# The other sex's base heads, by species: each a plain head mesh (no BioMorphFace) that the
# male sliders move and the male skin dresses through the faces file (FaceSexes.cs); "uv_map"
# is that file's name beside the faces file.
SEX_BASES = {
    "turian": [{"sex": "female", "frame": "tuf", "package": NYREEN,
                "mesh": "BIOG_TUF_HED_PROMorph_R.NYR_HED.TUF_HED_NYR_MDL", "uv_map": "turian_female_uv.bin",
                # The male head fitted to her shape (FaceSexFile.cs), beside the faces file.
                "fit": "turian_female.bin",
                # A UV point inside each mouth-interior island (FaceSexes.cs): his in ME1's base
                # head's layout (gums, the green inner plate, the blue tongue), hers in her own
                # (inner mouth, tongue, teeth). Her outer skin never maps onto his: once aligned,
                # her lips and chin lie nearest his gums and took their pink and green.
                "inside": {"male": [[0.1142, 0.9606], [0.9759, 0.1297], [0.9382, 0.3286]],
                           "female": [[0.0763, 0.5233], [0.2678, 0.2054], [0.9855, 0.2574]]},
                # His eyelid island, taken only by her skin this close to her eyeball (cm): his
                # lid is black where it tucks against the eyeball, which her open socket shows
                # (Nyreen's and Vetra's lids are skin with a thin dark line at the eye).
                "lid": {"male": [[0.0638, 0.0195]], "reach": 0.3},
                # Her cheek spur (her long cheek plate and the strip under it, past the spur's root)
                # takes his curved crest horn: no male plate reaches that far, and nearest it drew his
                # neck's soft skin (chosen 2026-12-05). Its centerline and reach come from
                # face_sexes.json's slider of that id (spur_curve).
                "spur": {"male": [[0.57, 0.27]], "female": [[0.664, 0.342], [0.86, 0.55]], "slider": "spur_length"},
                # Her painted lid line's width (mm), +Y eye then -Y, per 4 degrees from up around his
                # fitted eye's axis (toward the outer corner first), for her socket skin on his lids
                # and floor (FaceSexSocket.cs, SocketFloor). Measured on her baked head texture by
                # Tools/SpurPrototypes/eye_rim/dump_floor.py; measure again if the fit changes.
                "lid_line": [[
                              1.35, 1.43, 1.53, 1.6, 1.53, 1.48, 1.43, 1.43, 1.43, 1.4, 1.35, 1.4, 1.75, 1.83, 2.47,
                              2.62, 2.87, 3, 3.23, 3.47, 2.72, 2.67, 2.43, 2.13, 1.53, 1.2, 1.25, 1.1, 0.92, 0.98,
                              0.93, 0.9, 0.92, 0.97, 1.2, 1.22, 1.23, 1.22, 1.2, 1.17, 1.12, 1.1, 1.03, 1.02, 1.02,
                              1.02, 1.05, 1.1, 1.2, 1.25, 1.32, 1.4, 1.45, 1.4, 1.32, 1.4, 1.43, 1.57, 1.48, 1.3,
                              1.15, 0.85, 0.98, 0.65, 0.62, 0.92, 1.28, 1.42, 1.07, 1.07, 1.02, 0.97, 0.83, 0.93, 1.15,
                              1.35, 1.47, 1.43, 1.43, 1.48, 1.47, 1.48, 1.55, 1.6, 1.53, 1.42, 1.3, 1.2, 1.2, 1.22], [
                              1.42, 1.48, 1.58, 1.65, 1.58, 1.53, 1.48, 1.47, 1.45, 1.4, 1.35, 1.42, 1.77, 1.87, 2.52,
                              2.67, 2.92, 3.07, 3.28, 3.48, 2.68, 2.6, 2.32, 1.98, 1.4, 1.08, 1.18, 0.92, 0.77, 0.85,
                              0.78, 0.77, 0.73, 0.93, 1.13, 1.12, 1.12, 1.08, 1.08, 1.05, 1.03, 1.03, 1, 0.98, 1,
                              1, 1, 1.05, 1.13, 1.18, 1.25, 1.33, 1.4, 1.33, 1.25, 1.38, 1.42, 1.4, 1.5, 1.35,
                              1.3, 1, 1.15, 0.95, 0.75, 1.05, 1.32, 1.4, 1.03, 1.05, 1, 0.93, 0.8, 0.95, 1.13,
                              1.33, 1.48, 1.42, 1.45, 1.47, 1.5, 1.53, 1.57, 1.67, 1.58, 1.48, 1.37, 1.27, 1.28, 1.28]]}],
}


def spur_curve(species: str, sex: str, spur: dict) -> dict:
    """A sex base's "spur" with its slider's centerline (glTF meters) and reach (its radius and
    falloff) from face_sexes.json, so the two never drift apart."""
    with open(os.path.join(MANIFESTS_DIR, "face_sexes.json"), encoding="utf-8") as f:
        entry = json.load(f)["species"][species][sex]
    slider = next(s for s in entry["sliders"] if s["id"] == spur["slider"])
    return {"male": spur["male"], "female": spur["female"], "curve": slider["curve"],
            "reach": round(slider["radius"] + slider["falloff"], 4)}


# The frame each species' heads go on (humans come with ME1's sliders, chunk 6).
HEAD_FRAMES = {"asari": "hmf", "krogan": "kro", "salarian": "sal", "turian": "tur"}
# Heads LEX can't build (BioMorphFace.ParseProperties throws on a missing array; 2026-11-28's
# export of every head).
UNREADABLE: set[str] = {
    "asari_me3_asaricivilian01_face_2272", "asari_me3_citsam_commando_01_face_ede7",
    "asari_me3_citsam_commando_02_face_c80b", "krogan_me1_lav70_boss_85b8",
    "krogan_me1_war50_krogan_8004", "krogan_me3_krogru_squad1_face_add7",
    "salarian_me3_citprs_scientist_cccf", "turian_me3_citwrd_chorban_csec_guard_e2f3",
    "turian_me3_csec_turian_1_c4f1", "turian_me3_procit_medic2_tur_af2d",
}
HEAD_TEXTURE = "1024"
# Where the heads' raw textures go, from a head's folder (heads/<species>/): textures/ beside
# heads/, each file once by content, so heads of one base head share them.
SHARED_TEXTURES = "../../textures"
VERSION = 5  # 2: eyelash masks read linearized (sRGB), as ME1 draws them; 3: ME2/ME3 lashes blend too; 4: the specular leaves out what the shader draws with the light off (faces' rim glow); 5: specular_tints, the values the specular was baked with


def clip_args(entry: dict) -> list[str]:
    """The entry's clip options, each clip given its package: the library's isn't the NPC's."""
    args = entry["args"]
    clips = args[args.index("--anim"):]
    out = []
    for i, arg in enumerate(clips):
        if i > 0 and clips[i - 1] == "--anim" and "@" not in arg:
            arg += "@" + entry["package"]
        elif i > 0 and clips[i - 1] == "--add":
            arg = ",".join(p if "@" in p else p + "@" + entry["package"] for p in arg.split(","))
        out.append(arg)
    return out


def swap_clips(args: list[str], swaps: dict[str, str]) -> list[str]:
    """The clip options with each named clip (the name after "=") taken from elsewhere."""
    out = list(args)
    for i in range(1, len(out)):
        if out[i - 1] == "--anim":
            name = out[i].split("@", 1)[0].split("=", 1)[-1]
            if name in swaps:
                out[i] = swaps[name]
    return out


def main() -> None:
    os.chdir(MANIFESTS_DIR)
    characters = {e["id"]: e for e in json.load(open("characters.json", encoding="utf-8"))["characters"]}
    harvest = json.load(open("heads.json", encoding="utf-8"))
    values = json.load(open("heads.values.json", encoding="utf-8"))["heads"]
    excluded = set(harvest["exclude"])

    parts = []
    for frame, f in FRAMES.items():
        clips = swap_clips(clip_args(characters[f["clips_from"]]), f.get("clip_swaps", {}))
        parts.append({"id": f"clips_{frame}", "part": "clips", "frame": frame, "label": f"{frame} clips",
                      "package": f["package"], "out": f"clips/{frame}.glb",
                      "args": [f["mesh"], "--clips-only"] + clips})
    for frame, f in FRAMES.items():
        armor = f.get("armor", "explorer")
        parts.append({"id": f"body_{frame}_{armor}", "part": "body", "frame": frame, "armor": armor,
                      "label": f"{frame} {armor.capitalize()} armor", "package": f["package"],
                      "out": f"bodies/{frame}_{armor}.glb", "args": [f["mesh"], "--mat", f["mat"]]})
    # The other sex's base heads, exported as the heads are (recolor data, vertex ids).
    for species, sexes in SEX_BASES.items():
        for sex in sexes:
            parts.append({"id": f"base_{species}_{sex['sex']}", "part": "base", "species": species, "sex": sex["sex"],
                          "frame": sex["frame"], "label": f"{species} {sex['sex']} base head", "package": sex["package"],
                          "out": f"heads/{species}_{sex['sex']}/base.glb",
                          "args": [sex["mesh"], "--max-texture", HEAD_TEXTURE, "--tints", "--shared-textures", SHARED_TEXTURES,
                                   "--vertex-ids"]})

    heads = 0
    # Per species, the heads its faces entry reads: each head's package and BioMorphFace.
    faces: dict[str, list[dict]] = {}
    for h in harvest["heads"]:
        frame = HEAD_FRAMES.get(h["species"])
        if frame is None or "named" in h or h["id"] in excluded or h["id"] in UNREADABLE:
            continue
        args, package = ["--morph", h["face"]], h["package"]
        # The first wearer with head instances (LE2/LE3 keep skin tones there), from its package.
        for lean, full in zip(h["users"], values[h["id"]]["users"]):
            mats = full.get("head_materials")
            if mats and any(m for m in mats):
                args += ["--morph-mat", ",".join(m["material"] if m else "-" for m in mats)]
                package = lean.get("package", h["package"])
                break
        parts.append({"id": h["id"], "part": "head", "species": h["species"], "frame": frame, "label": h["id"],
                      "package": package, "out": f"heads/{h['species']}/{h['id']}.glb",
                      "args": args + ["--max-texture", HEAD_TEXTURE, "--tints", "--shared-textures", SHARED_TEXTURES,
                               "--vertex-ids"]})
        faces.setdefault(h["species"], []).append({"id": h["id"], "package": package, "face": h["face"]})
        heads += 1

    # The face sliders' data, one file per species (FacesCommand).
    for species in sorted(faces):
        # "format": the faces file's version, so a change to it re-extracts (the entry's hash).
        entry = {"id": f"faces_{species}", "part": "faces", "species": species, "label": f"{species} faces",
                 "format": FACES_FORMAT, "out": f"faces/{species}.bin", "heads": faces[species]}
        if species in SEX_BASES:
            entry["sexes"] = []
            for s in SEX_BASES[species]:
                sex = {"sex": s["sex"], "head": f"base_{species}_{s['sex']}", "package": s["package"],
                       "mesh": s["mesh"], "uv_map": s["uv_map"], "inside": s["inside"], "lid": s["lid"]}
                if "fit" in s:
                    sex["fit"] = s["fit"]
                if "spur" in s:
                    sex["spur"] = spur_curve(species, s["sex"], s["spur"])
                if "lid_line" in s:
                    sex["lid_line"] = s["lid_line"]
                entry["sexes"].append(sex)
        parts.append(entry)

    # Humans: ME1's own creator (chunk 6), one entry that writes both base heads with their
    # morph targets, every hair, the tables (creator/human.json), and the textures they name
    # (LexExport CreatorCommand).
    parts.append({"id": "creator_human", "part": "creator", "species": "human", "label": "human creator",
                  "package": "ME1/BIOG_2DA_CharacterCreation_X.pcc", "format": CREATOR_FORMAT,
                  "out": "creator/human.json"})

    with open("parts.json", "w", encoding="utf-8", newline="\n") as out:
        out.write('{\n "version": %d,\n "parts": [\n' % VERSION)
        out.write(",\n".join("  " + json.dumps(p) for p in parts))
        out.write("\n ]\n}\n")
    bases = sum(len(s) for s in SEX_BASES.values())
    print(f"parts.json: {len(FRAMES)} clip libraries, {len(FRAMES)} bodies, {heads} heads, {bases} other-sex base heads, "
          f"{len(faces)} faces files")


if __name__ == "__main__":
    main()
