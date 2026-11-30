using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;

namespace LexExport;

// The curated character creator's harvest: every BioMorphFace in the level packages of LE1,
// LE2, and LE3, with what references it and the colors it carries, written to heads.json for
// culling (contact sheets) and later chunks (head export, swatches).
//
//   heads <out.json> [--games ME1,ME2,ME3] [--glob <game>=<pattern>,...] [--only <package glob>]
//
// Each game's faces are held differently:
//   LE1  a pawn type (BioPawnChallengeScaledType) has m_oMorphFace; BioPawns reach it through
//        their behavior's m_oActorType; named ones have the type's ActorGameNameStrRef
//   LE2  actors (SFXSkeletalMeshActorMAT, BioPawn archetypes, BioPawnType) have MorphHead or
//        m_oMorphFace
//   LE3  SFXStuntActor archetypes have MorphHead (their HeadSMC's instances hold more colors),
//        and the "Deco" crowds get theirs from Kismet (SFXSeqAct_SetMorphHead)
//
// A face is one entry per path and content (a face cooked into many packages is read once).
// Its users are listed with their tags, names, and the colors their own materials and type
// override carry; an existing file's hand-kept "exclude" list is kept.
//
// Quarians (no morph faces) are collected as "suits": actors whose body mesh is a QRN_ one.
public partial class LevelBuilder
{
    private static readonly Dictionary<string, string> DefaultHeadGlobs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ME1"] = "BIOA_*.pcc",
        ["ME2"] = "BioD_*.pcc",
        ["ME3"] = "BioD_*.pcc",
    };

    private sealed class HarvestedFace
    {
        public string Game, Path, Package, Signature;
        public JsonObject Data;
        // Users by path, merged across packages.
        public Dictionary<string, JsonObject> Users = new(StringComparer.OrdinalIgnoreCase);
    }

    public static int RunHeads(string outPath, string[] args)
    {
        List<string> games = new List<string> { "ME1", "ME2", "ME3" };
        Dictionary<string, string> globs = new Dictionary<string, string>(DefaultHeadGlobs, StringComparer.OrdinalIgnoreCase);
        string only = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--games" && i + 1 < args.Length)
                games = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(g => g.ToUpperInvariant()).ToList();
            else if (args[i] == "--glob" && i + 1 < args.Length)
            {
                foreach (string pair in args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    string[] parts = pair.Split('=', 2);
                    globs[parts[0]] = parts[1];
                }
            }
            else if (args[i] == "--only" && i + 1 < args.Length)
                only = args[++i];
        }

        List<(string Game, string File)> files = new List<(string Game, string File)>();
        foreach (string game in games)
        {
            string folder = System.IO.Path.GetDirectoryName(Program.ResolvePackage($"{game}/x.pcc"))!;
            foreach (string file in Directory.GetFiles(folder, globs[game]).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                string name = System.IO.Path.GetFileName(file);
                if (name.Contains("_LOC_", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (only != null && !FileSystemName.MatchesSimpleExpression(only, name, ignoreCase: true))
                    continue;
                files.Add((game, file));
            }
        }
        Console.WriteLine($"Scanning {files.Count} packages ({string.Join(", ", games)}) for morph faces...");

        // Faces by game and path; a path whose content differs between packages gets one entry
        // per content.
        ConcurrentDictionary<string, List<HarvestedFace>> faces = new ConcurrentDictionary<string, List<HarvestedFace>>(StringComparer.OrdinalIgnoreCase);
        ConcurrentDictionary<string, JsonObject> suits = new ConcurrentDictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        ConcurrentDictionary<string, int> plainHeads = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int scanned = 0, withFaces = 0, failed = 0;
        System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();

        Parallel.ForEach(files, ParallelLimits.Options, entry =>
        {
            try
            {
                // The tables alone say whether the package holds a face or a quarian; only then
                // is it opened whole.
                bool interesting;
                using (IMEPackage tables = MEPackageHandler.UnsafePartialLoad(entry.File, _ => false))
                {
                    interesting = tables.Exports.Any(e => e.ClassName == "BioMorphFace")
                        || tables.Exports.Any(e => e.ClassName == "SkeletalMesh" && e.ObjectName.Name.StartsWith("QRN_", StringComparison.OrdinalIgnoreCase));
                }
                if (interesting)
                {
                    using IMEPackage pcc = MEPackageHandler.OpenMEPackage(entry.File);
                    if (HarvestPackage(entry.Game, pcc, faces, suits, plainHeads))
                        Interlocked.Increment(ref withFaces);
                }
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref failed);
                Console.Error.WriteLine($"  skipped {System.IO.Path.GetFileName(entry.File)}: {ex.Message}");
            }
            int done = Interlocked.Increment(ref scanned);
            if (done % 200 == 0)
                Console.WriteLine($"  {done}/{files.Count} packages, {faces.Values.Sum(l => l.Count)} faces, {clock.Elapsed.TotalSeconds:F0} s");
        });

        WriteHeads(outPath, faces, suits);
        Console.WriteLine($"Scanned {scanned} packages in {clock.Elapsed.TotalSeconds:F0} s: {withFaces} with faces, {failed} failed.");
        foreach (IGrouping<string, HarvestedFace> game in faces.Values.SelectMany(l => l).GroupBy(f => f.Game).OrderBy(g => g.Key))
        {
            string bySpecies = string.Join(", ", game.GroupBy(f => f.Data["species"]!.GetValue<string>()).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}"));
            Console.WriteLine($"  {game.Key}: {game.Count()} faces ({bySpecies}); {game.Count(f => f.Users.Count == 0)} with no user found, "
                + $"{game.Count(f => f.Users.Values.Any(u => u["name"] != null))} with a named user");
        }
        string shapes = string.Join(", ", faces.Values.SelectMany(l => l).GroupBy(f => f.Data["species"]!.GetValue<string>()).OrderBy(g => g.Key)
            .Select(g => $"{g.Key} {g.Select(f => f.Data["shape"]!.GetValue<string>()).Distinct().Count()}"));
        Console.WriteLine($"  Distinct shapes (colors aside): {shapes}.");
        Console.WriteLine($"  Quarian suits: {suits.Count}.");
        if (!plainHeads.IsEmpty)
            Console.WriteLine($"  Heads without a morph face (not harvested): {string.Join(", ", plainHeads.OrderByDescending(p => p.Value).Select(p => $"{p.Key} x{p.Value}"))}");
        return 0;
    }

    // One package's faces and their users; true when it has any face.
    private static bool HarvestPackage(string game, IMEPackage pcc, ConcurrentDictionary<string, List<HarvestedFace>> faces,
        ConcurrentDictionary<string, JsonObject> suits, ConcurrentDictionary<string, int> plainHeads)
    {
        string package = Program.GameRelative(pcc.FilePath);
        Func<int, string> talk = game == "ME1" ? id => Me1Talk.Text(pcc, id) : ConversationCommand.TalkText(pcc, out _);

        // This package's faces, by export index.
        Dictionary<int, HarvestedFace> local = new Dictionary<int, HarvestedFace>();
        foreach (ExportEntry export in pcc.Exports.Where(e => e.ClassName == "BioMorphFace"))
        {
            JsonObject data = ReadFace(pcc, export, out string signature);
            HarvestedFace face = new HarvestedFace { Game = game, Path = export.InstancedFullPath, Package = package, Signature = signature, Data = data };
            List<HarvestedFace> list = faces.GetOrAdd($"{game}|{face.Path}", _ => new List<HarvestedFace>());
            lock (list)
            {
                HarvestedFace same = list.FirstOrDefault(f => f.Signature == signature);
                if (same == null)
                    list.Add(face);
                else
                {
                    // Packages are scanned in parallel: the first by name keeps the face, so
                    // every harvest writes the same file.
                    if (string.Compare(package, same.Package, StringComparison.OrdinalIgnoreCase) < 0)
                        same.Package = package;
                    face = same;
                }
            }
            local[export.UIndex] = face;
        }

        // Its users: whatever holds it in a property, and LE1's pawns through their types.
        foreach (ExportEntry export in pcc.Exports)
        {
            string className = export.ClassName;
            bool candidate = className.Contains("Pawn") || className.Contains("Stunt") || className.Contains("SkeletalMeshActor")
                || className.Contains("MorphHead") || className.EndsWith("Type");
            if (!candidate || className.Contains("Component"))
                continue;
            PropertyCollection props = export.GetProperties();
            int faceIndex = props.GetProp<ObjectProperty>("MorphHead")?.Value ?? props.GetProp<ObjectProperty>("m_oMorphFace")?.Value ?? 0;
            ExportEntry type = null;
            // A BioPawn (LE1) wears its actor type's face.
            if (faceIndex == 0 && className == "BioPawn")
            {
                type = ActorType(pcc, export);
                faceIndex = type?.GetProperties().GetProp<ObjectProperty>("m_oMorphFace")?.Value ?? 0;
            }
            if (!local.TryGetValue(faceIndex, out HarvestedFace face))
            {
                // Quarians and plain (unmorphed) heads, for the log and the suits.
                if (faceIndex == 0)
                    NoteUnmorphed(pcc, export, package, suits, plainHeads);
                continue;
            }

            JsonObject user = new JsonObject { ["class"] = className, ["package"] = package };
            string tag = InheritedProp<NameProperty>(export, "Tag")?.Value.Instanced;
            if (!string.IsNullOrEmpty(tag) && tag != "None")
                user["tag"] = tag;
            if (className.Contains("MorphHead"))
                user["sequence"] = (export.Parent as ExportEntry)?.ObjectName.Instanced;
            // Named characters: the actor's own name, else its type's.
            ExportEntry named = type ?? export;
            int nameId = InheritedProp<StringRefProperty>(export, "ActorGameNameStrRef")?.Value
                ?? InheritedProp<StringRefProperty>(named, "ActorGameNameStrRef")?.Value ?? 0;
            if (nameId > 0 && talk(nameId)?.Trim().Trim('"') is string name && name.Length > 0)
                user["name"] = name;
            // The type's override (LE1 and LE2 pawn types; for a pawn, its type's).
            ExportEntry overrideOwner = type ?? (className.EndsWith("Type") ? export : null);
            if (overrideOwner != null && pcc.TryGetUExport(overrideOwner.GetProperties().GetProp<ObjectProperty>("m_oMaterialOverrides")?.Value ?? 0, out ExportEntry typeOverride)
                && OverrideValues(pcc, typeOverride) is JsonObject { Count: > 0 } typeValues)
                user["type_override"] = typeValues;
            // The head component's own instances (LE1 pawns, LE2/LE3 actors).
            int headComponent = InheritedProp<ObjectProperty>(export, "m_oHeadMesh")?.Value ?? InheritedProp<ObjectProperty>(export, "HeadMesh")?.Value ?? 0;
            if (pcc.TryGetUExport(headComponent, out ExportEntry head) && ComponentMaterials(pcc, head) is JsonArray materials)
                user["head_materials"] = materials;
            int hairComponent = InheritedProp<ObjectProperty>(export, "m_oHairMesh")?.Value ?? InheritedProp<ObjectProperty>(export, "HairMesh")?.Value ?? 0;
            if (pcc.TryGetUExport(hairComponent, out ExportEntry hair) && pcc.GetEntry(InheritedProp<ObjectProperty>(hair, "SkeletalMesh")?.Value ?? 0) is IEntry hairMesh)
                user["hair"] = hairMesh.InstancedFullPath;

            lock (face.Users)
                face.Users.TryAdd($"{package}|{export.InstancedFullPath}", user.Also(u => u["path"] = export.InstancedFullPath));
        }
        return local.Count > 0;
    }

    // A face's own data: base head, hair, slider count, and its override's colors, scalars, and
    // textures. The signature is what tells two cooked copies of one path apart.
    private static JsonObject ReadFace(IMEPackage pcc, ExportEntry export, out string signature)
    {
        PropertyCollection props = export.GetProperties();
        string baseHead = pcc.GetEntry(props.GetProp<ObjectProperty>("m_oBaseHead")?.Value ?? 0)?.InstancedFullPath;
        string hair = pcc.GetEntry(props.GetProp<ObjectProperty>("m_oHairMesh")?.Value ?? 0)?.InstancedFullPath;
        ArrayProperty<StructProperty> features = props.GetProp<ArrayProperty<StructProperty>>("m_aMorphFeatures");
        // Humans carry their sex beside the species (human_male -> human, male).
        string species = baseHead != null ? HeadSpecies(baseHead.Split('.').Last()) : "unknown";
        JsonObject data = new JsonObject { ["species"] = species };
        if (species is "human_male" or "human_female")
        {
            data["species"] = "human";
            data["sex"] = species[6..];
        }
        data["base_head"] = baseHead;
        if (hair != null)
            data["hair"] = hair;
        data["features"] = features?.Count ?? 0;
        // The stored vertices too: some faces (LE2's vorcha) have no sliders, only their shape.
        StringBuilder text = new StringBuilder(baseHead).Append('|').Append(hair)
            .Append('|').Append(Convert.ToHexString(SHA256.HashData(export.GetBinaryData())));
        foreach (StructProperty feature in features ?? Enumerable.Empty<StructProperty>())
            text.Append('|').Append(feature.GetProp<NameProperty>("sFeatureName")?.Value.Instanced).Append('=').Append(feature.GetProp<FloatProperty>("Offset")?.Value.ToString("R"));
        // The face bones' final places belong to the shape too (MorphFace.cs).
        foreach (StructProperty bone in props.GetProp<ArrayProperty<StructProperty>>("m_aFinalSkeleton") ?? Enumerable.Empty<StructProperty>())
            text.Append('|').Append(string.Join(",", bone.Properties.Select(p => PropertyText(pcc, p))));
        // Its shape, colors aside: the creator offers one head per shape (colors are their own
        // pickers), and the others still feed the swatches.
        data["shape"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..8].ToLowerInvariant();
        if (pcc.TryGetUExport(props.GetProp<ObjectProperty>("m_oMaterialOverrides")?.Value ?? 0, out ExportEntry faceOverride))
        {
            data["override"] = OverrideValues(pcc, faceOverride);
            text.Append("|override:").Append(data["override"]!.ToJsonString());
        }
        signature = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..16];
        return data;
    }

    // A BioMaterialOverride as { colors: { name: [r, g, b, a] }, scalars: { name: v }, textures: { name: path } }.
    private static JsonObject OverrideValues(IMEPackage pcc, ExportEntry materialOverride)
    {
        PropertyCollection props = materialOverride.GetProperties();
        JsonObject colors = new JsonObject(), scalars = new JsonObject(), textures = new JsonObject();
        foreach (StructProperty entry in props.GetProp<ArrayProperty<StructProperty>>("m_aColorOverrides") ?? Enumerable.Empty<StructProperty>())
        {
            if (entry.GetProp<NameProperty>("nName")?.Value.Instanced is string name)
                colors[name] = ColorArray(entry.GetProp<StructProperty>("cValue"));
        }
        foreach (StructProperty entry in props.GetProp<ArrayProperty<StructProperty>>("m_aScalarOverrides") ?? Enumerable.Empty<StructProperty>())
        {
            if (entry.GetProp<NameProperty>("nName")?.Value.Instanced is string name)
                scalars[name] = entry.GetProp<FloatProperty>("sValue")?.Value ?? 0f;
        }
        foreach (StructProperty entry in props.GetProp<ArrayProperty<StructProperty>>("m_aTextureOverrides") ?? Enumerable.Empty<StructProperty>())
        {
            if (entry.GetProp<NameProperty>("nName")?.Value.Instanced is string name)
                textures[name] = pcc.GetEntry(entry.GetProp<ObjectProperty>("m_pTexture")?.Value ?? 0)?.InstancedFullPath;
        }
        JsonObject result = new JsonObject();
        if (colors.Count > 0)
            result["colors"] = colors;
        if (scalars.Count > 0)
            result["scalars"] = scalars;
        if (textures.Count > 0)
            result["textures"] = textures;
        return result;
    }

    // A skeletal mesh component's material instances (its own, else its archetype's), each as
    // its path, its parent chain's end, and its parameters merged down the chain (the child's
    // values win). Null when it sets none.
    private static JsonArray ComponentMaterials(IMEPackage pcc, ExportEntry component)
    {
        List<int> materials = InheritedProp<ArrayProperty<ObjectProperty>>(component, "Materials")?.Select(m => m.Value).ToList() ?? new List<int>();
        // LE2's SFXSkeletalMeshActorMAT makes its instances at run time: they're cooked as the
        // component's children, with the component's list left empty (MeshCommand's
        // --morph-mat places them on the slots their parents fill).
        if (materials.Count == 0)
            materials = pcc.Exports.Where(e => e.idxLink == component.UIndex && e.ClassName == "MaterialInstanceConstant").Select(e => e.UIndex).ToList();
        if (materials.Count == 0)
            return null;
        JsonArray result = new JsonArray();
        foreach (int index in materials)
        {
            if (index == 0)
            {
                result.Add(null);
                continue;
            }
            JsonObject vectors = new JsonObject(), scalars = new JsonObject(), textures = new JsonObject();
            IEntry entry = pcc.GetEntry(index);
            string parent = null;
            // Walks the instance and its parents while they're exports here; the first value of
            // each parameter found wins (the child's).
            for (IEntry at = entry; at is ExportEntry e && e.ClassName != "Material"; at = pcc.GetEntry(e.GetProperties().GetProp<ObjectProperty>("Parent")?.Value ?? 0))
            {
                PropertyCollection props = e.GetProperties();
                foreach (StructProperty p in props.GetProp<ArrayProperty<StructProperty>>("VectorParameterValues") ?? Enumerable.Empty<StructProperty>())
                {
                    if (p.GetProp<NameProperty>("ParameterName")?.Value.Instanced is string name && !vectors.ContainsKey(name))
                        vectors[name] = ColorArray(p.GetProp<StructProperty>("ParameterValue"));
                }
                foreach (StructProperty p in props.GetProp<ArrayProperty<StructProperty>>("ScalarParameterValues") ?? Enumerable.Empty<StructProperty>())
                {
                    if (p.GetProp<NameProperty>("ParameterName")?.Value.Instanced is string name && !scalars.ContainsKey(name))
                        scalars[name] = p.GetProp<FloatProperty>("ParameterValue")?.Value ?? 0f;
                }
                foreach (StructProperty p in props.GetProp<ArrayProperty<StructProperty>>("TextureParameterValues") ?? Enumerable.Empty<StructProperty>())
                {
                    if (p.GetProp<NameProperty>("ParameterName")?.Value.Instanced is string name && !textures.ContainsKey(name))
                        textures[name] = pcc.GetEntry(p.GetProp<ObjectProperty>("ParameterValue")?.Value ?? 0)?.InstancedFullPath;
                }
                parent = pcc.GetEntry(props.GetProp<ObjectProperty>("Parent")?.Value ?? 0)?.InstancedFullPath;
            }
            JsonObject item = new JsonObject { ["material"] = entry?.InstancedFullPath, ["base"] = parent };
            if (vectors.Count > 0)
                item["vectors"] = vectors;
            if (scalars.Count > 0)
                item["scalars"] = scalars;
            if (textures.Count > 0)
                item["textures"] = textures;
            result.Add(item);
        }
        return result;
    }

    private static JsonArray ColorArray(StructProperty color) => new JsonArray(
        color?.GetProp<FloatProperty>("R")?.Value ?? 0f, color?.GetProp<FloatProperty>("G")?.Value ?? 0f,
        color?.GetProp<FloatProperty>("B")?.Value ?? 0f, color?.GetProp<FloatProperty>("A")?.Value ?? 1f);

    // An actor without a morph face: a quarian goes in the suits (by body mesh and material
    // signature), any other head mesh is only counted.
    private static void NoteUnmorphed(IMEPackage pcc, ExportEntry actor, string package, ConcurrentDictionary<string, JsonObject> suits,
        ConcurrentDictionary<string, int> plainHeads)
    {
        int bodyComponent = InheritedProp<ObjectProperty>(actor, "BodyMesh")?.Value ?? InheritedProp<ObjectProperty>(actor, "Mesh")?.Value ?? 0;
        if (!pcc.TryGetUExport(bodyComponent, out ExportEntry body) || pcc.GetEntry(InheritedProp<ObjectProperty>(body, "SkeletalMesh")?.Value ?? 0) is not IEntry bodyMesh)
            return;
        int headComponent = InheritedProp<ObjectProperty>(actor, "m_oHeadMesh")?.Value ?? InheritedProp<ObjectProperty>(actor, "HeadMesh")?.Value ?? 0;
        IEntry headMesh = pcc.TryGetUExport(headComponent, out ExportEntry head) ? pcc.GetEntry(InheritedProp<ObjectProperty>(head, "SkeletalMesh")?.Value ?? 0) : null;
        if (bodyMesh.ObjectName.Name.StartsWith("QRN_", StringComparison.OrdinalIgnoreCase))
        {
            JsonArray materials = ComponentMaterials(pcc, body);
            JsonArray headMaterials = head != null ? ComponentMaterials(pcc, head) : null;
            string key = $"{bodyMesh.InstancedFullPath}|{headMesh?.InstancedFullPath}|{materials?.ToJsonString()}|{headMaterials?.ToJsonString()}";
            JsonObject suit = new JsonObject
            {
                ["body"] = bodyMesh.InstancedFullPath,
                ["package"] = package,
                ["actor"] = actor.InstancedFullPath,
            };
            string tag = InheritedProp<NameProperty>(actor, "Tag")?.Value.Instanced;
            if (!string.IsNullOrEmpty(tag) && tag != "None")
                suit["tag"] = tag;
            if (headMesh != null)
                suit["head"] = headMesh.InstancedFullPath;
            if (materials != null)
                suit["materials"] = materials;
            if (headMaterials != null)
                suit["head_materials"] = headMaterials;
            suits.TryAdd(key, suit);
        }
        else if (headMesh != null)
            plainHeads.AddOrUpdate(headMesh.ObjectName.Instanced, 1, (_, n) => n + 1);
    }

    // Two files: heads.json, what is safe to commit (ids, paths, users, and the two lists kept
    // by hand, read back from the existing file: "exclude", head and suit ids culled by eye,
    // and "proper_names", the names of real characters), one head or suit per line so it diffs
    // well; and heads.values.json beside it (gitignored, regenerated), the colors, scalars, and
    // textures by the same ids: each face's override, and per user its type override, head
    // material parameters, and hair. A head worn by a real character (a user named in
    // proper_names, or tagged hench_*: a squadmate) carries "named" with the reason, and the
    // creator leaves it out like an excluded one.
    private static readonly string[] ValueFields = ["override", "type_override", "head_materials", "materials"];

    private static void WriteHeads(string outPath, ConcurrentDictionary<string, List<HarvestedFace>> faces, ConcurrentDictionary<string, JsonObject> suits)
    {
        List<string> exclude = new List<string>();
        HashSet<string> properNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(outPath) && JsonNode.Parse(File.ReadAllText(outPath)) is JsonObject existing)
        {
            if (existing["exclude"] is JsonArray kept)
                exclude.AddRange(kept.Select(n => n?.GetValue<string>()).Where(n => n != null));
            if (existing["proper_names"] is JsonArray names)
                properNames.UnionWith(names.Select(n => n?.GetValue<string>()).Where(n => n != null));
        }

        // The same face cooked under another path (a crowd's faces copied per area) is one head:
        // the first path keeps it, the others become its aliases.
        List<HarvestedFace> ordered = faces.Values.SelectMany(l => l)
            .OrderBy(f => f.Data["species"]!.GetValue<string>(), StringComparer.Ordinal)
            .ThenBy(f => f.Data["sex"]?.GetValue<string>() ?? "", StringComparer.Ordinal)
            .ThenBy(f => f.Game, StringComparer.Ordinal)
            .ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.Package, StringComparer.OrdinalIgnoreCase)
            .ToList();
        Dictionary<string, HarvestedFace> bySignature = new Dictionary<string, HarvestedFace>();
        Dictionary<HarvestedFace, List<HarvestedFace>> aliases = new Dictionary<HarvestedFace, List<HarvestedFace>>();
        foreach (HarvestedFace face in ordered)
        {
            if (bySignature.TryGetValue(face.Signature, out HarvestedFace first))
                aliases[first].Add(face);
            else
            {
                bySignature[face.Signature] = face;
                aliases[face] = new List<HarvestedFace>();
            }
        }

        HashSet<string> ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<JsonObject> heads = new List<JsonObject>();
        JsonObject headValues = new JsonObject();
        int named = 0;
        foreach ((HarvestedFace face, List<HarvestedFace> others) in aliases)
        {
            // <species>_<game>_<face name>_<4 hex of the path>: stable across harvests, short.
            string species = face.Data["species"]!.GetValue<string>();
            string pathHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{face.Game}|{face.Path}")))[..4].ToLowerInvariant();
            string id = UniqueId(ids, $"{species}_{face.Game.ToLowerInvariant()}_{Slug(face.Path.Split('.').Last())}_{pathHash}");
            JsonObject head = new JsonObject
            {
                ["id"] = id,
                ["game"] = face.Game,
                ["face"] = face.Path,
                ["package"] = face.Package,
            };
            JsonObject values = new JsonObject();
            foreach (KeyValuePair<string, JsonNode> field in face.Data)
                (ValueFields.Contains(field.Key) ? values : head)[field.Key] = field.Value?.DeepClone();
            if (others.Count > 0)
                head["aliases"] = new JsonArray(others.Select(o => (JsonNode)JsonValue.Create($"{o.Path} [{o.Package}]")).ToArray());
            JsonArray users = new JsonArray();
            JsonArray userValues = new JsonArray();
            foreach (JsonObject user in others.Prepend(face).SelectMany(f => f.Users.OrderBy(u => u.Key, StringComparer.OrdinalIgnoreCase)).Select(u => u.Value))
            {
                (JsonObject lean, JsonObject full) = SplitValues(user);
                // A user in the head's own package needn't repeat it.
                if (lean["package"]?.GetValue<string>() == face.Package)
                    lean.Remove("package");
                users.Add(lean);
                full["path"] = user["path"]!.DeepClone();
                userValues.Add(full);
            }
            string reason = users.OfType<JsonObject>().Select(u => u["name"]?.GetValue<string>()).FirstOrDefault(n => n != null && properNames.Contains(n)) is string name
                ? name
                : users.OfType<JsonObject>().Select(u => u["tag"]?.GetValue<string>()).FirstOrDefault(t => t != null && t.StartsWith("hench_", StringComparison.OrdinalIgnoreCase)) is string tag
                    ? $"tag {tag}"
                    : null;
            if (reason != null)
            {
                head["named"] = reason;
                named++;
            }
            head["users"] = users;
            values["users"] = userValues;
            heads.Add(head);
            headValues[id] = values;
        }

        List<JsonObject> suitList = new List<JsonObject>();
        JsonObject suitValues = new JsonObject();
        HashSet<string> suitIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonObject suit in suits.Values.OrderBy(s => s["body"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s["package"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s["actor"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase))
        {
            string id = UniqueId(suitIds, $"quarian_{Slug(suit["body"]!.GetValue<string>().Split('.').Last())}");
            (JsonObject lean, JsonObject full) = SplitValues(suit);
            JsonObject item = new JsonObject { ["id"] = id };
            foreach (KeyValuePair<string, JsonNode> field in lean)
                item[field.Key] = field.Value?.DeepClone();
            suitList.Add(item);
            suitValues[id] = full;
        }

        // Hand-laid out: the two hand-kept lists one entry per line, every head and suit compact on
        // its own line.
        StringBuilder text = new StringBuilder("{\n  \"version\": 1,\n");
        void AppendStrings(string name, IEnumerable<string> items)
        {
            List<string> list = items.ToList();
            text.Append($"  \"{name}\": [");
            text.Append(string.Join(",", list.Select(e => "\n    " + JsonValue.Create(e)!.ToJsonString())));
            text.Append(list.Count > 0 ? "\n  ],\n" : "],\n");
        }
        AppendStrings("exclude", exclude);
        AppendStrings("proper_names", properNames.Order(StringComparer.OrdinalIgnoreCase));
        void AppendList(string name, List<JsonObject> items, bool last)
        {
            text.Append($"  \"{name}\": [");
            text.Append(string.Join(",", items.Select(i => "\n    " + i.ToJsonString())));
            text.Append(items.Count > 0 ? "\n  ]" : "]").Append(last ? "\n" : ",\n");
        }
        AppendList("heads", heads, false);
        AppendList("suits", suitList, true);
        text.Append("}\n");

        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(outPath))!);
        OutputFiles.Update(outPath, _ => text.ToString());
        string valuesPath = System.IO.Path.ChangeExtension(outPath, ".values.json");
        JsonObject valuesFile = new JsonObject { ["version"] = 1, ["heads"] = headValues, ["suits"] = suitValues };
        OutputFiles.Update(valuesPath, _ => valuesFile.ToJsonString());
        Console.WriteLine($"Wrote {outPath}: {heads.Count} heads ({named} named, {aliases.Values.Sum(a => a.Count)} aliases merged), {suitList.Count} suits, {exclude.Count} excluded; their values in {System.IO.Path.GetFileName(valuesPath)}.");
    }

    // An object's fields split into the committed ones and the values (ValueFields).
    private static (JsonObject Lean, JsonObject Values) SplitValues(JsonObject source)
    {
        JsonObject lean = new JsonObject(), values = new JsonObject();
        foreach (KeyValuePair<string, JsonNode> field in source)
            (ValueFields.Contains(field.Key) ? values : lean)[field.Key] = field.Value?.DeepClone();
        return (lean, values);
    }

    // SpeciesOf, with the species only LE2 and LE3 faces add (the level exports keep their
    // prefixes as they are).
    private static string HeadSpecies(string meshName) => SpeciesOf(meshName) switch
    {
        "bat" => "batarian",
        "aln" => "vorcha",
        "drl" => "drell",
        string other => other,
    };

    private static string Slug(string path) => Regex.Replace(path.ToLowerInvariant(), "[^a-z0-9]+", "_").Trim('_');

    private static string UniqueId(HashSet<string> ids, string id)
    {
        string unique = id;
        for (int n = 2; !ids.Add(unique); n++)
            unique = $"{id}_{n}";
        return unique;
    }
}

internal static class JsonExtensions
{
    // Runs an action on a node and returns it, for building one inline.
    public static T Also<T>(this T node, Action<T> action) where T : JsonNode
    {
        action(node);
        return node;
    }
}
