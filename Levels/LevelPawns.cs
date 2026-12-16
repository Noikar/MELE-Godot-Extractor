using System.Globalization;
using System.IO.Enumeration;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using SharpGLTF.Geometry;
using SharpGLTF.Geometry.VertexTypes;
using SharpGLTF.Materials;
using SharpGLTF.Memory;
using SharpGLTF.Scenes;
using Bio2DA = LegendaryExplorerCore.Unreal.Classes.Bio2DA;
using BioMorphFace = LegendaryExplorerCore.Unreal.Classes.BioMorphFace;

namespace LexExport;

// A level's ambient NPCs (BioPawns whose Tag matches the --npcs patterns, e.g. *_amb_* and
// Keeper): what they look like, where they stand, what they loop, and the cylinder that blocks
// players.
//
//   Pawns/<package>_<actor>  one empty node per pawn at its mesh's origin (its feet), whose
//                        extras ("pawn") name its model, the clip it loops ("clip"), the
//                        one-shot clips played over it now and then ("twitches"), and its
//                        collision cylinder (radius, half_height, center in the node's frame);
//                        "settle" when it stands at an action station and the game should drop
//                        its feet onto the floor below
//
// A look is the merged skeleton, the body, the head (the morph face applied to it, as ME1 does
// at load), and the hair, with the pawn's own material instances (already tinted for it:
// clothing colors, skin tone) baked from their compiled shaders at PawnTextureSize. Pawns whose
// meshes, material parameters, and overrides match share one, named by a hash of all that
// (ReadLook). Looks are baked into files of their own, looks/<hash>.glb (ExportLook, run by the
// looks manifest the level writes beside itself, <level>.looks.json: each look's package and
// actor), so a look several levels share is baked once, and the level only builds what it
// needs for its clips. In the level each look is a scene root, PawnAsset_<n> ("pawn_asset",
// "species", "look": the hash), holding the look's skeleton and a placeholder mesh (so the
// importer builds a Skeleton3D) but no model. Each clip is baked once, compactly
// (AnimationBaker's compact: rotations, plus translations only where the anim set uses them),
// onto the first of those roots that plays it, under the AnimSequence's name; the game
// retargets it to every look by bone name (see LevelPawns.gd), as ME1 shares one set of clips
// across the species on the human skeleton.
public partial class LevelBuilder
{
    // NPC textures are baked at 512 px, smaller than player characters':
    // they're seen from further away, and every look adds to first-run extraction.
    private const int PawnTextureSize = 512;

    // Part of every look's hash: bump it when an exporter change alters looks, so players'
    // games bake them again.
    // 5: hair keeps its opacity (TextureCache.DepthPassTranslucency).
    // 6: eyelash masks read linearized (sRGB), as ME1 draws them.
    // 7: the specular leaves out what the shader draws with the light off (the faces' rim glow).
    // 8: glows brighter than white keep their brightness (ShaderBaker, KHR_materials_emissive_strength).
    private const int LookVersion = 8;

    private readonly List<string> _pawnPatterns = new();
    private NodeBuilder _pawnsNode;
    // Pawn looks by appearance key -> asset name.
    private readonly Dictionary<string, PawnAsset> _pawnAssets = new();
    // The looks manifest's entries for the level's looks, in order: id (the hash), label,
    // package, actor (its full path and index).
    private readonly JsonArray _looks = new();
    private int _pawns, _pawnsAtStations, _pawnsRevealed, _pawnsUnposed;

    private sealed class PawnAsset
    {
        public string Name;
        public MergedSkeleton Skeleton;
        public NodeBuilder[] Joints;
        public JsonObject Extras;
    }

    // Comma-separated Tag patterns (wildcards allowed) of the pawns to export.
    public void AddPawnPatterns(string patterns)
    {
        _pawnPatterns.AddRange(patterns.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        _pawnsNode ??= _root.CreateNode("Pawns");
    }

    private bool WantsPawn(string tag) =>
        tag != null && _pawnPatterns.Any(p => FileSystemName.MatchesSimpleExpression(p, tag, ignoreCase: true));

    // Returns false when the pawn isn't one of ours, so AddActor counts it as skipped.
    private bool TryAddPawn(IMEPackage pcc, ExportEntry actor)
    {
        string tag = InheritedProp<NameProperty>(actor, "Tag")?.Value.Instanced;
        if (_pawnsNode == null || !WantsPawn(tag))
            return false;
        ExportEntry type = ActorType(pcc, actor);
        PawnPlan plan = PlanFor(pcc, actor, type);
        bool hidden = InheritedProp<BoolProperty>(actor, "bHidden")?.Value == true;
        if (!(plan.Shown ?? !hidden))
        {
            _skipped["BioPawn (hidden)"] = _skipped.GetValueOrDefault("BioPawn (hidden)") + 1;
            return true;
        }
        if (hidden)
            _pawnsRevealed++;

        if (!pcc.TryGetUExport(InheritedProp<ObjectProperty>(actor, "Mesh")?.Value ?? 0, out ExportEntry body))
        {
            _skipped["BioPawn (no mesh)"] = _skipped.GetValueOrDefault("BioPawn (no mesh)") + 1;
            return true;
        }
        PropertyCollection actorProps = actor.GetProperties();
        PawnAsset asset = PawnModel(pcc, actor, body, type);
        if (asset == null)
            return true;

        string packageName = Path.GetFileNameWithoutExtension(pcc.FilePath);
        Matrix4x4 actorToWorld = UnrealTransform.ActorToWorld(actorProps);
        Matrix4x4 meshToActor = UnrealTransform.ComponentToActor(InheritedProps(body));
        Matrix4x4.Invert(meshToActor, out Matrix4x4 actorToMesh);
        // A pawn taking up an action station stands at the station's spot, facing its way (ME1
        // walks or teleports it there at load, and its physics settles it onto the floor). The
        // stations aren't at one height (standing ones are at the pawn's middle, sitting ones
        // at its feet), so its feet go at the station and the game drops them onto the floor
        // below ("settle").
        Matrix4x4 meshToWorld = meshToActor * actorToWorld;
        bool settle = plan.Station != null;
        if (settle)
        {
            Matrix4x4 meshTurn = meshToActor with { M41 = 0, M42 = 0, M43 = 0 };
            meshToWorld = meshTurn * UnrealTransform.WithoutScale(UnrealTransform.ActorToWorld(plan.Station.GetProperties()));
            _pawnsAtStations++;
        }

        JsonObject pawn = new JsonObject
        {
            ["asset"] = asset.Name,
            ["tag"] = tag,
            ["package"] = packageName,
        };
        if (settle)
            pawn["settle"] = true;
        AddActorLighting(pcc, actor, body, pawn, "m_pLightEnvComponent");
        // The cylinder that blocks the player, centered on the actor's origin (UE3 pawns stand
        // at their cylinder's middle; the mesh hangs below it).
        if (pcc.TryGetUExport(InheritedProp<ObjectProperty>(actor, "CylinderComponent")?.Value ?? 0, out ExportEntry cylinder))
        {
            float radius = InheritedProp<FloatProperty>(cylinder, "CollisionRadius")?.Value ?? 34f;
            float height = InheritedProp<FloatProperty>(cylinder, "CollisionHeight")?.Value ?? 78f;
            Vector3 center = UnrealSpace.Position(Vector3.Transform(Vector3.Zero, actorToMesh));
            pawn["collision"] = new JsonObject
            {
                ["radius"] = radius * UnrealSpace.UnitsToMeters,
                ["half_height"] = height * UnrealSpace.UnitsToMeters,
                ["center"] = new JsonArray(center.X, center.Y, center.Z),
            };
        }

        // Its looping pose, and the one-shot twitches played over it now and then.
        string species = asset.Extras["species"]?.GetValue<string>();
        if (plan.Pose.Set != null && BakeClip(asset, plan.Pose.Set, plan.Pose.Anim, species) is string pose)
            pawn["clip"] = pose;
        else
            _pawnsUnposed++;
        JsonArray twitches = new JsonArray();
        foreach ((string set, string anim) in plan.Twitches)
        {
            if (BakeClip(asset, set, anim, species) is string twitch)
                twitches.Add(twitch);
        }
        if (twitches.Count > 0)
            pawn["twitches"] = twitches;
        // A walker's route, its stops, and its walk.
        if (WalkFor(pcc, actor, type, asset, species, actorToMesh) is JsonObject walk)
            pawn["walk"] = walk;

        NodeBuilder node = new NodeBuilder($"{packageName}_{actor.ObjectName.Instanced}", new JsonObject { ["pawn"] = pawn });
        _pawnsNode.AddNode(node);
        node.LocalMatrix = UnrealTransform.ToGltf(meshToWorld);
        _pawns++;
        return true;
    }

    // The pawn's actor type (its behavior's m_oActorType), which holds its morph face, appearance,
    // and material overrides; null when it has none.
    private static ExportEntry ActorType(IMEPackage pcc, ExportEntry actor)
    {
        ExportEntry type = null;
        if (pcc.TryGetUExport(InheritedProp<ObjectProperty>(actor, "m_oBehavior")?.Value ?? 0, out ExportEntry behavior))
            pcc.TryGetUExport(InheritedProp<ObjectProperty>(behavior, "m_oActorType")?.Value ?? 0, out type);
        return type;
    }

    // An export's properties with the ones it leaves to its archetypes filled in (a prefab
    // member's mesh offset lives on its archetype).
    private static PropertyCollection InheritedProps(ExportEntry export)
    {
        PropertyCollection props = export.GetProperties();
        for (ExportEntry e = export.Archetype as ExportEntry; e != null; e = e.Archetype as ExportEntry)
        {
            foreach (Property inherited in e.GetProperties())
            {
                if (!props.Any(p => p.Name == inherited.Name))
                    props.Add(inherited);
            }
        }
        return props;
    }

    // A look's parts, read the same way by the level (for its hash and skeleton) and by
    // ExportLook (to bake it).
    private sealed class Look
    {
        public List<(string Name, SkeletalMesh Mesh)> Parts = new();
        public ExportEntry MorphExport, FaceOverride, TypeOverride;
        public BioMorphFace Morph;
        public bool Morphed;
        public string Species;
        // Everything that decides what it looks like, hashed into its name.
        public string Key;

        public string Hash => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Key)))[..16].ToLowerInvariant();

        public string Describe(ExportEntry actor) => $"{actor.ObjectName.Instanced}, {string.Join(" + ", Parts.Select(p => p.Name))}"
            + (Morphed ? $", face {MorphExport.ObjectName.Instanced}" : Morph != null ? ", face not applied (no base head)" : "");
    }

    // The pawn's look: its body component, its head (morphed by its actor type's face), its
    // other mesh components, and its hair, each with the component's own material instances.
    // Null when none of its components has a mesh.
    private static Look ReadLook(IMEPackage pcc, ExportEntry actor, ExportEntry body, ExportEntry type)
    {
        List<ExportEntry> components = new List<ExportEntry> { body };
        if (pcc.TryGetUExport(InheritedProp<ObjectProperty>(actor, "m_oHeadMesh")?.Value ?? 0, out ExportEntry headComponent))
            components.Add(headComponent);
        foreach (ObjectProperty extra in InheritedProp<ArrayProperty<ObjectProperty>>(actor, "m_aoMeshes") ?? Enumerable.Empty<ObjectProperty>())
        {
            if (pcc.TryGetUExport(extra.Value, out ExportEntry component) && !components.Any(c => c.UIndex == component.UIndex))
                components.Add(component);
        }

        // The actor type's morph face reshapes the base head the component draws, and brings
        // the hair; its material overrides (and the type's) are what tinted the pawn's instances.
        Look look = new Look();
        if (type != null && pcc.TryGetUExport(type.GetProperties().GetProp<ObjectProperty>("m_oMorphFace")?.Value ?? 0, out ExportEntry morphExport))
        {
            look.MorphExport = morphExport;
            look.Morph = new BioMorphFace(morphExport);
            if (pcc.TryGetUExport(morphExport.GetProperties().GetProp<ObjectProperty>("m_oMaterialOverrides")?.Value ?? 0, out ExportEntry faceOverride))
                look.FaceOverride = faceOverride;
        }
        if (type != null && pcc.TryGetUExport(type.GetProperties().GetProp<ObjectProperty>("m_oMaterialOverrides")?.Value ?? 0, out ExportEntry typeOverride))
            look.TypeOverride = typeOverride;

        StringBuilder key = new StringBuilder($"look {LookVersion} at {PawnTextureSize}|");
        key.Append(look.MorphExport?.InstancedFullPath ?? "-");
        foreach (ExportEntry component in components)
        {
            if (!pcc.TryGetUExport(InheritedProp<ObjectProperty>(component, "SkeletalMesh")?.Value ?? 0, out ExportEntry meshExport))
                continue;
            SkeletalMesh mesh;
            // The head component may hold only a blank stand-in (HMF_Blank_World_LOD0) that the
            // morph face's head replaces at load.
            if (look.Morph != null && !look.Morphed && (component == headComponent || look.Morph.m_oBaseHead?.InstancedFullPath == meshExport.InstancedFullPath))
            {
                mesh = MorphFace.Apply(look.Morph);
                look.Morphed = true;
            }
            else
                mesh = ObjectBinary.From<SkeletalMesh>(meshExport);
            // The component's own instances replace the mesh's materials slot by slot.
            ArrayProperty<ObjectProperty> overrides = InheritedProp<ArrayProperty<ObjectProperty>>(component, "Materials");
            for (int s = 0; s < (overrides?.Count ?? 0) && s < mesh.Materials.Length; s++)
            {
                if (overrides[s].Value != 0)
                    mesh.Materials[s] = overrides[s].Value;
            }
            look.Parts.Add((meshExport.ObjectName.Instanced, mesh));
            key.Append('|').Append(meshExport.InstancedFullPath);
            foreach (int material in mesh.Materials)
                key.Append(';').Append(MaterialSignature(pcc, material));
        }
        if (look.Parts.Count == 0)
            return null;
        // The morph face's hair, unless the pawn wears hair of its own (m_oHairMesh).
        if (look.Morph?.HairMesh != null && InheritedProp<ObjectProperty>(actor, "m_oHairMesh") is not ObjectProperty { Value: not 0 })
        {
            look.Parts.Add((look.Morph.m_oHairMesh.ObjectName.Instanced, look.Morph.HairMesh));
            key.Append("|hair:").Append(look.Morph.m_oHairMesh.InstancedFullPath);
        }
        // Every part with face bones (a pawn's own hair too) takes the morph's, so the merged
        // skeleton holds them whichever part comes first.
        if (look.Morph != null)
        {
            foreach ((string _, SkeletalMesh mesh) in look.Parts)
                MorphFace.ApplyBoneOffsets(mesh, look.Morph.BoneOffsets);
        }
        // The overrides tint the bake too (the face's rides on its path).
        key.Append("|type:").Append(look.TypeOverride != null ? OverrideSignature(pcc, look.TypeOverride) : "-");
        look.Species = SpeciesOf(look.Parts[0].Name);
        look.Key = key.ToString();
        return look;
    }

    // A BioMaterialOverride's texture and color overrides, for a look's key.
    private static string OverrideSignature(IMEPackage pcc, ExportEntry materialOverride)
    {
        StringBuilder text = new StringBuilder();
        PropertyCollection props = materialOverride.GetProperties();
        foreach (string list in new[] { "m_aTextureOverrides", "m_aColorOverrides" })
        {
            foreach (StructProperty entry in props.GetProp<ArrayProperty<StructProperty>>(list) ?? Enumerable.Empty<StructProperty>())
                text.Append('{').Append(PropertyText(pcc, entry)).Append('}');
        }
        return text.ToString();
    }

    // The level's side of a pawn's look: once per distinct look, a PawnAsset_<n> scene root with
    // its skeleton, which its clips are baked onto, and an entry in the looks manifest.
    private PawnAsset PawnModel(IMEPackage pcc, ExportEntry actor, ExportEntry body, ExportEntry type)
    {
        Look look = ReadLook(pcc, actor, body, type);
        if (look == null)
            return null;
        string hash = look.Hash;
        if (_pawnAssets.TryGetValue(hash, out PawnAsset existing))
            return existing;

        string name = $"PawnAsset_{_pawnAssets.Count}";
        MergedSkeleton skeleton = new MergedSkeleton();
        foreach ((string _, SkeletalMesh mesh) in look.Parts)
            skeleton.Add(mesh.RefSkeleton);
        NodeBuilder[] joints = skeleton.BuildNodes(out NodeBuilder armature);
        JsonObject extras = new JsonObject { ["pawn_asset"] = name, ["species"] = look.Species, ["look"] = hash };
        NodeBuilder assetNode = new NodeBuilder(name, extras);
        assetNode.AddNode(armature);
        _scene.AddNode(assetNode);
        _scene.AddSkinnedMesh(SkeletonPlaceholder(name), Matrix4x4.Identity, joints);

        _looks.Add(new JsonObject
        {
            ["id"] = hash,
            ["label"] = $"{look.Species} ({actor.ObjectName.Instanced})",
            ["package"] = Program.GameRelative(pcc.FilePath),
            ["actor"] = actor.InstancedFullPath,
            ["uindex"] = actor.UIndex,
        });
        PawnAsset asset = new PawnAsset { Name = name, Skeleton = skeleton, Joints = joints, Extras = extras };
        _pawnAssets[hash] = asset;
        Console.WriteLine($"  pawn look {name} = {hash} ({look.Describe(actor)}): {skeleton.Bones.Count} bones.");
        return asset;
    }

    // One 1 mm triangle skinned to the root bone: a skin needs a mesh, and without one the
    // importer builds the joints as plain nodes instead of a Skeleton3D. (SharpGLTF drops
    // degenerate triangles, so it can't be a point.)
    internal static IMeshBuilder<MaterialBuilder> SkeletonPlaceholder(string name)
    {
        MeshBuilder<VertexPosition, VertexEmpty, VertexJoints4> mesh = new MeshBuilder<VertexPosition, VertexEmpty, VertexJoints4>($"{name}_Skeleton");
        VertexBuilder<VertexPosition, VertexEmpty, VertexJoints4> Corner(float x, float z) =>
            new(new VertexPosition(x, 0f, z), new VertexEmpty(), new VertexJoints4((0, 1f)));
        mesh.UsePrimitive(new MaterialBuilder($"{name}_Skeleton").WithUnlitShader())
            .AddTriangle(Corner(0f, 0f), Corner(0.001f, 0f), Corner(0f, 0.001f));
        return mesh;
    }

    // Writes the level's looks manifest beside its .glb: <level>.looks.json.
    private void WriteLooks(string outPath)
    {
        if (_looks.Count == 0)
            return;
        JsonObject manifest = new JsonObject
        {
            ["version"] = LookVersion,
            ["level"] = Path.GetFileNameWithoutExtension(outPath),
            ["looks"] = _looks,
        };
        string path = Path.ChangeExtension(outPath, ".looks.json");
        OutputFiles.Update(path, _ => manifest.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Looks: {_looks.Count} in {Path.GetFileName(path)}.");
    }

    // Bakes one look (a looks manifest entry) into its own .glb: a "PawnAsset" scene root
    // ("pawn_asset", "species", "look") with the skeleton and the skinned meshes, the same layout
    // as the level's PawnAsset_<n> roots. Throws when the look isn't the one the level named (the
    // exporter changed between the two).
    public static void ExportLook(string package, string actorPath, int uIndex, string id, string outPath)
    {
        using IMEPackage pcc = MEPackageHandler.OpenMEPackage(Program.ResolvePackage(package));
        if (!pcc.TryGetUExport(uIndex, out ExportEntry actor) || actor.InstancedFullPath != actorPath)
            actor = pcc.FindExport(actorPath) ?? throw new InvalidDataException($"{actorPath} isn't in {package}");
        if (!pcc.TryGetUExport(InheritedProp<ObjectProperty>(actor, "Mesh")?.Value ?? 0, out ExportEntry body))
            throw new InvalidDataException($"{actorPath} has no mesh");
        Look look = ReadLook(pcc, actor, body, ActorType(pcc, actor)) ?? throw new InvalidDataException($"{actorPath} has no mesh parts");
        if (look.Hash != id)
            throw new InvalidDataException($"{actorPath} is look {look.Hash} now, not {id}: export the level again");

        const string name = "PawnAsset";
        MergedSkeleton skeleton = new MergedSkeleton();
        foreach ((string _, SkeletalMesh mesh) in look.Parts)
            skeleton.Add(mesh.RefSkeleton);
        NodeBuilder[] joints = skeleton.BuildNodes(out NodeBuilder armature);
        NodeBuilder assetNode = new NodeBuilder(name, new JsonObject { ["pawn_asset"] = name, ["species"] = look.Species, ["look"] = id });
        assetNode.AddNode(armature);
        SceneBuilder scene = new SceneBuilder();
        scene.AddNode(assetNode);

        // VI holograms (Avina) draw with their translated shader; the textures it samples go
        // under the PawnAsset root, as a level carries its own (LevelPawns.gd puts them on).
        Dictionary<string, MemoryImage?> carried = new(StringComparer.OrdinalIgnoreCase);
        TextureCache textures = new TextureCache(pcc, [])
        {
            BakeShaders = true,
            ResolveImports = true,
            MaxTextureSize = PawnTextureSize,
            TranslateAdditive = true,
            VertexFactory = "FGPUSkinVertexFactory",
            CarriedTextures = carried,
        };
        if (look.FaceOverride != null)
            textures.AddOverrides(look.FaceOverride);
        if (look.TypeOverride != null)
            textures.AddOverrides(look.TypeOverride, keepSkinTone: true);
        foreach ((string partName, SkeletalMesh mesh) in look.Parts)
            scene.AddSkinnedMesh(MeshCommand.BuildMesh($"{name}_{partName}", mesh, skeleton, textures), Matrix4x4.Identity, joints);
        if (carried.Values.Any(image => image.HasValue))
            AddMaterialTextures(scene, assetNode, carried);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        SharpGLTF.Schema2.ModelRoot model = scene.ToGltf2(Program.GltfSettings);
        string dds = DdsTextures.Convert(model);
        OutputFiles.Write(outPath, temporary => model.SaveGLB(temporary, Program.GlbSettings));
        Console.WriteLine($"Wrote {outPath} ({look.Describe(actor)}; {skeleton.Bones.Count} bones; {dds}).");
        ShaderAnalysis.Forget(pcc);
    }

    // What a material draws as: its parent chain and every parameter value, so two pawns'
    // separately cooked instances with the same tints count as one look.
    private static string MaterialSignature(IMEPackage pcc, int material)
    {
        IEntry entry = material != 0 ? pcc.GetEntry(material) : null;
        if (entry is not ExportEntry export || export.ClassName is "Material")
            return entry?.InstancedFullPath ?? "-";
        StringBuilder text = new StringBuilder();
        PropertyCollection props = export.GetProperties();
        text.Append(MaterialSignature(pcc, props.GetProp<ObjectProperty>("Parent")?.Value ?? 0));
        foreach (string list in new[] { "VectorParameterValues", "ScalarParameterValues", "TextureParameterValues" })
        {
            foreach (StructProperty parameter in props.GetProp<ArrayProperty<StructProperty>>(list) ?? Enumerable.Empty<StructProperty>())
            {
                text.Append('{');
                foreach (Property p in parameter.Properties)
                {
                    if (p.Name.Instanced == "ExpressionGUID")
                        continue;
                    text.Append(p.Name.Instanced).Append('=').Append(PropertyText(pcc, p)).Append(',');
                }
                text.Append('}');
            }
        }
        return text.ToString();
    }

    private static string PropertyText(IMEPackage pcc, Property p) => p switch
    {
        ObjectProperty o => pcc.GetEntry(o.Value)?.InstancedFullPath ?? "-",
        NameProperty n => n.Value.Instanced,
        FloatProperty f => f.Value.ToString("R"),
        StructProperty s => string.Join(",", s.Properties.Select(c => PropertyText(pcc, c))),
        _ => p.ToString(),
    };

    // The species a body mesh belongs to, from ME1's mesh prefixes (HMM_ARM_CTHb_MDL: human male).
    private static string SpeciesOf(string meshName)
    {
        string upper = meshName.ToUpperInvariant();
        // Ambient creatures carry the species second or third: AMB_KEE_NKDa_MDL, NCA_FAC_VOL_NKDa_MDL.
        if (upper.Contains("_KEE_"))
            return "keeper";
        if (upper.Contains("_VOL_"))
            return "volus";
        string prefix = upper.Split('_')[0];
        return prefix switch
        {
            "HMM" => "human_male",
            "HMF" => "human_female",
            "ASA" => "asari",
            "TUR" => "turian",
            "SAL" => "salarian",
            "KRO" => "krogan",
            "QRN" => "quarian",
            "KEE" => "keeper",
            _ => prefix.ToLowerInvariant(),
        };
    }

    // ---------------------------------------------------------------
    // ANIMATION (how ME1 drives ambient pawns, resolved statically from the level's Kismet)
    // ---------------------------------------------------------------
    //
    // Every ambient idle is a BioSeqAct_ActionStation whose [Pawn] link holds the pawn: its
    // m_EntranceTransition's nmPoseSet/nmPoseAnim is the looping pose, and its [PathNode] link,
    // when set, is the BioWp_ActionStation it takes up (a chair, a desk, a railing), placed in
    // world space; ME1 walks or teleports the pawn there at load. Twitches are SeqAct_Interp
    // matinees whose BioEvtSysTrackGesture (sActorTag names the matinee's link holding the pawn)
    // plays one gesture; the station fires them now and then. A pawn with no station stands at
    // its own place in its appearance's default pose (Bio_Appr_Character m_pCookedDefGestPoseSet
    // and m_nmDefaultGesturesPoseAnim). Clip <Set>/<Anim> is the AnimSequence <Set>_<Anim>, cooked
    // into the level or else into BIOC_Materials (ME1's always-loaded shared package).
    //
    // Links resolve through SeqVar_Object (ObjValue), SeqVar_External (the enclosing sequence's,
    // or its SequenceReference's, link of that label), and SeqVar_Named/ScopedNamed (variables of
    // that VarName). bHidden pawns that Kismet shows (BioSeqAct_ModifyPropertyPawn [Active] = true)
    // straight from a BioSeqAct_PMCheckState's False output are shown, and shown ones it hides that
    // way are hidden: a new game's plot flags are false. (The Chora's Den bartenders are such a
    // pair.)

    private const string SharedAnimationPackage = "ME1/BIOC_Materials.pcc";

    private sealed class PawnPlan
    {
        public (string Set, string Anim) Pose;
        public ExportEntry Station;               // its BioWp_ActionStation, when it takes one up
        public List<(string Set, string Anim)> Twitches = new();
        public bool? Shown;                       // Kismet's say at load, when it has one
    }

    private sealed class Kismet
    {
        public string Package;
        public List<(ExportEntry Op, string Link, HashSet<int> Objects)> Bindings = new();
        public Dictionary<int, List<(ExportEntry From, string Link)>> Incoming = new();
    }

    private Kismet _kismet;
    private IMEPackage _sharedAnimations;
    private readonly Dictionary<string, ExportEntry> _levelAnimations = new(StringComparer.OrdinalIgnoreCase);

    private Kismet KismetOf(IMEPackage pcc)
    {
        if (_kismet?.Package == pcc.FilePath)
            return _kismet;
        _kismet = new Kismet { Package = pcc.FilePath };
        _levelAnimations.Clear();
        foreach (ExportEntry e in pcc.Exports.Where(e => e.ClassName == "AnimSequence"))
            _levelAnimations.TryAdd(e.ObjectName.Instanced, e);

        List<ExportEntry> ops = pcc.Exports.Where(e => (e.ClassName.StartsWith("Seq") || e.ClassName.StartsWith("BioSeq"))
            && !e.ClassName.StartsWith("SeqVar")).ToList();
        Dictionary<string, List<ExportEntry>> named = new Dictionary<string, List<ExportEntry>>(StringComparer.OrdinalIgnoreCase);
        foreach (ExportEntry v in pcc.Exports.Where(e => e.ClassName.StartsWith("SeqVar") && e.ClassName is not ("SeqVar_Named" or "SeqVar_ScopedNamed")))
        {
            string name = v.GetProperties().GetProp<NameProperty>("VarName")?.Value.Instanced;
            if (!string.IsNullOrEmpty(name) && name != "None")
            {
                if (!named.TryGetValue(name, out List<ExportEntry> list))
                    named[name] = list = new();
                list.Add(v);
            }
        }

        HashSet<int> Resolve(ExportEntry v, HashSet<int> seen)
        {
            HashSet<int> result = new HashSet<int>();
            if (!seen.Add(v.UIndex))
                return result;
            PropertyCollection p = v.GetProperties();
            switch (v.ClassName)
            {
                case "SeqVar_Object" or "SeqVar_ObjectVolume" or "SeqVar_Union":
                    if (p.GetProp<ObjectProperty>("ObjValue")?.Value is int value and not 0)
                        result.Add(value);
                    break;
                case "SeqVar_ObjectList":
                    foreach (ObjectProperty o in p.GetProp<ArrayProperty<ObjectProperty>>("ObjList") ?? Enumerable.Empty<ObjectProperty>())
                        result.Add(o.Value);
                    break;
                case "SeqVar_External":
                {
                    string label = p.GetProp<StrProperty>("VariableLabel")?.Value;
                    ExportEntry sequence = v.Parent as ExportEntry;
                    ExportEntry linker = sequence?.Parent is ExportEntry reference && reference.ClassName == "SequenceReference" ? reference : sequence;
                    foreach (ExportEntry owner in new[] { linker, sequence }.Where(o => o != null).Distinct())
                    {
                        foreach ((string link, List<ExportEntry> vars) in VariableLinks(pcc, owner))
                        {
                            if (string.Equals(link, label, StringComparison.OrdinalIgnoreCase))
                                foreach (ExportEntry x in vars)
                                    result.UnionWith(Resolve(x, seen));
                        }
                    }
                    break;
                }
                case "SeqVar_Named" or "SeqVar_ScopedNamed":
                {
                    string find = p.GetProp<NameProperty>("FindVarName")?.Value.Instanced;
                    if (find != null && named.TryGetValue(find, out List<ExportEntry> list))
                        foreach (ExportEntry x in list)
                            result.UnionWith(Resolve(x, seen));
                    break;
                }
                default:
                    result.Add(v.UIndex);    // InterpData, SeqVar_Bool, ...: the variable itself
                    break;
            }
            return result;
        }

        foreach (ExportEntry op in ops)
        {
            foreach ((string link, List<ExportEntry> vars) in VariableLinks(pcc, op))
            {
                HashSet<int> objects = new HashSet<int>();
                foreach (ExportEntry v in vars)
                    objects.UnionWith(Resolve(v, new HashSet<int>()));
                _kismet.Bindings.Add((op, link, objects));
            }
            foreach (StructProperty output in op.GetProperties().GetProp<ArrayProperty<StructProperty>>("OutputLinks") ?? Enumerable.Empty<StructProperty>())
            {
                foreach (StructProperty target in output.GetProp<ArrayProperty<StructProperty>>("Links") ?? Enumerable.Empty<StructProperty>())
                {
                    int to = target.GetProp<ObjectProperty>("LinkedOp")?.Value ?? 0;
                    if (to <= 0)
                        continue;
                    if (!_kismet.Incoming.TryGetValue(to, out List<(ExportEntry From, string Link)> from))
                        _kismet.Incoming[to] = from = new();
                    from.Add((op, output.GetProp<StrProperty>("LinkDesc")?.Value));
                }
            }
        }
        return _kismet;
    }

    // A sequence op's variable links: (LinkDesc, the variables linked there).
    private static List<(string Link, List<ExportEntry> Vars)> VariableLinks(IMEPackage pcc, ExportEntry op)
    {
        List<(string, List<ExportEntry>)> result = new List<(string, List<ExportEntry>)>();
        foreach (StructProperty link in op.GetProperties().GetProp<ArrayProperty<StructProperty>>("VariableLinks") ?? Enumerable.Empty<StructProperty>())
        {
            List<ExportEntry> vars = new List<ExportEntry>();
            foreach (ObjectProperty v in link.GetProp<ArrayProperty<ObjectProperty>>("LinkedVariables") ?? Enumerable.Empty<ObjectProperty>())
            {
                if (pcc.TryGetUExport(v.Value, out ExportEntry variable))
                    vars.Add(variable);
            }
            result.Add((link.GetProp<StrProperty>("LinkDesc")?.Value, vars));
        }
        return result;
    }

    private PawnPlan PlanFor(IMEPackage pcc, ExportEntry actor, ExportEntry type)
    {
        Kismet kismet = KismetOf(pcc);
        PawnPlan plan = new PawnPlan();
        List<(ExportEntry Op, string Link, HashSet<int> Objects)> mine = kismet.Bindings.Where(b => b.Objects.Contains(actor.UIndex)).ToList();
        static string Name(StructProperty s, string name) => s?.GetProp<NameProperty>(name)?.Value.Instanced is string v && v != "None" ? v : null;

        // Its action station: the first one that takes it (Flux's patrons have alternatives).
        foreach ((ExportEntry op, string link, HashSet<int> _) in mine.Where(b => b.Op.ClassName == "BioSeqAct_ActionStation" && b.Link == "Pawn"))
        {
            StructProperty entrance = op.GetProperties().GetProp<StructProperty>("m_EntranceTransition");
            if (Name(entrance, "nmPoseSet") is not string set || Name(entrance, "nmPoseAnim") is not string anim)
                continue;
            plan.Pose = (set, anim);
            HashSet<int> station = kismet.Bindings.FirstOrDefault(b => b.Op == op && b.Link == "PathNode").Objects;
            if (station?.FirstOrDefault() is int index && pcc.TryGetUExport(index, out ExportEntry waypoint) && waypoint.ClassName == "BioWp_ActionStation")
                plan.Station = waypoint;
            break;
        }

        // Its twitches: the gesture tracks of matinees that bind it.
        foreach ((ExportEntry op, string link, HashSet<int> _) in mine.Where(b => b.Op.ClassName == "SeqAct_Interp"))
        {
            HashSet<int> data = kismet.Bindings.FirstOrDefault(b => b.Op == op && b.Link == "Data").Objects ?? new HashSet<int>();
            foreach (int dataIndex in data)
            {
                if (!pcc.TryGetUExport(dataIndex, out ExportEntry interpData) || interpData.ClassName != "InterpData")
                    continue;
                foreach (ObjectProperty groupRef in interpData.GetProperties().GetProp<ArrayProperty<ObjectProperty>>("InterpGroups") ?? Enumerable.Empty<ObjectProperty>())
                {
                    if (!pcc.TryGetUExport(groupRef.Value, out ExportEntry group))
                        continue;
                    foreach (ObjectProperty trackRef in group.GetProperties().GetProp<ArrayProperty<ObjectProperty>>("InterpTracks") ?? Enumerable.Empty<ObjectProperty>())
                    {
                        if (!pcc.TryGetUExport(trackRef.Value, out ExportEntry track) || track.ClassName != "BioEvtSysTrackGesture")
                            continue;
                        PropertyCollection trackProps = track.GetProperties();
                        if (trackProps.GetProp<StrProperty>("sActorTag")?.Value != link)
                            continue;
                        foreach (StructProperty gesture in trackProps.GetProp<ArrayProperty<StructProperty>>("m_aGestures") ?? Enumerable.Empty<StructProperty>())
                        {
                            if (Name(gesture, "nmGestureSet") is string set && Name(gesture, "nmGestureAnim") is string anim && !plan.Twitches.Contains((set, anim)))
                                plan.Twitches.Add((set, anim));
                        }
                    }
                }
            }
        }

        // No station: the appearance's default pose.
        if (plan.Pose.Set == null && type != null
            && pcc.TryGetUExport(type.GetProperties().GetProp<ObjectProperty>("m_oAppearance")?.Value ?? 0, out ExportEntry appearance))
        {
            PropertyCollection appearanceProps = appearance.GetProperties();
            string anim = appearanceProps.GetProp<NameProperty>("m_nmDefaultGesturesPoseAnim")?.Value.Instanced;
            if (pcc.TryGetUExport(appearanceProps.GetProp<ObjectProperty>("m_pCookedDefGestPoseSet")?.Value ?? 0, out ExportEntry poseSet)
                && poseSet.GetProperties().GetProp<NameProperty>("m_nmOrigSetName")?.Value.Instanced is string set && anim != null)
                plan.Pose = (set, anim);
        }

        // Shown or hidden at load: ModifyPropertyPawn [Active] fired from a plot check's False output.
        foreach ((ExportEntry op, string _, HashSet<int> _) in mine.Where(b => b.Op.ClassName == "BioSeqAct_ModifyPropertyPawn" && b.Link == "Target"))
        {
            bool fromFalse = kismet.Incoming.GetValueOrDefault(op.UIndex)?.Any(i => i.From.ClassName == "BioSeqAct_PMCheckState" && i.Link == "False") == true;
            HashSet<int> active = kismet.Bindings.FirstOrDefault(b => b.Op == op && b.Link == "Active").Objects;
            if (!fromFalse || active == null || active.Count != 1 || !pcc.TryGetUExport(active.First(), out ExportEntry flag) || flag.ClassName != "SeqVar_Bool")
                continue;
            plan.Shown = (flag.GetProperties().GetProp<IntProperty>("bValue")?.Value ?? 0) != 0;
        }
        return plan;
    }

    // The AnimSequence for ME1's <Set>/<Anim>: the level's own copy, else BIOC_Materials'. A
    // krogan takes the KRO_ version of a human set when there is one (its skeleton isn't the
    // human one others share).
    private (IMEPackage Package, ExportEntry Sequence) FindAnimation(string set, string anim, string species, bool sharedOnly = false)
    {
        List<string> names = new List<string>();
        if (species == "krogan" && set.StartsWith("HMM_", StringComparison.OrdinalIgnoreCase))
            names.Add("KRO_" + set[4..] + "_" + anim);
        names.Add(set + "_" + anim);
        foreach (string name in names)
        {
            if (!sharedOnly && _levelAnimations.TryGetValue(name, out ExportEntry sequence))
                return (sequence.FileRef, sequence);
        }
        _sharedAnimations ??= MEPackageHandler.OpenMEPackage(Program.ResolvePackage(SharedAnimationPackage));
        foreach (string name in names)
        {
            ExportEntry shared = _sharedAnimations.Exports.FirstOrDefault(e => e.ClassName == "AnimSequence" && e.ObjectName.Instanced.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (shared != null)
                return (_sharedAnimations, shared);
        }
        return (null, null);
    }

    // ---------------------------------------------------------------
    // WALKERS (BioSeqAct_WalkWaypointSet: the markets' "Walkers")
    // ---------------------------------------------------------------
    //
    // A walker's Kismet starts a BioSeqAct_WalkWaypointSet whose [Target] holds the pawn and whose
    // [Waypoint Set] is a BioWaypointSet: WaypointReferences to BioPathPoints, walked through, and
    // BioWp_Kismets, where it stops and fires a BioSeqEvt_WaypointSet_WaypointReached (Originator:
    // the point). From that event Kismet waits (Delays), then either resumes the walk
    // (BioSeqAct_ResumeWalking) or plays an in-place action station from BIOG_ActionStations_Q (a
    // SequenceReference) whose weighted random switch leaves it after a while. ME1's
    // BioAiController walks straight between points at the appearance's CreatureSpeed row's
    // WalkSpeed (Engine.pcc's creature speed table), turning at its HighTurnSpeed, and the ambient
    // AnimTree plays EX_Walk. The game runs the schedule (LevelWalker.gd); the export is its data:
    //
    //   walk: { type ("out_and_back" | "loop"), speed (m/s), turn_rate (degrees/s), clip (the walk
    //           loop), clip_speed (the speed, in m/s, at which its feet don't slide), forward (the
    //           pawn's facing in its node's frame), points: [{ at: [x, y, z] (level space),
    //           stop?: { pose?, wait: [min, max] (seconds) }, detour?: [[x, y, z], ...]
    //           (PATHS, below) }] }

    // The ambient AnimTree's reference speed for EX_Walk (BIOG_Ambient_O: 131.8 uu/s).
    private const float WalkClipSpeed = 1.318f;
    // An action station stop lasts its Kismet delays plus this long: ME1's weighted switch
    // (a 1-3 s delay, a twitch, or leaving) usually leaves after 10-30 s in all.
    private const float StationWaitMin = 8f;
    private const float StationWaitMax = 28f;
    private const string CreatureSpeedsPackage = "ME1/Engine.pcc";
    private const string CreatureSpeedsTable = "BIOG_2DA_Movement_X.MovementTables_CreatureSpeeds";

    // CreatureSpeed rows: walk speed (uu/s) and turn rate (degrees/s), read once.
    private Dictionary<string, (float Walk, float Turn)> _creatureSpeeds;
    private int _walkers, _walkerPoints;
    private readonly SortedSet<string> _walkersLeftOut = new(StringComparer.OrdinalIgnoreCase);

    // The pawn's walk, or null when no BioSeqAct_WalkWaypointSet walks it.
    private JsonObject WalkFor(IMEPackage pcc, ExportEntry actor, ExportEntry type, PawnAsset asset, string species, Matrix4x4 actorToMesh)
    {
        Kismet kismet = KismetOf(pcc);
        ExportEntry walk = kismet.Bindings.FirstOrDefault(b => b.Op.ClassName == "BioSeqAct_WalkWaypointSet" && b.Link == "Target"
            && b.Objects.Contains(actor.UIndex)).Op;
        if (walk == null)
            return null;
        string name = $"{Path.GetFileNameWithoutExtension(pcc.FilePath)}_{actor.ObjectName.Instanced}";
        HashSet<int> sets = kismet.Bindings.FirstOrDefault(b => b.Op == walk && b.Link == "Waypoint Set").Objects;
        if (sets?.FirstOrDefault() is not int setIndex || !pcc.TryGetUExport(setIndex, out ExportEntry set) || set.ClassName != "BioWaypointSet")
        {
            _walkersLeftOut.Add($"{name} (no waypoint set)");
            return null;
        }
        // The Wards use only these two; Linear, OutAndBack (once), and Random would need their own
        // schedules.
        string walkType = walk.GetProperties().GetProp<EnumProperty>("m_eWalkType")?.Value.Instanced ?? "WWT_Linear";
        string kind = walkType switch
        {
            "WWT_OutAndBackLooping" => "out_and_back",
            "WWT_Looping" => "loop",
            _ => null,
        };
        if (kind == null)
        {
            _walkersLeftOut.Add($"{name} ({walkType})");
            return null;
        }
        // Krogan take the KRO_ set (FindAnimation); females their own.
        string clip = BakeClip(asset, species is "human_female" or "asari" ? "HMF_EX_Pistol" : "HMM_EX_Pistol", "EX_Walk", species);
        if (clip == null)
        {
            _walkersLeftOut.Add($"{name} (no walk clip)");
            return null;
        }

        // Each BioWp_Kismet's WaypointReached event (events without an Originator fire anywhere).
        Dictionary<int, ExportEntry> events = new Dictionary<int, ExportEntry>();
        foreach (ExportEntry e in pcc.Exports.Where(e => e.ClassName == "BioSeqEvt_WaypointSet_WaypointReached"))
        {
            if (e.GetProperties().GetProp<ObjectProperty>("Originator")?.Value is int origin and not 0)
                events.TryAdd(origin, e);
        }
        JsonArray points = new JsonArray();
        // Each point's place in the path network (RouteWalkers).
        List<string> keys = new List<string>();
        foreach (StructProperty reference in set.GetProperties().GetProp<ArrayProperty<StructProperty>>("WaypointReferences") ?? Enumerable.Empty<StructProperty>())
        {
            if (!pcc.TryGetUExport(reference.GetProp<ObjectProperty>("Actor")?.Value ?? 0, out ExportEntry waypoint))
                continue;
            keys.Add(NavKey(pcc, waypoint));
            Vector3 at = UnrealSpace.Position(UnrealTransform.ActorToWorld(waypoint.GetProperties()).Translation);
            JsonObject point = new JsonObject { ["at"] = new JsonArray(at.X, at.Y, at.Z) };
            // A BioWp_Kismet with no event of its own is walked through.
            if (events.TryGetValue(waypoint.UIndex, out ExportEntry reached))
                point["stop"] = StopAt(pcc, reached, asset, species);
            points.Add(point);
        }
        if (points.Count < 2)
        {
            _walkersLeftOut.Add($"{name} ({points.Count} points)");
            return null;
        }

        (float walkSpeed, float turnRate) = CreatureSpeed(pcc, type);
        // The actor faces its +X; the node is the mesh's frame.
        Vector3 forward = Vector3.Normalize(UnrealSpace.Direction(Vector3.TransformNormal(Vector3.UnitX, actorToMesh)));
        _walkers++;
        _walkerPoints += points.Count;
        JsonObject result = new JsonObject
        {
            ["type"] = kind,
            ["speed"] = walkSpeed * UnrealSpace.UnitsToMeters,
            ["turn_rate"] = turnRate,
            ["clip"] = clip,
            ["clip_speed"] = WalkClipSpeed,
            ["forward"] = new JsonArray(forward.X, forward.Y, forward.Z),
            ["points"] = points,
        };
        _pendingWalks.Add((result, name, keys));
        return result;
    }

    // ---------------------------------------------------------------
    // PATHS (ME1's path network, for the legs a walker can't walk straight)
    // ---------------------------------------------------------------
    //
    // ME1's BioAiController walks straight to the next point when it can reach it, and otherwise
    // follows the level's path network (FindPathToward). That network is the ReachSpecs ME1's
    // path builder made between NavigationPoints (path nodes, the walkers' own points, cover):
    // Start is the point it leaves from, End the one it reaches, by Actor in the same sublevel or
    // by the other point's NavGuid across sublevels. The path builder links two points directly
    // only when nothing shorter joins them, so a leg without a ReachSpec of its own may still be
    // walkable straight (most are) or not (the clinic loop's 7 -> 8 runs through a wall). Such a
    // leg's first point carries "detour", the network's shortest route's nodes in between; the
    // game takes it only when level collision blocks the straight line (LevelWalker._route), as
    // ME1's reachability test does at run time.

    // Path points by key (NavKey), in glTF space, and each one's links (the keys it reaches).
    private readonly Dictionary<string, Vector3> _navPoints = new();
    private readonly Dictionary<string, HashSet<string>> _navLinks = new();
    // Each point's class (PathNode, CoverSlotMarker, SFXEnemySpawnPoint, ...), and the links
    // walked on foot: plain ReachSpecs (the others mantle, slip along cover, boost, or climb).
    private readonly Dictionary<string, string> _navKinds = new();
    private readonly HashSet<(string From, string To)> _walkLinks = new();
    private readonly List<(JsonObject Walk, string Name, List<string> Keys)> _pendingWalks = new();
    private readonly List<string> _walkerRoutes = new();

    // A NavigationPoint's key: its NavGuid, which other sublevels' ReachSpecs name it by, else its
    // package and index.
    private static string NavKey(IMEPackage pcc, ExportEntry point) =>
        GuidKey(point.GetProperties().GetProp<StructProperty>("NavGuid"))
        ?? $"{Path.GetFileNameWithoutExtension(pcc.FilePath)}:{point.UIndex}";

    private static string GuidKey(StructProperty guid)
    {
        if (guid == null)
            return null;
        int[] parts = new[] { "A", "B", "C", "D" }.Select(n => guid.GetProp<IntProperty>(n)?.Value ?? 0).ToArray();
        return parts.All(v => v == 0) ? null : string.Join(":", parts);
    }

    // A sublevel's part of the path network: its ReachSpecs (ProscribedReachSpecs forbid a link)
    // and the points at their ends.
    private void AddPathNetwork(IMEPackage pcc)
    {
        Dictionary<int, string> keys = new Dictionary<int, string>();
        string Key(ExportEntry point)
        {
            if (!keys.TryGetValue(point.UIndex, out string key))
            {
                keys[point.UIndex] = key = NavKey(pcc, point);
                _navPoints[key] = UnrealSpace.Position(UnrealTransform.ActorToWorld(point.GetProperties()).Translation);
                _navKinds[key] = point.ClassName;
            }
            return key;
        }
        foreach (ExportEntry spec in pcc.Exports.Where(e => e.ClassName.EndsWith("ReachSpec") && e.ClassName != "ProscribedReachSpec"))
        {
            PropertyCollection props = spec.GetProperties();
            if (props.GetProp<BoolProperty>("bDisabled")?.Value == true
                || !pcc.TryGetUExport(props.GetProp<ObjectProperty>("Start")?.Value ?? 0, out ExportEntry start))
                continue;
            StructProperty end = props.GetProp<StructProperty>("End");
            string endKey = pcc.TryGetUExport(end?.GetProp<ObjectProperty>("Actor")?.Value ?? 0, out ExportEntry endPoint)
                ? Key(endPoint)
                : GuidKey(end?.GetProp<StructProperty>("Guid"));
            if (endKey == null)
                continue;
            string startKey = Key(start);
            if (!_navLinks.TryGetValue(startKey, out HashSet<string> links))
                _navLinks[startKey] = links = new HashSet<string>();
            links.Add(endKey);
            if (spec.ClassName == "ReachSpec")
                _walkLinks.Add((startKey, endKey));
        }
    }

    // Paths/ (--paths): the walkable network for the server's NPCs, as extras "me_paths" on an
    // empty node, in glTF space: "points" ([x, y, z] each, at the point's middle, as UE3 places
    // NavigationPoints: about a pawn's half height above the floor), "kinds" (each point's
    // class), "links" ([from, to] point indices; a ReachSpec is one-way, so a two-way path is two
    // links), and "spawns" (the indices of the SFXEnemySpawnPoints, ME3's enemy spawns).
    private int _pathPoints, _pathLinks, _pathSpawns;

    private void WritePaths()
    {
        Dictionary<string, int> index = new Dictionary<string, int>();
        JsonArray points = new JsonArray();
        JsonArray kinds = new JsonArray();
        JsonArray spawns = new JsonArray();
        int IndexOf(string key)
        {
            if (index.TryGetValue(key, out int i))
                return i;
            Vector3 at = _navPoints[key];
            index[key] = i = points.Count;
            points.Add(new JsonArray(at.X, at.Y, at.Z));
            string kind = _navKinds.TryGetValue(key, out string k) ? k : "NavigationPoint";
            kinds.Add(kind);
            if (kind == "SFXEnemySpawnPoint")
                spawns.Add(i);
            return i;
        }
        JsonArray links = new JsonArray();
        foreach ((string from, string to) in _walkLinks.OrderBy(l => l.From, StringComparer.Ordinal).ThenBy(l => l.To, StringComparer.Ordinal))
        {
            // A link into a sublevel that wasn't exported has no point to reach.
            if (!_navPoints.ContainsKey(from) || !_navPoints.ContainsKey(to))
                continue;
            links.Add(new JsonArray(IndexOf(from), IndexOf(to)));
        }
        _pathPoints = points.Count;
        _pathLinks = links.Count;
        _pathSpawns = spawns.Count;
        _root.CreateNode("Paths").Extras = new JsonObject
        {
            ["me_paths"] = new JsonObject { ["points"] = points, ["kinds"] = kinds, ["links"] = links, ["spawns"] = spawns },
            // The level's cover slots (LevelCover.cs), their markers by the path indices above.
            ["me_cover"] = WriteCover(index),
            // The combat zones (LevelZones.cs), which the slots above name by index.
            ["me_zones"] = WriteZones(),
        };
    }

    private string PathSummary() =>
        $"Paths: {_pathPoints} points, {_pathLinks} walkable links, {_pathSpawns} enemy spawn points "
        + $"(of {_navPoints.Count} points and {_navLinks.Sum(l => l.Value.Count)} links of every kind).";

    // Gives each walker leg without a ReachSpec of its own the network's shortest route.
    private void RouteWalkers()
    {
        foreach ((JsonObject walk, string name, List<string> keys) in _pendingWalks)
        {
            JsonArray points = walk["points"].AsArray();
            bool loop = walk["type"]?.GetValue<string>() == "loop";
            int legs = loop ? keys.Count : keys.Count - 1;
            for (int leg = 0; leg < legs; leg++)
            {
                string from = keys[leg], to = keys[(leg + 1) % keys.Count];
                if (_navLinks.TryGetValue(from, out HashSet<string> direct) && direct.Contains(to))
                    continue;
                List<string> path = ShortestPath(from, to);
                if (path == null)
                {
                    _walkerRoutes.Add($"{name}: leg {leg} -> {(leg + 1) % keys.Count} has no ReachSpec and no route; walked straight.");
                    continue;
                }
                // The nodes between the ends, in walking order.
                JsonArray detour = new JsonArray();
                for (int i = 1; i < path.Count - 1; i++)
                {
                    Vector3 at = _navPoints[path[i]];
                    detour.Add(new JsonArray(at.X, at.Y, at.Z));
                }
                points[leg]!["detour"] = detour;
                _walkerRoutes.Add($"{name}: leg {leg} -> {(leg + 1) % keys.Count} has no ReachSpec; detour through {detour.Count} path nodes.");
            }
        }
    }

    // The shortest route through the path network (Dijkstra by straight-line length), or null.
    private List<string> ShortestPath(string from, string to)
    {
        if (!_navPoints.ContainsKey(from) || !_navPoints.ContainsKey(to))
            return null;
        Dictionary<string, float> best = new Dictionary<string, float> { [from] = 0f };
        Dictionary<string, string> previous = new Dictionary<string, string>();
        PriorityQueue<string, float> open = new PriorityQueue<string, float>();
        open.Enqueue(from, 0f);
        while (open.TryDequeue(out string current, out float cost))
        {
            if (current == to)
                break;
            if (cost > best[current] || !_navLinks.TryGetValue(current, out HashSet<string> links))
                continue;
            foreach (string next in links)
            {
                if (!_navPoints.TryGetValue(next, out Vector3 nextAt))
                    continue;
                float total = cost + Vector3.Distance(_navPoints[current], nextAt);
                if (best.TryGetValue(next, out float known) && known <= total)
                    continue;
                best[next] = total;
                previous[next] = current;
                open.Enqueue(next, total);
            }
        }
        if (!best.ContainsKey(to))
            return null;
        List<string> path = new List<string> { to };
        while (path[^1] != from)
            path.Add(previous[path[^1]]);
        path.Reverse();
        return path;
    }

    // A stop's pose and wait, from the Kismet its WaypointReached event runs: delays, then either
    // a resumed walk or an in-place action station (a SequenceReference) left at random.
    private JsonObject StopAt(IMEPackage pcc, ExportEntry reached, PawnAsset asset, string species)
    {
        float delay = 0f;
        bool atStation = false;
        ExportEntry station = null;
        ExportEntry op = reached;
        for (int step = 0; step < 8 && !atStation; step++)
        {
            op = FirstOutput(pcc, op);
            if (op == null || op.ClassName == "BioSeqAct_ResumeWalking")
                break;
            if (op.ClassName is "BioSeqAct_Delay" or "SeqAct_Delay")
                delay += op.GetProperties().GetProp<FloatProperty>("Duration")?.Value ?? 1f;
            else if (op.ClassName == "SequenceReference")
            {
                atStation = true;
                station = StationIn(pcc, op);
            }
        }

        JsonObject stop = new JsonObject();
        StructProperty entrance = station?.GetProperties().GetProp<StructProperty>("m_EntranceTransition");
        string poseSet = entrance?.GetProp<NameProperty>("nmPoseSet")?.Value.Instanced;
        string poseAnim = entrance?.GetProp<NameProperty>("nmPoseAnim")?.Value.Instanced;
        if (poseSet is not (null or "None") && poseAnim is not (null or "None") && BakeClip(asset, poseSet, poseAnim, species) is string pose)
            stop["pose"] = pose;
        stop["wait"] = atStation
            ? new JsonArray(delay + StationWaitMin, delay + StationWaitMax)
            : new JsonArray(delay, delay);
        return stop;
    }

    // The first op a sequence op's outputs lead to.
    private static ExportEntry FirstOutput(IMEPackage pcc, ExportEntry op)
    {
        foreach (StructProperty output in op.GetProperties().GetProp<ArrayProperty<StructProperty>>("OutputLinks") ?? Enumerable.Empty<StructProperty>())
        {
            foreach (StructProperty target in output.GetProp<ArrayProperty<StructProperty>>("Links") ?? Enumerable.Empty<StructProperty>())
            {
                if (pcc.TryGetUExport(target.GetProp<ObjectProperty>("LinkedOp")?.Value ?? 0, out ExportEntry next))
                    return next;
            }
        }
        return null;
    }

    // The action station a SequenceReference plays (BIOG_ActionStations_Q's prefab sequences).
    private static ExportEntry StationIn(IMEPackage pcc, ExportEntry reference)
    {
        if (!pcc.TryGetUExport(reference.GetProperties().GetProp<ObjectProperty>("oSequenceReference")?.Value ?? 0, out ExportEntry sequence))
            return null;
        return pcc.Exports.FirstOrDefault(e => e.ClassName == "BioSeqAct_ActionStation" && IsUnder(e, sequence));
    }

    private static bool IsUnder(IEntry entry, IEntry ancestor)
    {
        for (IEntry parent = entry.Parent; parent != null; parent = parent.Parent)
        {
            if (parent.UIndex == ancestor.UIndex)
                return true;
        }
        return false;
    }

    // The pawn's walk speed (uu/s) and turn rate (degrees/s): its appearance's CreatureSpeed row
    // ("Default" when it names none).
    private (float Walk, float Turn) CreatureSpeed(IMEPackage pcc, ExportEntry type)
    {
        if (_creatureSpeeds == null)
        {
            _creatureSpeeds = new Dictionary<string, (float, float)>(StringComparer.OrdinalIgnoreCase);
            using IMEPackage engine = MEPackageHandler.OpenMEPackage(Program.ResolvePackage(CreatureSpeedsPackage));
            if (engine.Exports.FirstOrDefault(e => e.InstancedFullPath == CreatureSpeedsTable) is ExportEntry export)
            {
                Bio2DA table = new Bio2DA(export);
                List<string> columns = table.ColumnNames.ToList();
                int walkColumn = columns.IndexOf("WalkSpeed");
                int turnColumn = columns.IndexOf("HighTurnSpeed");
                for (int row = 0; row < table.RowCount && walkColumn >= 0 && turnColumn >= 0; row++)
                {
                    if (float.TryParse(table[row, walkColumn]?.DisplayableValue, NumberStyles.Float, CultureInfo.InvariantCulture, out float walkSpeed)
                        && float.TryParse(table[row, turnColumn]?.DisplayableValue, NumberStyles.Float, CultureInfo.InvariantCulture, out float turn))
                        _creatureSpeeds[table.RowNames[row]] = (walkSpeed, turn);
                }
            }
        }
        string speed = "Default";
        if (type != null && pcc.TryGetUExport(type.GetProperties().GetProp<ObjectProperty>("m_oAppearance")?.Value ?? 0, out ExportEntry appearance)
            && InheritedProp<NameProperty>(appearance, "CreatureSpeed")?.Value.Instanced is string named && named != "None")
            speed = named;
        // ME1's Default row, when the table can't be read.
        return _creatureSpeeds.TryGetValue(speed, out (float Walk, float Turn) found) ? found : (150f, 720f);
    }

    // Bakes a clip onto a model once, under the AnimSequence's name (shared by every model that
    // plays it, so the game's per-model filter finds it). Null when ME1's clip isn't found, or
    // none of its tracks fit the model: some levels' copies of the head-look gestures
    // (DL_LookLeft, DL_HeadRight) map no bones, so the shared package's copy is tried next.
    private string BakeClip(PawnAsset asset, string set, string anim, string species)
    {
        (IMEPackage package, ExportEntry sequence) = FindAnimation(set, anim, species);
        if (sequence == null)
        {
            _missingClips.Add($"{set}/{anim}");
            return null;
        }
        string clip = sequence.ObjectName.Instanced;
        // Baked once, onto the first model that plays it: the game retargets it by bone name.
        if (_bakedClips.Contains(clip))
            return clip;
        if (_unusableClips.Contains(clip))
            return null;
        int mapped = AnimationBaker.Bake(package, sequence.InstancedFullPath, clip, asset.Skeleton, asset.Joints, inPlace: true, compact: true);
        if (mapped == 0 && package != _sharedAnimations)
        {
            (IMEPackage shared, ExportEntry sharedSequence) = FindAnimation(set, anim, species, sharedOnly: true);
            if (sharedSequence != null)
                mapped = AnimationBaker.Bake(shared, sharedSequence.InstancedFullPath, clip, asset.Skeleton, asset.Joints, inPlace: true, compact: true);
        }
        if (mapped == 0)
        {
            _unusableClips.Add(clip);
            return null;
        }
        _bakedClips.Add(clip);
        return clip;
    }

    private readonly HashSet<string> _bakedClips = new(StringComparer.OrdinalIgnoreCase);

    private readonly SortedSet<string> _unusableClips = new(StringComparer.OrdinalIgnoreCase);

    private readonly SortedSet<string> _missingClips = new(StringComparer.OrdinalIgnoreCase);
}
