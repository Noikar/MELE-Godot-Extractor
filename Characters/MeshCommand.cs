using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using BioMorphFace = LegendaryExplorerCore.Unreal.Classes.BioMorphFace;
using BoneOffset = LegendaryExplorerCore.Unreal.Classes.BonePosition;
using SharpGLTF.Geometry;
using SharpGLTF.Geometry.VertexTypes;
using SharpGLTF.Materials;
using SharpGLTF.Memory;
using SharpGLTF.Scenes;

namespace LexExport;

using VERTEX = VertexBuilder<VertexPositionNormalTangent, VertexTexture1, VertexJoints4>;

// Exports one or more SkeletalMeshes (e.g. body + head) from a package into a single skinned
// .glb. All meshes share one skeleton, merged by bone name: the first mesh's skeleton is the
// base, and bones only a later mesh has (facial bones on a head) are appended under their
// named parent.
//
// Geometry is read straight from LOD 0's GPU-skin vertex buffer and index buffer rather than
// through LEX's PSK converter, which misreads LE's 32-bit index buffers.
public static class MeshCommand
{
    // args: mesh paths, then any number of "--anim <AnimSequence path>[=ClipName][@package.pcc]"
    // options and "--check <AnimSequence path>[@package.pcc]" (prints the animation-convention
    // check and exits). "@package.pcc" pulls the clip from another package in the same folder
    // (or "@ME2/package.pcc" from another game's), for shared skeletons (e.g. a human-male
    // idle on a salarian). "--bind <Bone,Bone,...>" after an --anim holds those bones at their bind pose in that clip.
    // "--add <AnimSequence>[@package.pcc],<AnimSequence>[@package.pcc]" after an --anim adds the
    // first held pose's difference from the second (ME2's additive idle offset) to that clip. "--mat <MaterialInstance>,..."
    // after a mesh replaces its materials in slot order (another color variant of the same
    // armor). "--morph <BioMorphFace>" adds a morph-target head (the base head with the
    // character's face applied), its hair, and the character's appearance overrides.
    // "--hide <name>" drops sections whose material name contains it (e.g. eyelash cards whose
    // material lives in another package and would render as opaque flaps). "--override
    // <BioMaterialOverride>[@package.pcc]" applies an NPC's own appearance (its pawn type's clothing tints
    // and skin tone) on top of the morph face's. "--sounds" also exports the sounds the clips'
    // AnimNotify_Sounds play (a gun's fold clips) as .ogg files beside the .glb, listed on the
    // Armature node's extras as "clip_sounds": clip -> [{ time, file, volume, min_radius, max_radius }].
    // "--vfx <BioWeaponVFXAppearance>" adds a gun's effects (WeaponVfx). "--max-texture <px>" caps
    // every baked texture's size (the creator's head contact sheets bake at 256). "--morph-mat
    // <MaterialInstance|->,..." after a --morph puts the wearer's head instances on its head, slot
    // by slot ("-" keeps the head's own). "--clips-only" writes the skeleton and clips with no
    // meshes or materials (a species' clip library, which the creator's bodies and heads share):
    // a placeholder triangle stands in, since a skin needs a mesh to import as a Skeleton3D.
    // "--tints" (the creator's heads) also carries each shader-baked material's shader,
    // translated, with its parameters as uniforms and its textures under MaterialTextures, so the
    // game can bake it again in other colors (TextureCache.TranslateTints, CharacterTint).
    // "--shared-textures <folder>" (a path from the .glb's folder) writes those textures there
    // instead, once each by content, for every head to share. "--vertex-ids" (the creator's
    // heads) gives each --morph head's vertices a second UV set holding their index in the
    // game's mesh, (index % 1024, index / 1024) (exact even as half floats), since the .glb lists
    // them in another order: the face sliders' data is in the game's (FacesCommand). With no
    // --morph, the meshes named on the command line get them (a female base head, a plain mesh).
    // "--param <name>=<value>" or "<name>=<r>,<g>,<b>" sets a material parameter by hand, over
    // every instance's and override's (a scalar or a vector's RGB; the male quarian suit takes the
    // female's eye glow so its eyes show through the visor, make_parts.py).
    public static int Run(string packagePath, string outPath, string[] args)
    {
        List<string> meshPaths = new List<string>();
        Dictionary<int, string[]> materialSwaps = new Dictionary<int, string[]>();
        // Per mesh index: the MorphTargetSet whose targets it carries as glTF morph targets.
        Dictionary<int, string> morphSets = new Dictionary<int, string>();
        List<string> morphs = new List<string>();
        // Per --morph index: the wearer's head instances, by slot ("-" keeps the head's own).
        Dictionary<int, string[]> morphSwaps = new Dictionary<int, string[]>();
        List<string> hidden = new List<string>();
        List<string> pawnOverrides = new List<string>();
        List<string> parameters = new List<string>();
        List<(string Path, string Clip, string Package, List<string> Bind)> anims = new List<(string Path, string Clip, string Package, List<string> Bind)>();
        // Per --anim index: the (pose, base) of its additive, each "path[@package.pcc]".
        Dictionary<int, (string Pose, string Base)> additives = new Dictionary<int, (string Pose, string Base)>();
        (string Path, string Package)? check = null;
        bool sounds = false;
        bool clipsOnly = false;
        bool tints = false;
        bool vertexIds = false;
        string sharedTextures = null;
        string vfx = null;
        int maxTexture = 0;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--sounds")
                sounds = true;
            else if (args[i] == "--clips-only")
                clipsOnly = true;
            else if (args[i] == "--tints")
                tints = true;
            else if (args[i] == "--vertex-ids")
                vertexIds = true;
            else if (args[i] == "--shared-textures" && i + 1 < args.Length)
                sharedTextures = args[++i];
            else if (args[i] == "--max-texture" && i + 1 < args.Length)
                maxTexture = int.Parse(args[++i]);
            else if (args[i] == "--vfx" && i + 1 < args.Length)
                vfx = args[++i];
            else if (args[i] == "--anim" && i + 1 < args.Length)
            {
                string[] at = args[++i].Split('@', 2);
                string[] eq = at[0].Split('=', 2);
                anims.Add((eq[0], eq.Length > 1 ? eq[1] : eq[0].Split('.').Last(), at.Length > 1 ? at[1] : null, new List<string>()));
            }
            else if (args[i] == "--bind" && i + 1 < args.Length && anims.Count > 0)
                anims[^1].Bind.AddRange(args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            else if (args[i] == "--add" && i + 1 < args.Length && anims.Count > 0)
            {
                string[] pair = args[++i].Split(',', 2, StringSplitOptions.TrimEntries);
                if (pair.Length != 2)
                    throw new ArgumentException($"--add takes <pose>,<base>, not '{args[i]}'.");
                additives[anims.Count - 1] = (pair[0], pair[1]);
            }
            else if (args[i] == "--mat" && i + 1 < args.Length && meshPaths.Count > 0)
                materialSwaps[meshPaths.Count - 1] = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            else if (args[i] == "--morph-targets" && i + 1 < args.Length && meshPaths.Count > 0)
                morphSets[meshPaths.Count - 1] = args[++i];
            else if (args[i] == "--morph" && i + 1 < args.Length)
                morphs.Add(args[++i]);
            else if (args[i] == "--morph-mat" && i + 1 < args.Length && morphs.Count > 0)
                morphSwaps[morphs.Count - 1] = args[++i].Split(',', StringSplitOptions.TrimEntries);
            else if (args[i] == "--hide" && i + 1 < args.Length)
                hidden.Add(args[++i]);
            else if (args[i] == "--override" && i + 1 < args.Length)
                pawnOverrides.Add(args[++i]);
            else if (args[i] == "--param" && i + 1 < args.Length)
                parameters.Add(args[++i]);
            else if (args[i] == "--check" && i + 1 < args.Length)
            {
                string[] at = args[++i].Split('@', 2);
                check = (at[0], at.Length > 1 ? at[1] : null);
            }
            else
                meshPaths.Add(args[i]);
        }

        using IMEPackage pcc = MEPackageHandler.OpenMEPackage(packagePath);
        MergedSkeleton skeleton = new MergedSkeleton();
        List<(string Name, SkeletalMesh Mesh)> parts = new List<(string Name, SkeletalMesh Mesh)>();
        TextureCache textures = new TextureCache(pcc, hidden)
        {
            BakeShaders = true, ResolveImports = true, MaxTextureSize = maxTexture,
            TranslateTints = tints, CarriedTextures = tints ? new Dictionary<string, MemoryImage?>() : null,
        };

        // Each part's morph targets (--morph-targets), by part name.
        Dictionary<string, List<(string Name, MorphTarget Target)>> partTargets = new Dictionary<string, List<(string Name, MorphTarget Target)>>();
        for (int m = 0; m < meshPaths.Count; m++)
        {
            ExportEntry export = FindExport(pcc, meshPaths[m], "SkeletalMesh");
            SkeletalMesh mesh = ObjectBinary.From<SkeletalMesh>(export);
            if (materialSwaps.TryGetValue(m, out string[] swaps))
            {
                for (int s = 0; s < swaps.Length && s < mesh.Materials.Length; s++)
                    mesh.Materials[s] = FindExport(pcc, swaps[s], null).UIndex;
            }
            parts.Add((export.ObjectName.Instanced, mesh));
            if (morphSets.TryGetValue(m, out string setPath))
                partTargets[export.ObjectName.Instanced] = MorphTargets(pcc, setPath, mesh);
        }

        List<BoneOffset> faceBones = new List<BoneOffset>();
        // The --morph heads, by part name, when their vertices carry their indices (--vertex-ids).
        HashSet<string> idParts = new HashSet<string>(StringComparer.Ordinal);
        if (vertexIds && morphs.Count == 0)
        {
            foreach ((string name, SkeletalMesh _) in parts)
                idParts.Add(name);
        }
        for (int m = 0; m < morphs.Count; m++)
        {
            ExportEntry export = FindExport(pcc, morphs[m], "BioMorphFace");
            BioMorphFace morph = new BioMorphFace(export);
            SkeletalMesh head = MorphFace.Apply(morph);
            // A base head (or hair) LEX loaded from another package (LE2's crowds import theirs
            // from the area's BioP) has its material slots in that package's indices: point them
            // at this package's entries of the same paths, which resolve as imports.
            RemapMaterials(pcc, head, morph.BaseHead?.Export);
            if (morph.HairMesh != null)
                RemapMaterials(pcc, morph.HairMesh, morph.HairMesh.Export);
            // The wearer's head component instances (LE2 and LE3 keep skin tones there).
            // An instance goes on the slot whose material is its parent (LE2 cooks run-time
            // instances in no slot order), else on its own position's slot.
            if (morphSwaps.TryGetValue(m, out string[] swaps))
            {
                string[] slots = head.Materials.Select(i => pcc.GetEntry(i)?.InstancedFullPath).ToArray();
                for (int s = 0; s < swaps.Length; s++)
                {
                    if (swaps[s] is "-" or "")
                        continue;
                    ExportEntry instance = FindExport(pcc, swaps[s], null);
                    string parent = pcc.GetEntry(instance.GetProperties().GetProp<ObjectProperty>("Parent")?.Value ?? 0)?.InstancedFullPath;
                    int slot = parent != null ? Array.IndexOf(slots, parent) : -1;
                    if (slot < 0)
                        slot = s;
                    if (slot < head.Materials.Length)
                        head.Materials[slot] = instance.UIndex;
                }
            }
            parts.Add((morph.m_oBaseHead.ObjectName.Instanced, head));
            if (vertexIds)
                idParts.Add(morph.m_oBaseHead.ObjectName.Instanced);
            faceBones.AddRange(morph.BoneOffsets);
            if (morph.HairMesh != null)
                parts.Add((morph.m_oHairMesh.ObjectName.Instanced, morph.HairMesh));
            int overrides = export.GetProperties().GetProp<ObjectProperty>("m_oMaterialOverrides")?.Value ?? 0;
            if (pcc.TryGetUExport(overrides, out ExportEntry overrideExport))
                textures.AddOverrides(overrideExport);
        }

        // Merged once every part is in, with the face bones where the morph puts them on every
        // mesh that has them, so no part's base positions win the merge.
        foreach ((string _, SkeletalMesh mesh) in parts)
        {
            MorphFace.ApplyBoneOffsets(mesh, faceBones);
            skeleton.Add(mesh.RefSkeleton);
        }


        // Other packages holding clips, opened once each.
        Dictionary<string, IMEPackage> animPackages = new Dictionary<string, IMEPackage>(StringComparer.OrdinalIgnoreCase);
        IMEPackage PackageFor(string file)
        {
            if (file == null)
                return pcc;
            if (!animPackages.TryGetValue(file, out IMEPackage other))
                animPackages[file] = other = MEPackageHandler.OpenMEPackage(Path.Combine(Path.GetDirectoryName(packagePath)!, Program.ResolvePackage(file)));
            return other;
        }

        try
        {
            // Added after the morph faces', so the pawn's own colors win, except the face's skin
            // tone. "@package.pcc" reads it from another package (ME2 keeps pawns in the BioD
            // level, meshes in the BioP).
            foreach (string overridePath in pawnOverrides)
            {
                string[] at = overridePath.Split('@', 2);
                textures.AddOverrides(FindExport(PackageFor(at.Length > 1 ? at[1] : null), at[0], "BioMaterialOverride"), keepSkinTone: true);
            }
            // Hand-set parameters come last, so they win over every override.
            foreach (string parameter in parameters)
                textures.SetParameter(parameter);

            if (check != null)
            {
                AnimationBaker.ReportConvention(PackageFor(check.Value.Package), check.Value.Path, skeleton);
                return 0;
            }

            NodeBuilder[] joints = skeleton.BuildNodes(out NodeBuilder armature);
            JsonObject extras = new JsonObject();
            JsonObject clipSounds = new JsonObject();
            JsonObject clipTravel = new JsonObject();
            Dictionary<string, JsonObject> soundCache = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
            string outDir = Path.GetDirectoryName(Path.GetFullPath(outPath))!;
            for (int a = 0; a < anims.Count; a++)
            {
                (string animPath, string clip, string package, List<string> bind) = anims[a];
                AnimationBaker.AdditivePose additive = null;
                if (additives.TryGetValue(a, out (string Pose, string Base) pair))
                {
                    string[] pose = pair.Pose.Split('@', 2);
                    string[] from = pair.Base.Split('@', 2);
                    additive = new AnimationBaker.AdditivePose(PackageFor(pose.Length > 1 ? pose[1] : null), pose[0],
                        PackageFor(from.Length > 1 ? from[1] : null), from[0]);
                }
                AnimationBaker.ClipTravel travel = new AnimationBaker.ClipTravel();
                AnimationBaker.Bake(PackageFor(package), animPath, clip, skeleton, joints, inPlace: true, bind, additive: additive, travel: travel);
                if (travel.Points.Count > 1)
                    clipTravel[clip] = TravelJson(travel);
                if (sounds && SoundExport.ClipSounds(PackageFor(package), FindExport(PackageFor(package), animPath, "AnimSequence"), outDir, soundCache) is JsonArray played)
                    clipSounds[clip] = played;
            }
            if (clipSounds.Count > 0)
                extras["clip_sounds"] = clipSounds;
            if (clipTravel.Count > 0)
                extras["root_travel"] = clipTravel;
            if (vfx != null)
                extras["weapon_vfx"] = WeaponVfx.Export(pcc, vfx, outDir);
            if (partTargets.Count > 0)
                extras["morph_bones"] = MorphBones(partTargets.Values.SelectMany(t => t));
            if (extras.Count > 0)
                armature.Extras = extras;
            return Write(outPath, skeleton, clipsOnly ? [] : parts, armature, joints, textures, sharedTextures, partTargets, idParts);
        }
        finally
        {
            foreach (IMEPackage other in animPackages.Values)
                other.Dispose();
            ShaderAnalysis.Forget(pcc);
        }
    }

    // A clip's removed root travel for the Armature's extras: { "rate": fps, "xz": [x0, z0, x1, z1,
    // ...] } (m, to the millimeter), the game's path for cover maneuvers (CharacterModel.root_travel).
    private static JsonObject TravelJson(AnimationBaker.ClipTravel travel)
    {
        JsonArray xz = new JsonArray();
        foreach (Vector3 point in travel.Points)
        {
            xz.Add(MathF.Round(point.X, 3));
            xz.Add(MathF.Round(point.Z, 3));
        }
        return new JsonObject { ["rate"] = travel.Rate, ["xz"] = xz };
    }

    private static void RemapMaterials(IMEPackage pcc, SkeletalMesh mesh, ExportEntry source)
    {
        if (source == null || source.FileRef == pcc)
            return;
        for (int s = 0; s < mesh.Materials.Length; s++)
        {
            string path = source.FileRef.GetEntry(mesh.Materials[s])?.InstancedFullPath;
            mesh.Materials[s] = path != null ? pcc.FindEntry(path)?.UIndex ?? 0 : 0;
        }
    }

    private static ExportEntry FindExport(IMEPackage pcc, string path, string className)
    {
        ExportEntry export = pcc.FindExport(path)
            ?? throw new ArgumentException($"No export '{path}' in {Path.GetFileName(pcc.FilePath)}.");
        if (className != null && export.ClassName != className)
            throw new ArgumentException($"'{path}' is a {export.ClassName}, not a {className}.");
        return export;
    }

    // Writes each carried texture once into the shared folder (a path from the .glb's folder),
    // named by its content's hash, so heads of one base head share its raw textures, and returns
    // the node that lists them: a "Carried" root whose extras' "tint_textures" maps each
    // texture's key (as the materials' parameters name it) to its file, relative to the .glb.
    private static NodeBuilder SharedTextures(string outPath, string sharedFolder, Dictionary<string, MemoryImage?> carried)
    {
        string outDir = Path.GetDirectoryName(Path.GetFullPath(outPath))!;
        string folder = Path.GetFullPath(Path.Combine(outDir, sharedFolder));
        Directory.CreateDirectory(folder);
        JsonObject files = new JsonObject();
        int written = 0;
        foreach ((string key, MemoryImage? image) in carried.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!image.HasValue)
                continue;
            byte[] data = image.Value.Content.ToArray();
            string name = Convert.ToHexString(SHA256.HashData(data))[..16].ToLowerInvariant() + ".dds";
            string path = Path.Combine(folder, name);
            if (!File.Exists(path))
            {
                OutputFiles.WriteAllBytes(path, data);
                written++;
            }
            files[key] = Path.GetRelativePath(outDir, path).Replace('\\', '/');
        }
        Console.WriteLine($"Material textures: {files.Count} shared ({written} new) in {folder}.");
        return new NodeBuilder("Carried") { Extras = new JsonObject { ["tint_textures"] = files } };
    }

    private static int Write(string outPath, MergedSkeleton skeleton, List<(string Name, SkeletalMesh Mesh)> parts,
        NodeBuilder armature, NodeBuilder[] joints, TextureCache textures, string sharedTextures = null,
        Dictionary<string, List<(string Name, MorphTarget Target)>> partTargets = null, HashSet<string> idParts = null)
    {
        SceneBuilder scene = new SceneBuilder();
        scene.AddNode(armature);

        // The parts whose vertices carry their indices: each one's builder and the index of
        // every vertex it holds.
        List<(string Name, IMeshBuilder<MaterialBuilder> Builder, VertexIndex Index)> indexed = new List<(string, IMeshBuilder<MaterialBuilder>, VertexIndex)>();
        foreach ((string name, SkeletalMesh mesh) in parts)
        {
            VertexIndex index = idParts?.Contains(name) == true ? new VertexIndex() : null;
            IMeshBuilder<MaterialBuilder> builder = BuildMesh(name, mesh, skeleton, textures, partTargets?.GetValueOrDefault(name), index);
            if (index != null)
                indexed.Add((name, builder, index));
            scene.AddSkinnedMesh(builder, Matrix4x4.Identity, joints);
        }
        // No meshes (--clips-only): the skin still needs one to import as a Skeleton3D.
        if (parts.Count == 0)
            scene.AddSkinnedMesh(LevelBuilder.SkeletonPlaceholder("Clips"), Matrix4x4.Identity, joints);
        // The translated shaders' textures (--tints), on a root of their own beside the armature:
        // as files shared with other heads (--shared-textures), else carried in this one.
        if (textures.CarriedTextures is { Count: > 0 } carried)
        {
            if (sharedTextures != null)
                scene.AddNode(SharedTextures(outPath, sharedTextures, carried));
            else
                LevelBuilder.AddMaterialTextures(scene, new NodeBuilder("Carried"), carried);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        SharpGLTF.Schema2.ModelRoot model = scene.ToGltf2(Program.GltfSettings);
        // Morph targets' names, where Godot reads them (its blend shapes' names).
        foreach ((string name, List<(string Name, MorphTarget Target)> targets) in partTargets ?? [])
        {
            foreach (SharpGLTF.Schema2.Mesh mesh in model.LogicalMeshes.Where(m => m.Name == name))
            {
                mesh.Extras = new JsonObject { ["targetNames"] = new JsonArray(targets.Select(t => (JsonNode)t.Name).ToArray()) };
                PadMorphTargets(model, mesh, targets.Count);
            }
        }
        foreach ((string name, IMeshBuilder<MaterialBuilder> builder, VertexIndex index) in indexed)
            AddVertexIds(model, name, builder, index);
        string dds = DdsTextures.Convert(model);
        OutputFiles.Write(outPath, temporary => model.SaveGLB(temporary, Program.GlbSettings));
        Console.WriteLine($"Wrote {outPath} ({skeleton.Bones.Count} bones; {dds}).");
        return 0;
    }

    // Each vertex's index in a mesh's LOD 0, found again from a built vertex: the builder stores
    // vertices with their normals and weights normalized, so they're found by position and UV
    // (exact), the nearest normal telling apart the few that share both.
    internal sealed class VertexIndex
    {
        private readonly Dictionary<(Vector3, Vector2), List<(int Index, Vector3 Normal)>> _byPlace = new();

        public void Add(VERTEX vertex, int index)
        {
            (Vector3, Vector2) key = (vertex.Geometry.Position, vertex.Material.TexCoord);
            if (!_byPlace.TryGetValue(key, out List<(int, Vector3)> list))
                _byPlace[key] = list = new List<(int, Vector3)>();
            list.Add((index, vertex.Geometry.Normal));
        }

        public int Find(VERTEX vertex)
        {
            List<(int Index, Vector3 Normal)> list = _byPlace[(vertex.Geometry.Position, vertex.Material.TexCoord)];
            return list.MaxBy(e => Vector3.Dot(e.Normal, vertex.Geometry.Normal)).Index;
        }
    }

    // Gives the part's primitives a TEXCOORD_1 of each vertex's index in the game's mesh
    // (--vertex-ids). The written primitives keep the builder's primitives and vertex order,
    // which is checked by position.
    private static void AddVertexIds(SharpGLTF.Schema2.ModelRoot model, string name, IMeshBuilder<MaterialBuilder> builder, VertexIndex index)
    {
        SharpGLTF.Schema2.Mesh mesh = model.LogicalMeshes.Single(m => m.Name == name);
        List<IReadOnlyList<IVertexBuilder>> built = builder.Primitives.Select(p => p.Vertices).Where(v => v.Count > 0).ToList();
        if (built.Count != mesh.Primitives.Count)
            throw new InvalidOperationException($"{name}: {built.Count} built primitives, {mesh.Primitives.Count} written");
        for (int p = 0; p < built.Count; p++)
        {
            SharpGLTF.Schema2.MeshPrimitive primitive = mesh.Primitives[p];
            IList<Vector3> positions = primitive.GetVertexAccessor("POSITION").AsVector3Array();
            if (positions.Count != built[p].Count)
                throw new InvalidOperationException($"{name}: primitive {p} has {positions.Count} vertices, built {built[p].Count}");
            Vector2[] ids = new Vector2[positions.Count];
            for (int v = 0; v < ids.Length; v++)
            {
                VERTEX vertex = (VERTEX)built[p][v];
                if (vertex.Geometry.Position != positions[v])
                    throw new InvalidOperationException($"{name}: primitive {p} vertex {v} was written out of order");
                int id = index.Find(vertex);
                ids[v] = new Vector2(id % 1024, id / 1024);
            }
            byte[] data = new byte[ids.Length * 8];
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(ids.AsSpan()).CopyTo(data);
            SharpGLTF.Schema2.Accessor accessor = model.CreateAccessor();
            accessor.SetVertexData(model.UseBufferView(data), 0, ids.Length, SharpGLTF.Memory.AttributeFormat.Float2);
            primitive.SetVertexAccessor("TEXCOORD_1", accessor);
        }
        Console.WriteLine($"{name}: vertex ids on {built.Sum(b => b.Count)} vertices.");
    }

    // "index", when given, gets each vertex's index in the mesh's LOD 0.
    internal static IMeshBuilder<MaterialBuilder> BuildMesh(string name, SkeletalMesh mesh, MergedSkeleton skeleton, TextureCache textures,
        List<(string Name, MorphTarget Target)> morphTargets = null, VertexIndex index = null)
    {
        StaticLODModel lod = mesh.LODModels[0];
        GPUSkinVertex[] verts = lod.VertexBufferGPUSkin.VertexData;
        uint[] indices = ReadIndices(lod);

        // Mesh bone index -> merged skeleton joint index.
        int[] jointOf = mesh.RefSkeleton.Select(b => skeleton.IndexOf(b.Name.Instanced)).ToArray();

        // Vertex index -> owning chunk; a chunk's BoneMap turns its local influence indices
        // into mesh bone indices.
        SkelMeshChunk[] chunkOf = new SkelMeshChunk[verts.Length];
        foreach (SkelMeshChunk chunk in lod.Chunks)
        {
            int count = chunk.NumRigidVertices + chunk.NumSoftVertices;
            for (int v = 0; v < count; v++)
                chunkOf[chunk.BaseVertexIndex + v] = chunk;
        }

        Vector3[] positions = new Vector3[verts.Length];
        Vector3[] normals = new Vector3[verts.Length];
        Vector4[] tangents = new Vector4[verts.Length];
        Vector2[] uvs = new Vector2[verts.Length];
        for (int v = 0; v < verts.Length; v++)
        {
            positions[v] = UnrealSpace.Position(verts[v].Position);
            normals[v] = SafeNormalize(UnrealSpace.Direction(Unpack(verts[v].TangentZ)));
            uvs[v] = new Vector2(verts[v].UV.X, verts[v].UV.Y);
            // TangentZ.W holds the binormal's sign (0 or 255).
            Vector3 t = UnrealSpace.Direction(Unpack(verts[v].TangentX));
            t = SafeNormalize(t - normals[v] * Vector3.Dot(normals[v], t));
            tangents[v] = new Vector4(t, verts[v].TangentZ.W > 127 ? 1f : -1f);
        }
        float handedness = TangentHandedness(name, indices, positions, uvs, normals, tangents);
        for (int v = 0; v < verts.Length; v++)
            tangents[v].W *= handedness;

        // Converting space mirrors the mesh, which may reverse which side of each triangle
        // faces out. Pick the winding whose face normals agree with the stored vertex normals.
        bool flip = ShouldFlipWinding(indices, positions, normals);
        Console.WriteLine($"{name}: {verts.Length} verts, {indices.Length / 3} tris, {lod.Sections.Length} sections, "
            + $"{(lod.DataTypeSize == 4 ? "32" : "16")}-bit indices, winding {(flip ? "flipped" : "kept")}.");

        VERTEX[] vertexCache = new VERTEX[verts.Length];
        for (int v = 0; v < verts.Length; v++)
        {
            vertexCache[v] = MakeVertex(verts[v], chunkOf[v], positions[v], normals[v], tangents[v], jointOf);
            index?.Add(vertexCache[v], v);
        }

        CheckBindPose(name, vertexCache, skeleton);

        MeshBuilder<VertexPositionNormalTangent, VertexTexture1, VertexJoints4> builder = new MeshBuilder<VertexPositionNormalTangent, VertexTexture1, VertexJoints4>(name);
        foreach (SkelMeshSection section in lod.Sections)
        {
            int materialUIndex = section.MaterialIndex < mesh.Materials.Length ? mesh.Materials[section.MaterialIndex] : 0;
            if (textures.IsHidden(materialUIndex))
                continue;
            PrimitiveBuilder<MaterialBuilder, VertexPositionNormalTangent, VertexTexture1, VertexJoints4> primitive = builder.UsePrimitive(textures.MaterialFor(materialUIndex, $"{name}_mat{section.MaterialIndex}"));
            int triangles = SectionTriangles(name, section, indices.Length);
            for (int t = 0; t < triangles; t++)
            {
                long i = section.BaseIndex + t * 3L;
                VERTEX a = vertexCache[indices[i]];
                VERTEX b = vertexCache[indices[i + 1]];
                VERTEX c = vertexCache[indices[i + 2]];
                if (flip)
                    primitive.AddTriangle(a, c, b);
                else
                    primitive.AddTriangle(a, b, c);
            }
        }
        if (morphTargets != null)
            AddMorphTargets(builder, morphTargets, vertexCache);
        return builder;
    }

    // The targets as glTF morph targets, in order: each moved vertex's position and normal (the
    // game adds weight x delta to both, and the normal is normalized again). Vertices are found
    // by their geometry, which every copy of an ME vertex in the mesh shares.
    private static void AddMorphTargets(MeshBuilder<VertexPositionNormalTangent, VertexTexture1, VertexJoints4> builder,
        List<(string Name, MorphTarget Target)> targets, VERTEX[] vertexCache)
    {
        int moved = 0;
        for (int t = 0; t < targets.Count; t++)
        {
            IMorphTargetBuilder morph = builder.UseMorphTarget(t);
            foreach (MorphTarget.MorphVertex mv in targets[t].Target.MorphLODModels[0].Vertices)
            {
                if (mv.SourceIdx >= vertexCache.Length)
                    continue;
                VertexPositionNormalTangent geometry = vertexCache[mv.SourceIdx].Geometry;
                Vector3 normalDelta = UnrealSpace.Direction(Unpack(mv.TangentZDelta));
                // A packed zero is 127 or 128: half a step either way, not a change.
                normalDelta = new Vector3(Quiet(normalDelta.X), Quiet(normalDelta.Y), Quiet(normalDelta.Z));
                VertexPositionNormalTangent morphed = new VertexPositionNormalTangent(
                    geometry.Position + UnrealSpace.Position(mv.PositionDelta),
                    SafeNormalize(geometry.Normal + normalDelta), geometry.Tangent);
                morph.SetVertex(geometry, morphed);
                moved++;
            }
        }
        Console.WriteLine($"  {targets.Count} morph targets ({moved} vertex moves).");
    }

    // SharpGLTF writes a primitive's targets only up to the last one that moves any of its
    // vertices, and Godot drops a surface with fewer targets than its mesh: every primitive gets
    // the rest as zero targets.
    private static void PadMorphTargets(SharpGLTF.Schema2.ModelRoot model, SharpGLTF.Schema2.Mesh mesh, int count)
    {
        foreach (SharpGLTF.Schema2.MeshPrimitive primitive in mesh.Primitives)
        {
            int vertices = primitive.GetVertexAccessor("POSITION").Count;
            for (int t = primitive.MorphTargetsCount; t < count; t++)
            {
                Dictionary<string, SharpGLTF.Schema2.Accessor> zero = new Dictionary<string, SharpGLTF.Schema2.Accessor>();
                foreach (string attribute in new[] { "POSITION", "NORMAL" })
                {
                    SharpGLTF.Schema2.BufferView view = model.UseBufferView(new byte[vertices * 12]);
                    SharpGLTF.Schema2.Accessor accessor = model.CreateAccessor();
                    accessor.SetVertexData(view, 0, vertices, SharpGLTF.Memory.AttributeFormat.Float3);
                    zero[attribute] = accessor;
                }
                primitive.SetMorphTargetAccessors(t, zero);
            }
        }
    }

    private static float Quiet(float delta) => MathF.Abs(delta) < 0.005f ? 0f : delta;

    // Every target of a MorphTargetSet that fits the mesh (same LOD 0 vertex count), in the
    // set's order.
    private static List<(string Name, MorphTarget Target)> MorphTargets(IMEPackage pcc, string setPath, SkeletalMesh mesh)
    {
        ExportEntry set = FindExport(pcc, setPath, "MorphTargetSet");
        int vertexCount = mesh.LODModels[0].VertexBufferGPUSkin.VertexData.Length;
        List<(string Name, MorphTarget Target)> targets = new List<(string Name, MorphTarget Target)>();
        foreach (ObjectProperty target in set.GetProperties().GetProp<ArrayProperty<ObjectProperty>>("Targets"))
        {
            if (!pcc.TryGetUExport(target.Value, out ExportEntry export))
                continue;
            MorphTarget morph = ObjectBinary.From<MorphTarget>(export);
            if (morph.MorphLODModels.Length == 0 || morph.MorphLODModels[0].NumBaseMeshVerts != vertexCount)
            {
                Console.WriteLine($"  morph target {export.ObjectName.Instanced} skipped: it doesn't fit the mesh.");
                continue;
            }
            targets.Add((export.ObjectName.Instanced, morph));
        }
        return targets;
    }

    // Each target's face-bone offsets, as glTF local translations: target -> bone -> [x, y, z].
    // ME1 adds weight x offset to the bone's local position (MorphFace.cs).
    private static JsonObject MorphBones(IEnumerable<(string Name, MorphTarget Target)> targets)
    {
        JsonObject result = new JsonObject();
        foreach ((string name, MorphTarget target) in targets)
        {
            if (target.BoneOffsets is not { Length: > 0 } offsets || result.ContainsKey(name))
                continue;
            JsonObject bones = new JsonObject();
            foreach (MorphTarget.BoneOffset offset in offsets)
            {
                Vector3 at = UnrealSpace.Position(offset.Offset);
                bones[offset.Bone.Instanced] = new JsonArray(at.X, at.Y, at.Z);
            }
            result[name] = bones;
        }
        return result;
    }

    // A section's triangle count. Some ME1 meshes (the hair HMF_HIR_Cte_MDL in the Wards' pawns)
    // read with junk in the count's high bits (331249 = 0x50DF1 for 3569 = 0xDF1 triangles), which
    // runs past the index buffer; their low 16 bits are the real count.
    internal static int SectionTriangles(string name, SkelMeshSection section, int indexCount)
    {
        long available = (indexCount - (long)section.BaseIndex) / 3;
        if (section.NumTriangles <= available)
            return section.NumTriangles;
        int low = section.NumTriangles & 0xFFFF;
        int count = low <= available ? low : (int)Math.Max(available, 0);
        Console.WriteLine($"  {name}: section at index {section.BaseIndex} claims {section.NumTriangles} triangles, more than the buffer holds; using {count}.");
        return count;
    }

    // LEX keeps the index buffer as ushorts; with 4-byte indices each index is a (low, high) pair.
    internal static uint[] ReadIndices(StaticLODModel lod)
    {
        ushort[] raw = lod.IndexBuffer;
        if (lod.DataTypeSize != 4)
            return raw.Select(i => (uint)i).ToArray();
        uint[] result = new uint[raw.Length / 2];
        for (int i = 0; i < result.Length; i++)
            result[i] = raw[i * 2] | ((uint)raw[i * 2 + 1] << 16);
        return result;
    }

    private static VERTEX MakeVertex(GPUSkinVertex v, SkelMeshChunk chunk, Vector3 position, Vector3 normal, Vector4 tangent, int[] jointOf)
    {
        List<(int Joint, float Weight)> influences = new List<(int Joint, float Weight)>(4);
        for (int k = 0; k < 4; k++)
        {
            byte weight = v.InfluenceWeights[k];
            if (weight == 0 || chunk == null)
                continue;
            int meshBone = chunk.BoneMap[v.InfluenceBones[k]];
            influences.Add((jointOf[meshBone], weight / 255f));
        }
        float total = influences.Sum(x => x.Weight);
        (int, float)[] bindings = total > 0f
            ? influences.Select(x => (x.Joint, x.Weight / total)).ToArray()
            : [(0, 1f)];

        // UE3 UVs are top-left origin, which is also glTF's convention.
        return new VERTEX(
            new VertexPositionNormalTangent(position, normal, tangent),
            new VertexTexture1(new Vector2(v.UV.X, v.UV.Y)),
            new VertexJoints4(bindings));
    }

    // PackedNormal bytes map 0..255 onto -1..1.
    internal static Vector3 Unpack(PackedNormal n) =>
        new Vector3(n.X / 127.5f - 1f, n.Y / 127.5f - 1f, n.Z / 127.5f - 1f);

    internal static Vector3 SafeNormalize(Vector3 v) =>
        v.LengthSquared() > 1e-8f ? Vector3.Normalize(v) : Vector3.UnitY;

    internal static bool ShouldFlipWinding(uint[] indices, Vector3[] positions, Vector3[] normals)
    {
        double agreement = 0;
        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            Vector3 a = positions[indices[i]], b = positions[indices[i + 1]], c = positions[indices[i + 2]];
            Vector3 stored = normals[indices[i]] + normals[indices[i + 1]] + normals[indices[i + 2]];
            agreement += Vector3.Dot(Vector3.Cross(b - a, c - a), stored);
        }
        // glTF front faces are counter-clockwise, so a CCW face normal should match the stored one.
        return agreement < 0;
    }

    // The sign glTF tangents need. glTF's bitangent is cross(normal, tangent) * w and points
    // up the texture (toward -V), as the green channel does once MaterialBaker flips it from
    // Unreal's DirectX convention. Converting space mirrors the mesh, so the mesh's own signs
    // may all need flipping; the UVs decide. Also logs which way Unreal's binormals pointed
    // (+V means DirectX-style normal maps, which is what the green flip assumes).
    private static float TangentHandedness(string name, uint[] indices, Vector3[] positions, Vector2[] uvs,
        Vector3[] normals, Vector4[] tangents)
    {
        double agreement = 0;
        int agree = 0, total = 0;
        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            uint a = indices[i], b = indices[i + 1], c = indices[i + 2];
            Vector3 e1 = positions[b] - positions[a], e2 = positions[c] - positions[a];
            Vector2 d1 = uvs[b] - uvs[a], d2 = uvs[c] - uvs[a];
            float det = d1.X * d2.Y - d2.X * d1.Y;
            if (MathF.Abs(det) < 1e-12f)
                continue;
            Vector3 dPdv = (e2 * d1.X - e1 * d2.X) / det;
            Vector3 bitangent = Vector3.Cross(normals[a], new Vector3(tangents[a].X, tangents[a].Y, tangents[a].Z)) * tangents[a].W;
            float dot = Vector3.Dot(bitangent, -dPdv);
            agreement += dot;
            total++;
            if (dot > 0)
                agree++;
        }
        float sign = agreement >= 0 ? 1f : -1f;
        if (total > 0)
            Console.WriteLine($"  tangents: signs {(sign > 0 ? "kept" : "flipped")}, {100.0 * (sign > 0 ? agree : total - agree) / total:F0}% of faces agree; "
                + $"Unreal binormals point {(sign > 0 ? "+" : "-")}V.");
        return sign;
    }

    // Sanity check on the bone convention: in the bind pose, vertices driven almost entirely by
    // one bone should sit near that bone. A few centimetres is healthy; a wrong rotation
    // convention puts limbs tens of centimetres off.
    private static void CheckBindPose(string name, VERTEX[] verts, MergedSkeleton skeleton)
    {
        Dictionary<int, (Vector3 Sum, int Count)> sums = new Dictionary<int, (Vector3 Sum, int Count)>();
        foreach (VERTEX v in verts)
        {
            (int joint, float weight) = v.Skinning.GetBinding(0);
            if (weight < 0.9f)
                continue;
            sums.TryGetValue(joint, out (Vector3 Sum, int Count) s);
            sums[joint] = (s.Sum + v.Geometry.Position, s.Count + 1);
        }
        List<(string Bone, float Gap)> gaps = sums.Where(kv => kv.Value.Count >= 10)
            .Select(kv => (Bone: skeleton.Bones[kv.Key].Name,
                           Gap: Vector3.Distance(kv.Value.Sum / kv.Value.Count, skeleton.BindWorldPosition(kv.Key))))
            .OrderByDescending(x => x.Gap)
            .ToList();
        if (gaps.Count > 0)
            Console.WriteLine($"  bind check: bone-to-skin gap avg {gaps.Average(g => g.Gap) * 100:F1} cm over {gaps.Count} bones; "
                + $"worst {gaps[0].Bone} {gaps[0].Gap * 100:F1} cm.");
    }
}
