using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.Classes;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace LexExport;

// The armor looks' duplicate audit (inventory chunk 4): every look armor.json names per wearer
// (GP_ArmorAppr_<wearer><L|M|H>: model variant n = the mesh letter, material id n = the
// _MAT_<n+1><letter> instance) resolved to ME1's mesh and material instance, its texture
// parameters hashed by content (the top mip's decoded bytes), and its vectors and scalars read
// through the instance's parent chain. Writes <out>/looks.json and, per distinct texture, a PNG
// of the largest mip no wider than 512 px (<out>/tex/<hash>.png) for the color-only comparison
// and the contact sheets (Tools/LexExport/Scripts/armor_audit.py). No body is exported.
public static class ArmorAuditCommand
{
    // ME1's appearance groups per skeleton frame; asari wear the human-female bodies
    // (BIOG_Asari_Hench_C's PTY_Asari_Body_Appr lists BIOG_HMF_ARM_*).
    private static readonly Dictionary<string, string> FrameOf = new Dictionary<string, string>
    {
        ["PlayerMale"] = "hmm", ["HenchMale"] = "hmm",
        ["PlayerFemale"] = "hmf", ["HenchFemale"] = "hmf", ["HenchAsari"] = "hmf",
        ["HenchTurian"] = "tur", ["HenchKrogan"] = "kro",
    };

    private static readonly Dictionary<string, string> KindOf = new Dictionary<string, string>
    {
        ["l"] = "LGT", ["m"] = "MED", ["h"] = "HVY",
    };

    private const int PngWidth = 512;

    private sealed record Look(string Frame, string Weight, int Variant, int Material)
    {
        public SortedSet<string> Wearers { get; } = new SortedSet<string>(StringComparer.Ordinal);
        public SortedSet<string> Items { get; } = new SortedSet<string>(StringComparer.Ordinal);
    }

    public static int Run(string armorJson, string outFolder)
    {
        JsonObject armor = JsonNode.Parse(File.ReadAllText(armorJson)).AsObject();
        string texFolder = Path.Combine(outFolder, "tex");
        Directory.CreateDirectory(texFolder);

        // (frame, weight, variant, material) -> the wearers and items that use it.
        SortedDictionary<string, Look> looks = new SortedDictionary<string, Look>(StringComparer.Ordinal);
        foreach ((string itemId, JsonNode item) in armor["items"].AsObject())
        {
            string weight = item["weight"].GetValue<string>();
            if (item["looks"] is not JsonObject itemLooks)
                continue;
            foreach ((string wearer, JsonNode look) in itemLooks)
            {
                if (!FrameOf.TryGetValue(wearer, out string frame))
                    continue;
                int variant = look[0].GetValue<int>();
                int material = look[1].GetValue<int>();
                string key = $"{frame}_{weight}_{variant}_{material}";
                if (!looks.TryGetValue(key, out Look entry))
                {
                    entry = new Look(frame, weight, variant, material);
                    looks[key] = entry;
                }
                entry.Wearers.Add(wearer);
                entry.Items.Add(itemId);
            }
        }

        Dictionary<string, IMEPackage> packages = new Dictionary<string, IMEPackage>();
        Dictionary<string, string> hashes = new Dictionary<string, string>();
        JsonArray result = new JsonArray();
        try
        {
            foreach ((string key, Look look) in looks)
            {
                // The instance's own suffix is always "a" (HMM_ARM_MEDc_MAT_1a). A variant the
                // weight's package lacks (ME1's player tables name variant c for light and heavy
                // rows, but only the medium packages hold a c mesh) is looked for in the medium
                // package and marked borrowed.
                char letter = (char)('a' + look.Variant);
                string borrowedFrom = null;
                (IMEPackage pcc, string packageName, ExportEntry mic, ExportEntry mesh, string micName, string prefix) =
                    Find(packages, look.Frame, KindOf[look.Weight], letter, look.Material);
                // HMF_ARM_LGTc holds only MAT_1a, though the female light rows name 1a-9a.
                if ((mesh == null || (mic == null && look.Variant == 2)) && look.Weight != "m")
                {
                    (IMEPackage, string, ExportEntry, ExportEntry, string, string) medium =
                        Find(packages, look.Frame, "MED", letter, look.Material);
                    if (medium.Item3 != null && medium.Item4 != null)
                    {
                        borrowedFrom = KindOf[look.Weight];
                        (pcc, packageName, mic, mesh, micName, prefix) = medium;
                    }
                }

                // A material ME1 never made on a mesh that exists takes the nearest lower one:
                // turian Agent light names TUR_ARM_LGTa_MAT_16a, and MAT_15a matches Agent's
                // medium look.
                string materialFallback = null;
                for (int lower = look.Material - 1; mic == null && mesh != null && lower >= 0; lower--)
                {
                    (IMEPackage, string, ExportEntry, ExportEntry, string, string) nearest =
                        Find(packages, look.Frame, KindOf[look.Weight], letter, lower);
                    if (nearest.Item3 != null)
                    {
                        materialFallback = micName;
                        mic = nearest.Item3;
                    }
                }

                JsonObject record = new JsonObject
                {
                    ["key"] = key,
                    ["frame"] = look.Frame,
                    ["weight"] = look.Weight,
                    ["variant"] = look.Variant,
                    ["material"] = look.Material,
                    ["package"] = "ME1/" + packageName,
                    ["mesh"] = mesh?.InstancedFullPath,
                    ["mic"] = mic?.InstancedFullPath,
                    ["wearers"] = new JsonArray(look.Wearers.Select(w => (JsonNode)w).ToArray()),
                    ["items"] = new JsonArray(look.Items.Select(i => (JsonNode)i).ToArray()),
                    ["borrowed_from"] = borrowedFrom,
                    ["missing_material"] = materialFallback,
                };
                if (mic == null || mesh == null)
                {
                    Console.Error.WriteLine($"  {key}: missing {(mic == null ? micName : prefix + "_MDL")} in {packageName}");
                    result.Add(record);
                    continue;
                }

                JsonObject textures = new JsonObject();
                JsonObject vectors = new JsonObject();
                JsonObject scalars = new JsonObject();
                string baseMaterial = null;
                for (ExportEntry current = mic; current != null;)
                {
                    PropertyCollection props = current.GetProperties();
                    foreach (StructProperty p in props.GetProp<ArrayProperty<StructProperty>>("TextureParameterValues") ?? Enumerable.Empty<StructProperty>())
                    {
                        string name = p.GetProp<NameProperty>("ParameterName")?.Value.Instanced;
                        int uIndex = p.GetProp<ObjectProperty>("ParameterValue")?.Value ?? 0;
                        if (name == null || textures.ContainsKey(name))
                            continue;
                        if (!pcc.TryGetUExport(uIndex, out ExportEntry texture))
                        {
                            textures[name] = new JsonObject { ["path"] = pcc.GetEntry(uIndex)?.InstancedFullPath, ["hash"] = null };
                            continue;
                        }
                        textures[name] = new JsonObject
                        {
                            ["path"] = texture.InstancedFullPath,
                            ["hash"] = HashAndSave(texture, hashes, texFolder),
                        };
                    }
                    foreach (StructProperty p in props.GetProp<ArrayProperty<StructProperty>>("VectorParameterValues") ?? Enumerable.Empty<StructProperty>())
                    {
                        string name = p.GetProp<NameProperty>("ParameterName")?.Value.Instanced;
                        if (name != null && !vectors.ContainsKey(name) && p.GetProp<StructProperty>("ParameterValue") is StructProperty c)
                        {
                            vectors[name] = new JsonArray(
                                c.GetProp<FloatProperty>("R")?.Value ?? 0f, c.GetProp<FloatProperty>("G")?.Value ?? 0f,
                                c.GetProp<FloatProperty>("B")?.Value ?? 0f, c.GetProp<FloatProperty>("A")?.Value ?? 0f);
                        }
                    }
                    foreach (StructProperty p in props.GetProp<ArrayProperty<StructProperty>>("ScalarParameterValues") ?? Enumerable.Empty<StructProperty>())
                    {
                        string name = p.GetProp<NameProperty>("ParameterName")?.Value.Instanced;
                        if (name != null && !scalars.ContainsKey(name) && p.GetProp<FloatProperty>("ParameterValue") is FloatProperty f)
                            scalars[name] = f.Value;
                    }

                    // Up the parent chain while it stays in this package; the master (often an
                    // RvrEffectsMaterialUser or an import) is recorded by path.
                    int parent = props.GetProp<ObjectProperty>("Parent")?.Value ?? 0;
                    IEntry parentEntry = parent != 0 ? pcc.GetEntry(parent) : null;
                    baseMaterial = parentEntry?.InstancedFullPath ?? baseMaterial;
                    current = parentEntry is ExportEntry next && next.ClassName == "MaterialInstanceConstant" ? next : null;
                }
                record["base"] = baseMaterial;
                record["textures"] = textures;
                record["vectors"] = vectors;
                record["scalars"] = scalars;
                result.Add(record);
                Console.WriteLine($"{key}: {mic.InstancedFullPath} ({textures.Count} textures)");
            }
        }
        finally
        {
            foreach (IMEPackage pcc in packages.Values)
                pcc.Dispose();
        }

        File.WriteAllText(Path.Combine(outFolder, "looks.json"), result.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"{result.Count} looks, {hashes.Count} distinct textures -> {outFolder}");
        return 0;
    }

    // The package for a frame and armor kind, the look's material instance, and its mesh.
    private static (IMEPackage Pcc, string PackageName, ExportEntry Mic, ExportEntry Mesh, string MicName, string Prefix) Find(
        Dictionary<string, IMEPackage> packages, string frame, string kind, char letter, int material)
    {
        string packageName = $"BIOG_{frame.ToUpperInvariant()}_ARM_{kind}_R.pcc";
        if (!packages.TryGetValue(packageName, out IMEPackage pcc))
        {
            pcc = MEPackageHandler.OpenMEPackage(Program.ResolvePackage("ME1/" + packageName));
            packages[packageName] = pcc;
        }
        string prefix = $"{frame.ToUpperInvariant()}_ARM_{kind}{letter}";
        string micName = $"{prefix}_MAT_{material + 1}a";
        ExportEntry mic = pcc.Exports.FirstOrDefault(e => e.ClassName == "MaterialInstanceConstant"
            && e.ObjectName.Instanced.Equals(micName, StringComparison.OrdinalIgnoreCase));
        ExportEntry mesh = pcc.Exports.FirstOrDefault(e => e.ClassName == "SkeletalMesh"
            && e.ObjectName.Instanced.Equals(prefix + "_MDL", StringComparison.OrdinalIgnoreCase));
        return (pcc, packageName, mic, mesh, micName, prefix);
    }

    // The SHA-1 of the texture's top mip as decoded bytes (the same content under another path or
    // format hashes the same), and its largest mip within PngWidth saved once as a PNG.
    private static string HashAndSave(ExportEntry texture, Dictionary<string, string> hashes, string texFolder)
    {
        string id = texture.FileRef.FilePath + "|" + texture.InstancedFullPath;
        if (hashes.TryGetValue(id, out string known))
            return known;
        Texture2D texture2D = new Texture2D(texture);
        List<Texture2DMipInfo> mips = texture2D.Mips.Where(m => m.storageType != StorageTypes.empty).ToList();
        if (mips.Count == 0)
        {
            hashes[id] = null;
            return null;
        }
        byte[] top = MaterialBaker.Pixels.MipBgra(texture, texture2D, mips[0]);
        if (top == null)
        {
            hashes[id] = null;
            return null;
        }
        string hash = Convert.ToHexString(SHA1.HashData(top)).ToLowerInvariant()[..16];
        hashes[id] = hash;

        string png = Path.Combine(texFolder, hash + ".png");
        if (!File.Exists(png))
        {
            Texture2DMipInfo small = mips.FirstOrDefault(m => m.width <= PngWidth) ?? mips[^1];
            byte[] bgra = small == mips[0] ? top : MaterialBaker.Pixels.MipBgra(texture, texture2D, small);
            if (bgra != null)
            {
                using Image<Bgra32> image = Image.LoadPixelData<Bgra32>(bgra, small.width, small.height);
                image.SaveAsPng(png);
            }
        }
        return hash;
    }
}
