# Writes parts.json: the curated character creator's parts (plan: curated-character-creator.md).
#
#   - clips: one clip library per skeleton frame, the skeleton and clips only (mesh --clips-only),
#     baked on that frame's default-armor body with the clips its whole-NPC model in
#     characters.json plays
#   - body: one default-armor body per frame, with no head (ME1's Devlon Explorer, resolved per
#     wearer through ME1's Items_ItemEffectLevels; ME1 has no salarian rows, so salarians wear
#     ME1's own SAL_ARM_LGTa, and krogan have no light rows, so they wear Explorer's medium)
#   - body (armor): every armor look ME Zero's items draw (armor_looks.json, written by
#     armor_looks.py from the armor audit; inventory chunk 4): a painted look one body each, a
#     tinted family one body per stripe mask with --tints (the game bakes each look's colors onto
#     it, CharacterTint), its textures shared in textures/; all at ARMOR_TEXTURE
#   - body (casual): the civilian outfits worn with the armor slot empty (CASUAL), three a frame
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
#   - suit: a quarian's whole look, one environment suit per sex (and pattern), every unnamed
#     quarian's mesh in LE1-3 (SUITS; plan: quarian-creator.md), with --tints so the game recolors
#     its four tint regions, and the visor exported for the game's live visor shader
#     (TextureCache.VisorExtras, "me_visor"). Quarians have no head part: the suit is the body
#
# Frames: hmm (human men), hmf (human women and asari: asari wear HMF bodies), tur, sal, kro,
# tuf (female turians: LE3's Nyreen, the only female turian in the trilogy, from the Omega DLC),
# qrm and qrf (quarian men and women: each sex's suit, no body part of its own).
# Every head and body of a frame shares its bind pose (Neck and Head within 2 mm, no rotation
# difference, across LE1-3; checked 2026-11-28), so any head goes on any body of its frame.
#
# Run after a harvest (needs the gitignored Manifests/heads.values.json); reads and writes
# Manifests/ from any folder:
#   python Scripts/make_parts.py
import json
import os

# Bumped when the faces command's output changes (FacesCommand.FileVersion is the file layout's
# version; 3: her variant and UV map gone, her fit file only, 2026-12-06), so it extracts again.
FACES_FORMAT = 3
# Bumped when the human creator's export changes (2: hair keeps its opacity), so it extracts again.
CREATOR_FORMAT = 2
# Bumped when the clip libraries' export changes (2: each in-place clip's removed root travel on the
# Armature's extras, root_travel, for cover maneuvers), so only they extract again.
CLIPS_FORMAT = 2

# LE3's Omega DLC package with Nyreen's head, armor, and clips (paths ME3/<DLC>/<file>).
NYREEN = "ME3/DLC_EXP_Pack002/BioH_Nyreen_00.pcc"
# LE3's Rannoch lab (Priority: Rannoch's Geth Server), where unnamed quarian scientists and
# marines stand: both suit meshes and their instances.
GTHLEG_LAB = "ME3/BioD_GthLeg_400Lab.pcc"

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
    # Quarians: each sex's suit mesh (every unnamed quarian wears one of the two), baked with the
    # clips their whole-NPC models play (both sexes walk and run with HMF clips; their skeletons'
    # rests differ, so each gets its own library). No body part: the suit is the body (SUITS).
    "qrm": {"package": GTHLEG_LAB, "mesh": "BIOG_QRN_ARM_MED_R.MEDa.QRN_FAC_ARM_MEDa_MDL",
            "clips_from": "quarian_flotilla_a", "body": False},
    "qrf": {"package": GTHLEG_LAB, "mesh": "BIOG_QRN_ARM_LGT_R.LGTa.QRN_FAC_ARM_LGTa_MDL",
            "clips_from": "quarian_flotilla_c", "body": False},
}
# Quarian suits (plan: quarian-creator.md), each an unnamed wearer's mesh with its own suit and
# visor instances (their colors are the creator's starting values). The male suit's textures are
# the same in LE2 and LE3 (mean difference 0.02 / 255), so it comes from LE3, whose are twice the
# size; the female's were redrawn for LE3 under the same names (bold stripes, other tinted parts),
# so she picks a pattern: LE2's (an audience member at Tali's trial, at the N7 memorial outro) or
# LE3's (a Rannoch lab scientist). Capped at 2048 px like the bodies' bakes; the raw textures the
# recoloring reads are shared in textures/ (from suits/, SUIT_SHARED_TEXTURES).
# The eyes of the face inside the helmet glow at QRN_ARM_ALL_Emis_Colour_Vector x the "None" scalar:
# every female suit (4.86, 4.86, 8.86) x 3, every male one (1, 1, 1) x 1, which never shows through
# the visor. The male takes the female's (our pick, 2026-12-08), so both sexes' eyes read
# through the game's 98% visor.
FEMALE_EYE_GLOW = ["QRN_ARM_ALL_Emis_Colour_Vector=4.859174,4.859174,8.859174", "None=3"]
SUITS = [
    {"id": "suit_qrm", "frame": "qrm", "sex": "male", "package": GTHLEG_LAB,
     "mesh": "BIOG_QRN_ARM_MED_R.MEDa.QRN_FAC_ARM_MEDa_MDL",
     "mats": ["TheWorld.PersistentLevel.SFXStuntActor_11.BodySMC.MaterialInstanceConstant_13921",
              "TheWorld.PersistentLevel.SFXStuntActor_11.BodySMC.MaterialInstanceConstant_13922"],
     "params": FEMALE_EYE_GLOW, "note": "LE3 gthleg_marine_1"},
    {"id": "suit_qrf_me2", "frame": "qrf", "sex": "female", "pattern": "me2", "package": "ME2/BioD_N7Mmnt2.pcc",
     "mesh": "BIOG_QRN_ARM_LGT_R.LGTa.QRN_FAC_ARM_LGTa_MDL",
     "mats": ["TheWorld.PersistentLevel.BioPawn_3.BioMaterialInstanceConstant_1040",
              "TheWorld.PersistentLevel.BioPawn_3.BioMaterialInstanceConstant_1041"],
     "note": "LE2 npca_Hawk2"},
    {"id": "suit_qrf_me3", "frame": "qrf", "sex": "female", "pattern": "me3", "package": GTHLEG_LAB,
     "mesh": "BIOG_QRN_ARM_LGT_R.LGTa.QRN_FAC_ARM_LGTa_MDL",
     "mats": ["TheWorld.PersistentLevel.SFXStuntActor_1.BodySMC.MaterialInstanceConstant_13923",
              "TheWorld.PersistentLevel.SFXStuntActor_1.BodySMC.MaterialInstanceConstant_13924"],
     "note": "LE3 gthleg_scientist_4"},
]
SUIT_TEXTURE = "2048"
# Armor bodies (armor_looks.json): capped at 1024 px (picked 2026-12-09: about 4.5 MB a
# look, 12.7 uncapped), the tinted ones' raw textures shared in textures/ like the suits'.
ARMOR_TEXTURE = "1024"
ARMOR_SHARED_TEXTURES = "../textures"
SUIT_SHARED_TEXTURES = "../textures"
# Casual clothes, worn with the armor slot empty (inventory chunk 5b, 2026-12-10): three civilian
# outfits per frame from the games' unnamed NPCs (LexExport clothes survey; no named characters'
# outfits, no war-era ME3 clothes), the player's pick saved in the look ("casual"). Each body is
# body_<frame>_casual_<key>; the first is a new character's. Female turians wear the male turian
# ones (her skeleton is his) and Nyreen's hooded civilian outfit, NYRb, of her own. "sexes" limits
# one to those sexes (a hood shaped for the male head). Capped like the armor bodies.
CASUAL = {
    "hmm": [
        {"key": "me1_cthb", "label": "Jumpsuit", "package": "ME1/BIOG_HMM_ARM_CTH_R.pcc",
         "mesh": "CTHb.HMM_ARM_CTHb_MDL", "mat": "CTHb.HMM_ARM_CTHb_MAT_4a"},
        {"key": "me1_cthc", "label": "Tan Suit", "package": "ME1/BIOG_HMM_ARM_CTH_R.pcc",
         "mesh": "CTHc.HMM_ARM_CTHc_MDL", "mat": "CTHc.HMM_ARM_CTHc_MAT_3a"},
        {"key": "me2_cthc", "label": "Formal Coat", "package": "ME2/BIOG_HMM_ARM_CTH_R.pcc",
         "mesh": "CTHc.HMM_ARM_CTHc_MDL"},
    ],
    "hmf": [
        {"key": "me1_cthb", "label": "Jumpsuit", "package": "ME1/BIOG_HMF_ARM_CTH_R.pcc",
         "mesh": "CTHb.HMF_ARM_CTHb_MDL", "mat": "CTHb.HMF_ARM_CTHb_MAT_1a"},
        {"key": "me1_cthc", "label": "Red Gown", "package": "ME1/BIOG_HMF_ARM_CTH_R.pcc",
         "mesh": "CTHc.HMF_ARM_CTHc_MDL", "mat": "CTHc.HMF_ARM_CTHc_MAT_1a"},
        {"key": "me2_cthc", "label": "Dark Dress", "package": "ME2/BIOG_HMF_ARM_CTH_R.pcc",
         "mesh": "CTHc.HMF_ARM_CTHc_MDL"},
    ],
    "tur": [
        {"key": "me2_cthc", "label": "Collared Suit", "package": "ME2/BioD_CitAsL_220OpenMarket.pcc",
         "mesh": "BIOG_TUR_ARM_CTH_R.CTHc.TUR_ARM_CTHc_MDL", "mat": "BIOG_TUR_ARM_CTH_R.CTHc.TUR_ARM_CTHc_MAT_1a"},
        {"key": "me1_ctha", "label": "Hooded Coat", "package": "ME1/BIOG_TUR_ARM_CTH_R.pcc",
         "mesh": "CTHa.TUR_ARM_CTHa_MDL", "mat": "CTHa.TUR_ARM_CTHa_MAT_1a"},
        {"key": "me2_cthb", "label": "Work Cowl", "package": "ME2/BioA_OmgPrA_210ClinicMain.pcc",
         "mesh": "BIOG_TUR_ARM_CTH_R.CTHb.TUR_ARM_CTHb_MDL"},
    ],
    "tuf": [
        {"key": "nyrb", "label": "Nyreen's Hood",
         "package": "ME3/DLC_EXP_Pack002/BioD_Omg001_620Nyreen_Conv.pcc",
         "mesh": "BIOG_TUF_ARM_NYR.NYRb.TUF_ARM_NYRb_MDL", "mat": "BIOG_TUF_ARM_NYR.NYRb.TUF_ARM_NYRb_MAT_1a"},
    ],
    "kro": [
        {"key": "me2_ctha", "label": "Gold Hood", "package": "ME2/BioD_OmgHub_230DenDance.pcc",
         "mesh": "BIOG_KRO_ARM_CTH_R.CTHa.KRO_ARM_CTHa_MDL", "mat": "BIOG_KRO_ARM_CTH_R.CTHa.KRO_ARM_CTHa_MAT_1a"},
        {"key": "me1_ctha", "label": "Pale Hood", "package": "ME1/BIOG_KRO_ARM_CTH_R.pcc",
         "mesh": "CTHa.KRO_ARM_CTHa_MDL", "mat": "CTHa.KRO_ARM_CTHa_MAT_5a"},
        {"key": "me3_ctha", "label": "Dark Hood", "package": "ME3/BioD_Kro002_950epilogue.pcc",
         "mesh": "BIOG_KRO_ARM_CTH_R.CTHa.KRO_ARM_CTHa_MDL", "mat": "BIOG_KRO_ARM_CTH_R.CTHa.KRO_ARM_CTHa_MAT_5a"},
    ],
    "sal": [
        {"key": "me1_ctha", "label": "Tunic", "package": "ME1/BIOA_JUG70_04_DSG.pcc",
         "mesh": "biog_sal_arm_cth_r.CTHa.SAL_ARM_CTHa_MDL", "mat": "biog_sal_arm_cth_r.CTHa.SAL_ARM_CTHa_MAT_1a"},
        {"key": "me1_cthc", "label": "Bodysuit", "package": "ME1/BIOA_STA30_01_DSG.pcc",
         "mesh": "biog_sal_arm_cth_r.CTHc.SAL_ARM_CTHc_MDL", "mat": "biog_sal_arm_cth_r.CTHc.SAL_ARM_CTHc_MAT_1a"},
        {"key": "me2_cthe", "label": "White Coat", "package": "ME2/BioD_KroPrL_450HospMorg.pcc",
         "mesh": "BIOG_SAL_ARM_CTH_R.CTHe.SAL_ARM_CTHe_MDL", "mat": "BIOG_SAL_ARM_CTH_R.CTHe.SAL_ARM_CTHe_MAT_1a"},
    ],
}
# The other sex's base heads, by species: each a plain head mesh (no BioMorphFace) that the male
# head is fitted onto (FaceSexes.cs, FaceSexFit.cs).
SEX_BASES = {
    "turian": [{"sex": "female", "frame": "tuf", "package": NYREEN,
                "mesh": "BIOG_TUF_HED_PROMorph_R.NYR_HED.TUF_HED_NYR_MDL",
                # The male head fitted to her shape (FaceSexFile.cs), beside the faces file.
                "fit": "turian_female.bin",
                # A UV point inside each mouth-interior island (FaceSexes.cs): his in ME1's base
                # head's layout (gums, the green inner plate, the blue tongue), hers in her own
                # (inner mouth, tongue, teeth). Neither takes part in the fit.
                "inside": {"male": [[0.1142, 0.9606], [0.9759, 0.1297], [0.9382, 0.3286]],
                           "female": [[0.0763, 0.5233], [0.2678, 0.2054], [0.9855, 0.2574]]},
                # Her cheek spur (her long cheek plate and the strip under it, past the spur's root)
                # takes no part in the fit (FaceSexes.cs SpurFrame). Its centerline and reach come
                # from face_sexes.json's slider of that id (spur_curve).
                "spur": {"female": [[0.664, 0.342], [0.86, 0.55]], "slider": "spur_length"},
                # Her painted lid line's width (mm), +Y eye then -Y, per 4 degrees from up around his
                # fitted eye's axis (toward the outer corner first), for her socket skin on his lids
                # and floor (FaceSexSocket.cs, SocketFloor). Measured on her baked head texture by
                # Tools/SpurPrototypes/eye_rim/dump_floor.py (git history, b0de7a3); measure again if
                # the fit changes.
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
    return {"female": spur["female"], "curve": slider["curve"],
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
VERSION = 6  # 6: glows brighter than white keep their brightness (KHR_materials_emissive_strength); the shader analysis reads Max and Min. 2: eyelash masks read linearized (sRGB), as ME1 draws them; 3: ME2/ME3 lashes blend too; 4: the specular leaves out what the shader draws with the light off (faces' rim glow); 5: specular_tints, the values the specular was baked with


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
                      "package": f["package"], "format": CLIPS_FORMAT, "out": f"clips/{frame}.glb",
                      "args": [f["mesh"], "--clips-only"] + clips})
    for frame, f in FRAMES.items():
        if not f.get("body", True):
            continue
        armor = f.get("armor", "explorer")
        parts.append({"id": f"body_{frame}_{armor}", "part": "body", "frame": frame, "armor": armor,
                      "label": f"{frame} {armor.capitalize()} armor", "package": f["package"],
                      "out": f"bodies/{frame}_{armor}.glb", "args": [f["mesh"], "--mat", f["mat"]]})
    # Every other armor look's body (armor_looks.json; the default armor's looks use the bodies above).
    armor_bodies = json.load(open("armor_looks.json", encoding="utf-8"))["bodies"]
    for body_id, body in armor_bodies.items():
        frame = body["frame"]
        armor = body_id[len(f"body_{frame}_"):]
        args = [body["mesh"], "--mat", body["mic"], "--max-texture", ARMOR_TEXTURE]
        if body.get("tints"):
            args += ["--tints", "--shared-textures", ARMOR_SHARED_TEXTURES]
        parts.append({"id": body_id, "part": "body", "frame": frame, "armor": armor,
                      "label": f"{frame} armor {armor}", "package": body["package"],
                      "out": f"bodies/{frame}_{armor}.glb", "args": args})
    # Casual clothes (CASUAL), in pick order; the game lists a frame's by "casual" and "order".
    for frame, outfits in CASUAL.items():
        for order, c in enumerate(outfits):
            armor = f"casual_{c['key']}"
            # --tints: bare skin (hands, arms, neck) is the clothing shader's SkinTone, which the
            # game bakes in the wearer's own (CharacterTint), not the source NPC's.
            args = [c["mesh"]] + (["--mat", c["mat"]] if c.get("mat") else []) \
                + ["--max-texture", ARMOR_TEXTURE, "--tints", "--shared-textures", ARMOR_SHARED_TEXTURES]
            entry = {"id": f"body_{frame}_{armor}", "part": "body", "frame": frame, "armor": armor,
                     "casual": c["label"], "order": order, "label": f"{frame} casual {c['label']}",
                     "package": c["package"], "out": f"bodies/{frame}_{armor}.glb", "args": args}
            if c.get("sexes"):
                entry["sexes"] = c["sexes"]
            parts.append(entry)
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
                       "mesh": s["mesh"], "inside": s["inside"]}
                if "fit" in s:
                    sex["fit"] = s["fit"]
                if "spur" in s:
                    sex["spur"] = spur_curve(species, s["sex"], s["spur"])
                if "lid_line" in s:
                    sex["lid_line"] = s["lid_line"]
                entry["sexes"].append(sex)
        parts.append(entry)

    # Quarians: one suit per sex and pattern, the visor drawn live by the game.
    for suit in SUITS:
        entry = {"id": suit["id"], "part": "suit", "species": "quarian", "frame": suit["frame"], "sex": suit["sex"]}
        if "pattern" in suit:
            entry["pattern"] = suit["pattern"]
        entry.update({"label": f"quarian {suit['sex']} suit" + (f" ({suit['pattern'].upper()})" if "pattern" in suit else ""),
                      "note": suit["note"], "package": suit["package"], "out": f"suits/{suit['id']}.glb",
                      "args": [suit["mesh"], "--mat", ",".join(suit["mats"]), "--max-texture", SUIT_TEXTURE, "--tints",
                               "--shared-textures", SUIT_SHARED_TEXTURES]
                     + [arg for param in suit.get("params", []) for arg in ("--param", param)]})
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
    bodies = sum(1 for f in FRAMES.values() if f.get("body", True))
    print(f"parts.json: {len(FRAMES)} clip libraries, {bodies} default bodies, {len(armor_bodies)} armor bodies, {heads} heads, {bases} other-sex base heads, "
          f"{len(faces)} faces files, {len(SUITS)} suits")


if __name__ == "__main__":
    main()
