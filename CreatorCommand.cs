using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.Classes;
using SharpGLTF.Memory;

namespace LexExport;

// ME1's human character creator (the curated creator's chunk 6): its slider tables
// (BIOG_2DA_CharacterCreation_X), each sex's base head with its morph targets, and the hair.
//
// How ME1 builds a face from the sliders (checked against an LE1 save's head, which the game
// computed; "creator check-save" below):
//   - slider values are 0-1 in 1/30 steps; a two-sided Morph slider puts (2v - 1) x Extent on
//     its positive target (or -(2v - 1) x Extent on its negative one), a one-sided one v x Extent
//   - a notched slider's value n is its table's data row n (after the Settings row, which names
//     what each column sets: a morph target, or a material's texture, scalar, or vector)
//   - vertices are the base head's plus the sum of weight x delta, and the face bones' local
//     positions likewise with each target's bone offsets
//   - a table color RGB(r, g, b) is the linear vector ((c / 255)^2.2)
//
// "creator export <parts folder>" (the parts manifest's "creator" entry) writes, under the
// folder: heads/human/{male,female}.glb (each base head with every morph target, MeshCommand's
// --morph-targets), hair/<frame>/<mesh>.glb, the textures the tables name into textures/ (by
// content, as the heads' own), and creator/human.json, the tables in our shape.
// "creator check-save <head.json> <male|female>" rebuilds a saved head from its features.
public static class CreatorCommand
{
    private const string TablesPackage = "ME1/BIOG_2DA_CharacterCreation_X.pcc";
    // Textures are written as the heads carry theirs (--max-texture), so a table's texture and
    // a head's own share one file when they're the same.
    private const int MaxTexture = 1024;

    // One sex: its tables, frame, base head, morph package, and hair package.
    private sealed record Sex(string Name, string Frame, string Sliders, string Defaults, string Presets,
        string MorphPackage, string BaseHead, string HairPackage);

    private static readonly Sex[] Sexes =
    {
        new Sex("male", "hmm", "MorphSlidersMale", "BaseMaleSliders", "MalePregeneratedHeads",
            "ME1/BIOG_HMM_HED_PROMorph.pcc", "Custom.HMM_HED_PROCustom_MDL", "ME1/BIOG_HMM_HIR_PRO_R.pcc"),
        new Sex("female", "hmf", "MorphSlidersFemale", "BaseFemaleSliders", "FemalePregeneratedHeads",
            "ME1/BIOG_HMF_HED_PROMorph_R.pcc", "Custom.HMF_HED_PROCustom_MDL", "ME1/BIOG_HMF_HIR_PRO.pcc"),
    };

    public static int Run(string[] args)
    {
        if (args.Length >= 2 && args[0] == "export")
            return Export(args[1]);
        if (args.Length >= 3 && args[0] == "check-save")
            return CheckSave(args[1], args[2]);
        Console.Error.WriteLine("creator export <parts folder> | creator check-save <head.json> <male|female>");
        return 1;
    }

    // ---------------------------------------------------------------
    // EXPORT
    // ---------------------------------------------------------------

    public static int Export(string partsFolder)
    {
        string root = Path.GetFullPath(partsFolder);
        string texturesFolder = Path.Combine(root, "textures");
        using IMEPackage tables = MEPackageHandler.OpenMEPackage(Program.ResolvePackage(TablesPackage));
        JsonObject sexes = new JsonObject();
        foreach (Sex sex in Sexes)
        {
            string morphPath = Program.ResolvePackage(sex.MorphPackage);
            string hairPath = Program.ResolvePackage(sex.HairPackage);
            using IMEPackage morphs = MEPackageHandler.OpenMEPackage(morphPath);
            using IMEPackage hair = MEPackageHandler.OpenMEPackage(hairPath);
            TextureWriter textures = new TextureWriter(texturesFolder, [morphs, hair]);

            // The base head with every morph target of its package's set.
            string head = $"heads/human/{sex.Name}.glb";
            ExportEntry set = morphs.Exports.First(e => e.ClassName == "MorphTargetSet");
            Mesh(morphPath, Path.Combine(root, head), [sex.BaseHead, "--morph-targets", set.InstancedFullPath]);

            Bio2DA sliders = Table(tables, sex.Sliders);
            JsonArray list = new JsonArray();
            for (int r = 0; r < sliders.RowCount; r++)
            {
                JsonObject slider = Slider(tables, sliders, r, textures, hair, hairPath, sex, root);
                if (slider != null)
                    list.Add(slider);
            }
            Bio2DA defaults = Table(tables, sex.Defaults);
            Bio2DA presets = Table(tables, sex.Presets);
            JsonArray presetList = new JsonArray();
            for (int r = 0; r < presets.RowCount; r++)
                presetList.Add(new JsonObject { ["label"] = presets[r, Column(presets, "Label")].DisplayableValue, ["values"] = Values(presets, r) });
            sexes[sex.Name] = new JsonObject
            {
                ["frame"] = sex.Frame,
                ["head"] = head,
                ["sliders"] = list,
                ["default"] = Values(defaults, RowOf(defaults, "Default")),
                ["presets"] = presetList,
            };
            Console.WriteLine($"{sex.Name}: {list.Count} sliders, {presetList.Count} presets, {textures.Written} textures ({textures.Missing} missing).");
        }
        string outPath = Path.Combine(root, "creator", "human.json");
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        OutputFiles.WriteAllBytes(outPath, System.Text.Encoding.UTF8.GetBytes(new JsonObject { ["version"] = 1, ["sexes"] = sexes }.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })));
        Console.WriteLine($"Wrote {outPath}.");
        return 0;
    }

    // One row of a sex's slider list, in our shape: { id, label, category, category_label,
    // kind } plus, for "morph", positive, negative, extent, and random; for "material" and
    // "hair", rows. Null when its table is missing.
    private static JsonObject Slider(IMEPackage tables, Bio2DA sliders, int r, TextureWriter textures,
        IMEPackage hair, string hairPath, Sex sex, string root)
    {
        string Cell(string column) => Column(sliders, column) is int at and >= 0 ? sliders[r, at]?.DisplayableValue ?? "" : "";
        string file = Cell("2da_File");
        Bio2DA detail = Table(tables, file);
        if (detail == null)
        {
            Console.WriteLine($"  slider {Cell("Label")}: no table {file}.");
            return null;
        }
        string type = Cell("Type");
        JsonObject slider = new JsonObject
        {
            ["id"] = Cell("Label"),
            ["label"] = Talk(tables, Cell("StringRef")),
            ["category"] = Cell("Category"),
            ["category_label"] = Talk(tables, Cell("Category_StringRef")),
        };
        if (type == "Morph")
        {
            string D(string column) => Column(detail, column) is int at and >= 0 ? detail[0, at]?.DisplayableValue ?? "nA" : "nA";
            slider["kind"] = "morph";
            slider["positive"] = D("Positive_Node");
            slider["negative"] = D("Negative_Node") == "nA" ? null : D("Negative_Node");
            slider["extent"] = Number(D("Extent"));
            slider["random"] = Number(D("Rand_Extent"));
            return slider;
        }
        slider["kind"] = type == "Hair" ? "hair" : "material";
        JsonArray rows = new JsonArray();
        for (int row = 1; row < detail.RowCount; row++)
            rows.Add(type == "Hair" ? HairRow(detail, row, textures, hair, hairPath, sex, root) : MaterialRow(detail, row, textures));
        slider["rows"] = rows;
        return slider;
    }

    // A notched row: what its columns set, by the Settings row's names: morphs (target ->
    // weight), textures (parameter -> shared file), scalars, and vectors (linear [r, g, b, a]).
    private static JsonObject MaterialRow(Bio2DA detail, int row, TextureWriter textures)
    {
        JsonObject morphs = new JsonObject(), textureList = new JsonObject(), scalars = new JsonObject(), vectors = new JsonObject();
        for (int c = 0; c < detail.ColumnCount; c++)
        {
            string column = detail.ColumnNames[c];
            string target = detail[0, c]?.DisplayableValue;
            string value = detail[row, c]?.DisplayableValue;
            if (string.IsNullOrEmpty(target) || target == "nA" || string.IsNullOrEmpty(value) || value == "nA")
                continue;
            if (column.StartsWith("Morph", StringComparison.OrdinalIgnoreCase))
            {
                float weight = Number(value);
                if (weight != 0)
                    morphs[target] = weight;
            }
            else if (column.StartsWith("Texture", StringComparison.OrdinalIgnoreCase))
            {
                if (textures.File(value) is string written)
                    textureList[target] = written;
            }
            else if (column.StartsWith("Scalar", StringComparison.OrdinalIgnoreCase))
                scalars[target] = Number(value);
            else if (column.StartsWith("Colour", StringComparison.OrdinalIgnoreCase) && Color(value) is JsonArray color)
                vectors[target] = color;
        }
        JsonObject result = new JsonObject { ["label"] = detail[row, Column(detail, "Label")]?.DisplayableValue ?? "" };
        if (morphs.Count > 0)
            result["morphs"] = morphs;
        if (textureList.Count > 0)
            result["textures"] = textureList;
        if (scalars.Count > 0)
            result["scalars"] = scalars;
        if (vectors.Count > 0)
            result["vectors"] = vectors;
        int random = Column(detail, "Random_Weight");
        if (random >= 0 && float.TryParse(detail[row, random]?.DisplayableValue, NumberStyles.Float, CultureInfo.InvariantCulture, out float weight2))
            result["random_weight"] = weight2;
        return result;
    }

    // A hair row: a material row (its scalp textures and scalars), its hair mesh exported as a
    // part (null: a scalp-only style), and its scalp morph (a head target, weight).
    private static JsonObject HairRow(Bio2DA detail, int row, TextureWriter textures, IMEPackage hair, string hairPath, Sex sex, string root)
    {
        JsonObject result = MaterialRow(detail, row, textures);
        string Cell(string column) => Column(detail, column) is int at and >= 0 ? detail[row, at]?.DisplayableValue ?? "nA" : "nA";
        string mesh = Cell("Mesh");
        result["hair"] = null;
        if (mesh != "nA")
        {
            ExportEntry export = hair.Exports.FirstOrDefault(e => e.ClassName == "SkeletalMesh" && e.ObjectName.Instanced.Equals(mesh, StringComparison.OrdinalIgnoreCase));
            if (export == null)
                Console.WriteLine($"  hair {mesh}: not in {Path.GetFileName(hairPath)}.");
            else
            {
                string file = $"hair/{sex.Frame}/{mesh.ToLowerInvariant()}.glb";
                if (!File.Exists(Path.Combine(root, file)) || !Exported.Contains(Path.Combine(root, file)))
                    Mesh(hairPath, Path.Combine(root, file), [export.InstancedFullPath]);
                result["hair"] = file;
            }
        }
        string morph = Cell("Scalp_Morph");
        float weight = Number(Cell("Scalp_Morph_Wgt"));
        if (morph != "nA" && weight != 0)
        {
            JsonObject morphs = result["morphs"] as JsonObject ?? new JsonObject();
            morphs[morph] = weight;
            result["morphs"] = morphs;
        }
        return result;
    }

    // Files this run wrote already (a hair mesh several rows share).
    private static readonly HashSet<string> Exported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    // One MeshCommand run, with the heads' texture options: textures capped as theirs and
    // shared with them in textures/.
    private static void Mesh(string package, string outPath, string[] args)
    {
        string shared = Path.GetRelativePath(Path.GetDirectoryName(outPath)!, Path.Combine(Path.GetDirectoryName(outPath)!, "..", "..", "textures"));
        if (MeshCommand.Run(package, outPath, [.. args, "--max-texture", MaxTexture.ToString(CultureInfo.InvariantCulture), "--tints", "--shared-textures", shared]) != 0)
            throw new InvalidOperationException($"export of {Path.GetFileName(outPath)} failed");
        Exported.Add(outPath);
    }

    // A table row's values by column: numbers, the label left out.
    private static JsonObject Values(Bio2DA table, int row)
    {
        JsonObject values = new JsonObject();
        for (int c = 0; c < table.ColumnCount; c++)
        {
            if (table.ColumnNames[c] == "Label")
                continue;
            if (float.TryParse(table[row, c]?.DisplayableValue, NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
                values[table.ColumnNames[c]] = value;
        }
        return values;
    }

    private static int RowOf(Bio2DA table, string label)
    {
        int column = Column(table, "Label");
        for (int r = 0; r < table.RowCount; r++)
        {
            if (table[r, column]?.DisplayableValue == label)
                return r;
        }
        return 0;
    }

    // A string ref's English text ("" when it has none).
    private static string Talk(IMEPackage pcc, string id) =>
        int.TryParse(id, out int strRef) && strRef > 0 ? Me1Talk.Text(pcc, strRef) ?? "" : "";

    private static float Number(string text) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : 0f;

    // "RGB(r,g,b)" as ME1 sets it: linear (c / 255)^2.2 per channel, alpha 1.
    private static JsonArray Color(string text)
    {
        if (!text.StartsWith("RGB(", StringComparison.OrdinalIgnoreCase) || !text.EndsWith(')'))
            return null;
        string[] parts = text[4..^1].Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 3)
            return null;
        JsonArray color = new JsonArray();
        foreach (string part in parts)
            color.Add(MathF.Round(MathF.Pow(int.Parse(part, CultureInfo.InvariantCulture) / 255f, 2.2f), 6));
        color.Add(1f);
        return color;
    }

    // A column's index, -1 when the table has none (LEX's lookup throws).
    private static int Column(Bio2DA table, string name)
    {
        int index = Array.FindIndex(table.ColumnNames.ToArray(), c => c.Equals(name, StringComparison.OrdinalIgnoreCase));
        return index;
    }

    private static Bio2DA Table(IMEPackage pcc, string name)
    {
        ExportEntry export = pcc.Exports.FirstOrDefault(e => e.ClassName == "Bio2DANumberedRows" && e.ObjectName.Instanced.Equals(name, StringComparison.OrdinalIgnoreCase));
        return export == null ? null : new Bio2DA(export);
    }

    // Writes the textures the tables name (by object name, found in the sex's packages) into the
    // shared folder by content, as MeshCommand's --shared-textures does, once each.
    private sealed class TextureWriter(string folder, IMEPackage[] packages)
    {
        private readonly Dictionary<string, string> _files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly TextureCache[] _caches = packages.Select(p => new TextureCache(p, new List<string>()) { MaxTextureSize = MaxTexture }).ToArray();
        public int Written { get; private set; }
        public int Missing { get; private set; }

        public string File(string name)
        {
            if (_files.TryGetValue(name, out string known))
                return known;
            string file = null;
            for (int p = 0; p < packages.Length && file == null; p++)
            {
                ExportEntry export = packages[p].Exports.FirstOrDefault(e => e.ClassName == "Texture2D" && e.ObjectName.Instanced.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (export == null || _caches[p].Decode(export) is not MemoryImage image)
                    continue;
                byte[] data = image.Content.ToArray();
                file = Convert.ToHexString(SHA256.HashData(data))[..16].ToLowerInvariant() + ".dds";
                string path = Path.Combine(folder, file);
                if (!System.IO.File.Exists(path))
                {
                    Directory.CreateDirectory(folder);
                    OutputFiles.WriteAllBytes(path, data);
                }
                Written++;
            }
            if (file == null)
            {
                Missing++;
                Console.WriteLine($"  texture {name}: not found.");
            }
            _files[name] = file;
            return file;
        }
    }

    // ---------------------------------------------------------------
    // CHECK
    // ---------------------------------------------------------------

    // Rebuilds a saved player head (an LE1 save's features, face bones, and LOD 0 vertices, as
    // JSON) from the base head's morph targets: base + sum of weight x delta, for the vertices
    // and the bones' local positions.
    private static int CheckSave(string json, string sexName)
    {
        Sex sex = Sexes.First(s => s.Name == sexName);
        JsonNode save = JsonNode.Parse(System.IO.File.ReadAllText(json));
        using IMEPackage morphs = MEPackageHandler.OpenMEPackage(Program.ResolvePackage(sex.MorphPackage));
        SkeletalMesh head = ObjectBinary.From<SkeletalMesh>(morphs.FindExport(sex.BaseHead));
        Dictionary<string, MorphTarget> targets = new Dictionary<string, MorphTarget>(StringComparer.OrdinalIgnoreCase);
        foreach (ExportEntry e in morphs.Exports.Where(e => e.ClassName == "MorphTarget"))
            targets[e.ObjectName.Instanced] = ObjectBinary.From<MorphTarget>(e);

        Vector3[] built = head.LODModels[0].VertexBufferGPUSkin.VertexData.Select(v => v.Position).ToArray();
        Dictionary<string, Vector3> bones = head.RefSkeleton.ToDictionary(b => b.Name.Instanced, b => b.Position, StringComparer.OrdinalIgnoreCase);
        int missing = 0;
        foreach (JsonNode feature in save["features"].AsArray())
        {
            float weight = feature[1].GetValue<float>();
            if (weight == 0)
                continue;
            if (!targets.TryGetValue(feature[0].GetValue<string>(), out MorphTarget t))
            {
                missing++;
                continue;
            }
            foreach (MorphTarget.MorphVertex mv in t.MorphLODModels[0].Vertices)
                built[mv.SourceIdx] += mv.PositionDelta * weight;
            foreach (MorphTarget.BoneOffset offset in t.BoneOffsets ?? Array.Empty<MorphTarget.BoneOffset>())
            {
                if (bones.ContainsKey(offset.Bone.Instanced))
                    bones[offset.Bone.Instanced] += offset.Offset * weight;
            }
        }
        JsonArray verts = save["verts"].AsArray();
        double worst = 0;
        for (int v = 0; v < verts.Count; v++)
            worst = Math.Max(worst, Vector3.Distance(Vec(verts[v]), built[v]));
        double worstBone = 0;
        foreach (JsonNode bone in save["bones"].AsArray())
        {
            if (bones.TryGetValue(bone[0].GetValue<string>(), out Vector3 at))
                worstBone = Math.Max(worstBone, Vector3.Distance(Vec(bone[1]), at));
        }
        Console.WriteLine($"vertices {verts.Count}/{built.Length}: worst {worst:F5}; bones {save["bones"].AsArray().Count}: worst {worstBone:F5}; {missing} features with no target.");
        return 0;
    }

    private static Vector3 Vec(JsonNode node) => new Vector3(node[0].GetValue<float>(), node[1].GetValue<float>(), node[2].GetValue<float>());
}
