using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;

namespace LexExport;

// The casual clothes survey (inventory chunk 5b): every body an NPC wears in the level packages
// of LE1, LE2 (base game and DLC), and LE3, with who wears it, written to one JSON file for the
// per-frame contact sheets.
//
//   clothes <out.json> [--games ME1,ME2,ME3] [--only <package glob>] [--background]
//
// Each game dresses its NPCs differently:
//   LE1  the body is picked at run time from the pawn type's appearance settings
//        (Bio_Appr_Character_Body_Settings: m_eArmorType, m_nModelVariant = the mesh letter,
//        m_nMaterialConfig n = the _MAT_<n+1><letter> instance), on a pawn type or a placed
//        BioPawn; the species comes from the type's m_oAppearance
//   LE2/LE3  actors and archetypes carry a SkeletalMeshComponent whose SkeletalMesh is the body
//        (BodyMesh or Mesh), with the component's own material instances
//
// A wearer is named when its (or its type's) ActorGameNameStrRef reads as a name in
// heads.json's "proper_names" list, or its tag starts hench_; roles ("Patron") aren't names.
public partial class LevelBuilder
{
    private static readonly Regex BodyMeshName = new Regex(@"^(HMM|HMF|ASA|TUR|KRO|SAL|QRN|BAT|VOR|ELC|HAN|DRL)_(ARM|BDY)_", RegexOptions.IgnoreCase);

    private static readonly Dictionary<string, string> ArmorKinds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["ARMOR_TYPE_CLOTHING"] = "CTH", ["ARMOR_TYPE_LIGHT"] = "LGT", ["ARMOR_TYPE_MEDIUM"] = "MED",
        ["ARMOR_TYPE_HEAVY"] = "HVY", ["ARMOR_TYPE_NKD"] = "NKD",
    };

    private sealed class WornBody
    {
        public string Game, Mesh, Materials;
        public string Frame;
        public ConcurrentDictionary<string, JsonObject> Users = new ConcurrentDictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
    }

    public static int RunClothes(string outPath, string[] args)
    {
        List<string> games = new List<string> { "ME1", "ME2", "ME3" };
        string only = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--games" && i + 1 < args.Length)
                games = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(g => g.ToUpperInvariant()).ToList();
            else if (args[i] == "--only" && i + 1 < args.Length)
                only = args[++i];
        }

        // Real characters' names, kept by hand in heads.json.
        HashSet<string> properNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string headsPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Manifests", "heads.json");
        if (File.Exists(headsPath) && JsonNode.Parse(File.ReadAllText(headsPath)) is JsonObject heads && heads["proper_names"] is JsonArray names)
            properNames.UnionWith(names.Select(n => n?.GetValue<string>()).Where(n => n != null));

        List<(string Game, string File)> files = new List<(string Game, string File)>();
        foreach (string game in games)
        {
            string cooked = Path.GetDirectoryName(Program.ResolvePackage($"{game}/x.pcc"))!;
            List<string> folders = new List<string> { cooked };
            // LE2's DLC is all set before the Suicide Mission's end; LE3's is the war.
            string dlc = Path.Combine(Path.GetDirectoryName(cooked)!, "DLC");
            if (game == "ME2" && Directory.Exists(dlc))
                folders.AddRange(Directory.GetDirectories(dlc).Select(d => Path.Combine(d, "CookedPCConsole")).Where(Directory.Exists));
            string[] globs = game == "ME1" ? ["BIOA_*.pcc"] : ["BioD_*.pcc", "BioP_*.pcc", "BioA_*.pcc"];
            foreach (string folder in folders)
            {
                foreach (string file in globs.SelectMany(g => Directory.GetFiles(folder, g)).Distinct().OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    string name = Path.GetFileName(file);
                    if (name.Contains("_LOC_", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (only != null && !FileSystemName.MatchesSimpleExpression(only, name, ignoreCase: true))
                        continue;
                    files.Add((game, file));
                }
            }
        }
        Console.WriteLine($"Scanning {files.Count} packages ({string.Join(", ", games)}) for NPC bodies...");

        ConcurrentDictionary<string, WornBody> bodies = new ConcurrentDictionary<string, WornBody>(StringComparer.OrdinalIgnoreCase);
        int scanned = 0, withBodies = 0, failed = 0;
        System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        Parallel.ForEach(files, ParallelLimits.Options, entry =>
        {
            try
            {
                // The tables say whether the package dresses anyone; only then is it opened whole.
                bool interesting;
                using (IMEPackage tables = MEPackageHandler.UnsafePartialLoad(entry.File, _ => false))
                {
                    interesting = tables.Exports.Any(e => e.ClassName == "Bio_Appr_Character_Body_Settings")
                        || tables.Exports.Any(e => e.ClassName == "SkeletalMesh" && BodyMeshName.IsMatch(e.ObjectName.Name))
                        || tables.Imports.Any(e => e.ClassName == "SkeletalMesh" && BodyMeshName.IsMatch(e.ObjectName.Name));
                }
                if (interesting)
                {
                    using IMEPackage pcc = MEPackageHandler.OpenMEPackage(entry.File);
                    if (SurveyPackage(entry.Game, pcc, bodies, properNames))
                        Interlocked.Increment(ref withBodies);
                }
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref failed);
                Console.Error.WriteLine($"  skipped {Path.GetFileName(entry.File)}: {ex.Message}");
            }
            int done = Interlocked.Increment(ref scanned);
            if (done % 200 == 0)
                Console.WriteLine($"  {done}/{files.Count} packages, {bodies.Count} bodies, {clock.Elapsed.TotalSeconds:F0} s");
        });

        WriteClothes(outPath, bodies);
        Console.WriteLine($"Scanned {scanned} packages in {clock.Elapsed.TotalSeconds:F0} s: {withBodies} dress NPCs, {failed} failed.");
        foreach (IGrouping<string, WornBody> group in bodies.Values.Where(b => b.Mesh.Contains("_CTH", StringComparison.OrdinalIgnoreCase))
            .GroupBy(b => $"{b.Game} {b.Frame}").OrderBy(g => g.Key))
        {
            int unnamed = group.Count(b => b.Users.Values.Any(u => u["named"] == null));
            Console.WriteLine($"  {group.Key}: {group.Count()} clothing looks, {unnamed} worn by someone unnamed");
        }
        return 0;
    }

    // One package's dressed NPCs; true when it has any.
    private static bool SurveyPackage(string game, IMEPackage pcc, ConcurrentDictionary<string, WornBody> bodies, HashSet<string> properNames)
    {
        string package = Program.GameRelative(pcc.FilePath);
        Func<int, string> talk = game == "ME1" ? id => Me1Talk.Text(pcc, id) : ConversationCommand.TalkText(pcc, out _);
        bool any = false;

        // LE1: appearance settings, on pawn types and placed pawns.
        foreach (ExportEntry settings in pcc.Exports.Where(e => e.ClassName == "Bio_Appr_Character_Body_Settings"))
        {
            if (settings.ObjectName.Name.StartsWith("Default__", StringComparison.Ordinal))
                continue;
            ExportEntry owner = settings.Parent as ExportEntry;
            while (owner != null && owner.ClassName != "BioPawn" && !owner.ClassName.EndsWith("Type", StringComparison.Ordinal))
                owner = owner.Parent as ExportEntry;
            if (owner == null)
                continue;
            ExportEntry type = owner.ClassName == "BioPawn" ? ActorType(pcc, owner) : owner;
            PropertyCollection props = settings.GetProperties();
            string armorType = props.GetProp<EnumProperty>("m_eArmorType")?.Value.Instanced ?? props.GetProp<ByteProperty>("m_eArmorType")?.Value.ToString() ?? "(unset)";
            int variant = props.GetProp<IntProperty>("m_nModelVariant")?.Value ?? 0;
            int material = props.GetProp<IntProperty>("m_nMaterialConfig")?.Value ?? 0;
            string appearance = type != null ? pcc.GetEntry(InheritedProp<ObjectProperty>(type, "m_oAppearance")?.Value ?? 0)?.ObjectName.Instanced : null;
            string baseHead = null;
            if (type != null && pcc.TryGetUExport(InheritedProp<ObjectProperty>(type, "m_oMorphFace")?.Value ?? 0, out ExportEntry face))
                baseHead = pcc.GetEntry(face.GetProperties().GetProp<ObjectProperty>("m_oBaseHead")?.Value ?? 0)?.ObjectName.Instanced;
            string species = Me1BodySpecies(appearance, baseHead);
            string kind = ArmorKinds.TryGetValue(armorType, out string k) ? k : armorType;
            char letter = (char)('a' + variant);
            string mesh = $"{species}_ARM_{kind}{letter}_MDL";
            string mat = $"{species}_ARM_{kind}{letter}_MAT_{material + 1}a";
            JsonObject user = UserOf(pcc, owner, type, package, talk, properNames);
            if (appearance != null)
                user["appearance"] = appearance;
            if (baseHead != null)
                user["head"] = baseHead;
            AddWearer(bodies, game, mesh, mat, FrameOfBody(species), user);
            any = true;
        }

        // LE2/LE3 (and any LE1 placed mesh actor): body components.
        foreach (ExportEntry component in pcc.Exports.Where(e => e.ClassName == "SkeletalMeshComponent"))
        {
            if (component.ObjectName.Name.StartsWith("Default__", StringComparison.Ordinal) || component.Parent is not ExportEntry owner)
                continue;
            if (pcc.GetEntry(InheritedProp<ObjectProperty>(component, "SkeletalMesh")?.Value ?? 0) is not IEntry meshEntry
                || !BodyMeshName.IsMatch(meshEntry.ObjectName.Name))
                continue;
            // Only the owner's body slot (heads and hair are other components).
            int body = InheritedProp<ObjectProperty>(owner, "BodyMesh")?.Value ?? InheritedProp<ObjectProperty>(owner, "Mesh")?.Value ?? 0;
            if (body != 0 && body != component.UIndex)
                continue;
            // LE1's pawns were read from their appearance settings above; their cooked body
            // components only repeat them.
            if (game == "ME1" && owner.ClassName == "BioPawn")
                continue;
            ExportEntry type = owner.ClassName == "BioPawn" ? ActorType(pcc, owner) : null;
            string mats = string.Join(",", (InheritedProp<ArrayProperty<ObjectProperty>>(component, "Materials") ?? new ArrayProperty<ObjectProperty>("Materials"))
                .Select(m => NamedInstance(pcc, m.Value)));
            JsonObject user = UserOf(pcc, owner, type, package, talk, properNames);
            string species = meshEntry.ObjectName.Name[..3].ToUpperInvariant();
            AddWearer(bodies, game, meshEntry.InstancedFullPath, mats, FrameOfBody(species), user);
            any = true;
        }
        return any;
    }

    // A material slot's instance by name, past the run-time copies cooked as
    // BioMaterialInstanceConstant_<n> / MaterialInstanceConstant_<n> to the named one they copy.
    private static string NamedInstance(IMEPackage pcc, int index)
    {
        IEntry entry = pcc.GetEntry(index);
        while (entry is ExportEntry e && Regex.IsMatch(e.ObjectName.Name, @"^(Bio)?MaterialInstanceConstant$")
            && pcc.GetEntry(e.GetProperties().GetProp<ObjectProperty>("Parent")?.Value ?? 0) is IEntry parent)
            entry = parent;
        return entry?.ObjectName.Instanced ?? "-";
    }

    private static JsonObject UserOf(IMEPackage pcc, ExportEntry owner, ExportEntry type, string package, Func<int, string> talk, HashSet<string> properNames)
    {
        JsonObject user = new JsonObject { ["package"] = package, ["path"] = owner.InstancedFullPath, ["class"] = owner.ClassName };
        if (type != null && type != owner)
            user["type"] = type.InstancedFullPath;
        string tag = InheritedProp<NameProperty>(owner, "Tag")?.Value.Instanced;
        if (!string.IsNullOrEmpty(tag) && tag != "None")
            user["tag"] = tag;
        int nameId = InheritedProp<StringRefProperty>(owner, "ActorGameNameStrRef")?.Value
            ?? (type != null ? InheritedProp<StringRefProperty>(type, "ActorGameNameStrRef")?.Value : null) ?? 0;
        string name = nameId > 0 ? talk(nameId)?.Trim().Trim('"') : null;
        if (!string.IsNullOrEmpty(name))
            user["name"] = name;
        if ((name != null && properNames.Contains(name)) || (tag?.StartsWith("hench_", StringComparison.OrdinalIgnoreCase) ?? false))
            user["named"] = true;
        return user;
    }

    private static void AddWearer(ConcurrentDictionary<string, WornBody> bodies, string game, string mesh, string materials, string frame, JsonObject user)
    {
        WornBody worn = bodies.GetOrAdd($"{game}|{mesh}|{materials}", _ => new WornBody { Game = game, Mesh = mesh, Materials = materials, Frame = frame });
        worn.Users.TryAdd($"{user["package"]}|{user["path"]}", user);
    }

    // LE1's appearance names the species (HMM_Character_Appr, PTY_Krogan_Character_Appr); asari
    // and human women share HMF.
    private static string Me1BodySpecies(string appearance, string baseHead)
    {
        string a = (appearance ?? "") + "|" + (baseHead ?? "");
        foreach ((string needle, string code) in new[] { ("ASA", "HMF"), ("Asari", "HMF"), ("HMF", "HMF"), ("Female", "HMF"), ("HMM", "HMM"),
            ("TUR", "TUR"), ("Turian", "TUR"), ("KRO", "KRO"), ("Krogan", "KRO"), ("SAL", "SAL"), ("Salarian", "SAL"), ("QRN", "QRN"), ("Quarian", "QRN") })
        {
            if (a.Contains(needle, StringComparison.OrdinalIgnoreCase))
                return code;
        }
        return "UNK";
    }

    private static string FrameOfBody(string species) => species.ToUpperInvariant() switch
    {
        "HMM" => "hmm",
        "HMF" or "ASA" => "hmf",
        "TUR" => "tur",
        "KRO" => "kro",
        "SAL" => "sal",
        "QRN" => "qrn",
        _ => species.ToLowerInvariant(),
    };

    // { bodies: [ { game, frame, mesh, materials, users: n, unnamed: n, packages: [...], names: [...], sample: [...] } ] },
    // clothing first, then by frame and how many wear it.
    private static void WriteClothes(string outPath, ConcurrentDictionary<string, WornBody> bodies)
    {
        JsonArray list = new JsonArray();
        foreach (WornBody worn in bodies.Values
            .OrderBy(b => b.Mesh.Contains("_CTH", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(b => b.Frame, StringComparer.Ordinal).ThenBy(b => b.Game, StringComparer.Ordinal)
            .ThenByDescending(b => b.Users.Count).ThenBy(b => b.Mesh, StringComparer.OrdinalIgnoreCase).ThenBy(b => b.Materials, StringComparer.OrdinalIgnoreCase))
        {
            List<JsonObject> users = worn.Users.OrderBy(u => u.Key, StringComparer.OrdinalIgnoreCase).Select(u => u.Value).ToList();
            list.Add(new JsonObject
            {
                ["game"] = worn.Game,
                ["frame"] = worn.Frame,
                ["mesh"] = worn.Mesh,
                ["materials"] = worn.Materials,
                ["users"] = users.Count,
                ["unnamed"] = users.Count(u => u["named"] == null),
                ["packages"] = new JsonArray(users.Select(u => u["package"]!.GetValue<string>()).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(p => (JsonNode)JsonValue.Create(p)).ToArray()),
                ["names"] = new JsonArray(users.Select(u => u["name"]?.GetValue<string>()).Where(n => n != null).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(n => (JsonNode)JsonValue.Create(n)).ToArray()),
                ["named"] = new JsonArray(users.Where(u => u["named"] != null).Select(u => u["name"]?.GetValue<string>() ?? u["tag"]?.GetValue<string>())
                    .Distinct(StringComparer.OrdinalIgnoreCase).Select(n => (JsonNode)JsonValue.Create(n)).ToArray()),
                ["sample"] = new JsonArray(users.Take(6).Select(u => (JsonNode)u.DeepClone()).ToArray()),
            });
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        File.WriteAllText(outPath, new JsonObject { ["version"] = 1, ["bodies"] = list }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Wrote {list.Count} bodies to {outPath}.");
    }
}
