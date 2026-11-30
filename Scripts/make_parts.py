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
#     FacesCommand; plan: alien-face-sliders.md). Each lists its heads' packages and faces
#
# Frames: hmm (human men), hmf (human women and asari: asari wear HMF bodies), tur, sal, kro.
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
}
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
VERSION = 1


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


def main() -> None:
    os.chdir(MANIFESTS_DIR)
    characters = {e["id"]: e for e in json.load(open("characters.json", encoding="utf-8"))["characters"]}
    harvest = json.load(open("heads.json", encoding="utf-8"))
    values = json.load(open("heads.values.json", encoding="utf-8"))["heads"]
    excluded = set(harvest["exclude"])

    parts = []
    for frame, f in FRAMES.items():
        parts.append({"id": f"clips_{frame}", "part": "clips", "frame": frame, "label": f"{frame} clips",
                      "package": f["package"], "out": f"clips/{frame}.glb",
                      "args": [f["mesh"], "--clips-only"] + clip_args(characters[f["clips_from"]])})
    for frame, f in FRAMES.items():
        parts.append({"id": f"body_{frame}_explorer", "part": "body", "frame": frame, "armor": "explorer",
                      "label": f"{frame} Explorer armor", "package": f["package"],
                      "out": f"bodies/{frame}_explorer.glb", "args": [f["mesh"], "--mat", f["mat"]]})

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
        parts.append({"id": f"faces_{species}", "part": "faces", "species": species, "label": f"{species} faces",
                      "format": FACES_FORMAT, "out": f"faces/{species}.bin", "heads": faces[species]})

    # Humans: ME1's own creator (chunk 6), one entry that writes both base heads with their
    # morph targets, every hair, the tables (creator/human.json), and the textures they name
    # (LexExport CreatorCommand).
    parts.append({"id": "creator_human", "part": "creator", "species": "human", "label": "human creator",
                  "package": "ME1/BIOG_2DA_CharacterCreation_X.pcc", "out": "creator/human.json"})

    with open("parts.json", "w", encoding="utf-8", newline="\n") as out:
        out.write('{\n "version": %d,\n "parts": [\n' % VERSION)
        out.write(",\n".join("  " + json.dumps(p) for p in parts))
        out.write("\n ]\n}\n")
    print(f"parts.json: {len(FRAMES)} clip libraries, {len(FRAMES)} bodies, {heads} heads, {len(faces)} faces files")


if __name__ == "__main__":
    main()
