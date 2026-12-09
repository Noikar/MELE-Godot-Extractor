using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.Classes;

namespace LexExport;

// `items <out folder>`: ME Zero's item data from ME1's tables, written as committed JSON
// (Core/Items/Data/armor.json and weapons.json: numbers, ids, and names only).
//
// Armor (Engine.pcc BIOG_2DA_Equipment_X): an item is a manufacturer line × wearer race ×
// weight. The race's base item (Items_Items HumanL, TurianM, ...) holds the stats per tier in
// Items_ItemEffectLevels, and the line's rows modify them. Each row's GameEffect names an
// attribute and how it applies (GameProperty_GameEffects): a base value, or a SUM, FRACTIONAL,
// or LAYER modifier. ME1 combines them as (base + sums) × (1 + fractions) × layers; checked
// against ME1's own screen (Explorer Light I: protection 5, shields 56, tech 4).
// A line exists for a race and weight where ME1 has a look for that wearer.
//
// Weapons (SFXGame.pcc): LE1 binds each weapon manufacturer line to one stats class per
// weapon type (Default__BioWeaponRanged.StatsClassBindings); each class's defaults, with its
// parents', are the gun's numbers. Prices come from ME1's base weapon items.
public static class ItemsCommand
{
    private const int Tiers = 10;

    // ME1's base armor items: race, weight.
    private static readonly (int Item, string Race, string Weight)[] ArmorBases =
    [
        (287, "human", "l"), (249, "human", "m"), (291, "human", "h"),
        (288, "turian", "l"), (284, "turian", "m"),
        (285, "krogan", "m"), (293, "krogan", "h"),
        (290, "quarian", "l"),
    ];

    // Every race and weight an item is made for, with the base item whose numbers it takes:
    // ME1's own, plus turian heavy (none in ME1: the human heavy numbers with ME1's unused
    // HenchTurianH looks) and salarians (none in ME1: the human lines and
    // numbers, their looks made later).
    private static readonly (int Item, string Race, string Weight)[] Wearers =
    [
        .. ArmorBases,
        (291, "turian", "h"),
        (287, "salarian", "l"), (249, "salarian", "m"), (291, "salarian", "h"),
    ];

    // The appearance groups that say a line comes in a race's armor (GP_ArmorAppr_<group><L|M|H>).
    // Asari wear human armor, so their looks sit with the human entries.
    private static readonly Dictionary<string, string[]> LookGroups = new Dictionary<string, string[]>
    {
        ["human"] = ["PlayerMale", "PlayerFemale", "HenchMale", "HenchFemale", "HenchAsari"],
        ["turian"] = ["HenchTurian"],
        ["krogan"] = ["HenchKrogan"],
        ["quarian"] = ["HenchQuarian"],
    };

    // ME1's base weapon items (price rows) and LE1's stats base class per weapon type.
    private static readonly (string Type, string Slot, string Prefix, int Item, string BaseClass)[] WeaponTypes =
    [
        ("Pistol", "pistol", "pistol", 3, "SFXWeaponStats_PistolBase"),
        ("Shotgun", "shotgun", "shotgun", 5, "SFXWeaponStats_ShotgunBase"),
        ("Assault", "assault_rifle", "rifle", 4, "SFXWeaponStats_AssaultRifleBase"),
        ("Sniper", "sniper_rifle", "sniper", 52, "SFXWeaponStats_SniperRifleBase"),
    ];

    // Stats-class properties that are aim assist, controller, or camera tuning, not the gun.
    private static readonly string[] SkippedWeaponProps =
    [
        "Friction", "Adhesion", "Magnetic", "ZoomSnap", "Rumble", "Shake", "Camera", "UIDPS", "Description",
        "Samples", "AnimSet", "Animset",
    ];

    private sealed class Effect
    {
        public string Attribute = "";
        public string Kind = "";   // BASE, SUM, FRACTIONAL, LAYER, or OTHER (not an attribute)
    }

    private sealed class Row
    {
        public string Property = "";
        public string Effect = "";
        public string[] Values = new string[Tiers];
    }

    public static int Run(string outFolder)
    {
        using IMEPackage engine = MEPackageHandler.OpenMEPackage(Program.ResolvePackage("ME1/Engine.pcc"));
        using IMEPackage sfxGame = MEPackageHandler.OpenMEPackage(Program.ResolvePackage("ME1/SFXGame.pcc"));

        Bio2DA items = Table(engine, "BIOG_2DA_Equipment_X.Items_Items");
        Bio2DA manufacturers = Table(engine, "BIOG_2DA_Equipment_X.Items_Manufacturer");
        Bio2DA levels = Table(engine, "BIOG_2DA_Equipment_X.Items_ItemEffectLevels");
        Bio2DA effectsTable = Table(engine, "BIOG_2DA_GameProperties_X.GameProperty_GameEffects");

        Dictionary<string, Effect> effects = ReadEffects(effectsTable);
        Dictionary<int, List<Row>> rows = ReadLevels(levels);
        Dictionary<int, string> itemLabels = new Dictionary<int, string>();
        for (int r = 0; r < items.RowCount; r++)
            itemLabels[int.Parse(items.RowNames[r])] = Cell(items, r, "Label");

        Directory.CreateDirectory(outFolder);
        JsonObject armor = BuildArmor(engine, manufacturers, rows, effects, itemLabels);
        JsonObject weapons = BuildWeapons(engine, sfxGame, manufacturers, rows, effects);
        Write(Path.Combine(outFolder, "armor.json"), armor);
        Write(Path.Combine(outFolder, "weapons.json"), weapons);
        Console.WriteLine($"armor: {((JsonObject)armor["items"]!).Count} items; weapons: {((JsonObject)weapons["items"]!).Count} items");
        return 0;
    }

    // ---------------------------------------------------------------- armor

    private static JsonObject BuildArmor(IMEPackage engine, Bio2DA manufacturers, Dictionary<int, List<Row>> rows,
        Dictionary<string, Effect> effects, Dictionary<int, string> itemLabels)
    {
        JsonObject bases = new JsonObject();
        foreach ((int item, string race, string weight) in ArmorBases)
        {
            JsonObject raw = new JsonObject();
            foreach (Row row in rows[item])
            {
                if (row.Effect == "GE_RacialRestriction")
                    continue;
                raw[row.Effect] = Numbers(row.Values);
            }
            bases[item.ToString()] = new JsonObject
            {
                ["label"] = itemLabels[item],
                ["race"] = race,
                ["weight"] = weight,
                ["raw"] = raw,
            };
        }

        // The player armor lines: Items_Manufacturer's armor rows with a name.
        List<(int Id, string Label, int NameRef)> lines = new List<(int, string, int)>();
        for (int r = 0; r < manufacturers.RowCount; r++)
        {
            string label = Cell(manufacturers, r, "Label");
            int nameRef = int.Parse(Cell(manufacturers, r, "Name"));
            if (label.Contains("_Armor") && nameRef > 0)
                lines.Add((int.Parse(manufacturers.RowNames[r]), label, nameRef));
        }
        Dictionary<int, string> slugs = LineSlugs(lines.Select(l => (l.Id, l.Label)).ToList());

        JsonObject lineJson = new JsonObject();
        JsonObject itemsJson = new JsonObject();
        foreach ((int lineId, string label, int manfRef) in lines)
        {
            List<Row> lineRows = rows.GetValueOrDefault(lineId, new List<Row>());
            Dictionary<string, string> names = new Dictionary<string, string>();
            Dictionary<string, (int Variant, int Material)> looks = new Dictionary<string, (int, int)>();
            JsonObject modifiers = new JsonObject();
            foreach (Row row in lineRows)
            {
                if (row.Effect == "GE_Item_Name" && row.Property.StartsWith("GP_Manf_Armor_Name"))
                {
                    names[row.Property[^1..].ToLowerInvariant()] = Me1Talk.Text(engine, int.Parse(row.Values[0]));
                }
                else if (row.Property.StartsWith("GP_ArmorAppr_"))
                {
                    string group = row.Property["GP_ArmorAppr_".Length..];
                    (int v, int m) = looks.GetValueOrDefault(group, (0, 0));
                    int value = int.Parse(row.Values[0]);
                    looks[group] = row.Effect == "GE_Armor_ModelVariant_O" ? (value, m) : (v, value);
                }
                else if (effects.TryGetValue(row.Effect, out Effect effect) && effect.Kind != "OTHER" && row.Values[0] != "")
                {
                    modifiers[row.Effect] = Numbers(row.Values);
                }
            }
            lineJson[slugs[lineId]] = new JsonObject
            {
                ["label"] = label,
                ["manufacturer"] = Me1Talk.Text(engine, manfRef),
                ["raw"] = modifiers,
            };

            foreach ((int baseItem, string race, string weight) in Wearers)
            {
                string lookRace = race == "salarian" ? "human" : race;
                string w = weight.ToUpperInvariant();
                JsonObject lookJson = new JsonObject();
                foreach (string group in LookGroups[lookRace])
                {
                    if (looks.TryGetValue(group + w, out (int Variant, int Material) look))
                        lookJson[group] = new JsonArray(look.Variant, look.Material);
                }
                if (lookJson.Count == 0 || !names.ContainsKey(weight))
                    continue;

                JsonObject stats = MergeArmor(rows[baseItem], lineRows, effects);
                string id = $"armor_{slugs[lineId]}_{race}_{weight}";
                JsonObject entry = new JsonObject
                {
                    ["name"] = names[weight],
                    ["line"] = slugs[lineId],
                    ["race"] = race,
                    ["weight"] = weight,
                    ["base"] = baseItem,
                    ["stats"] = stats,
                };
                // Quarians keep the creator's suit, and salarians get their own looks later.
                if (race != "quarian" && race != "salarian")
                    entry["looks"] = lookJson;
                itemsJson[id] = entry;
            }
        }

        return new JsonObject
        {
            ["source"] = "LE1 Engine.pcc BIOG_2DA_Equipment_X (Items_Items, Items_Manufacturer, Items_ItemEffectLevels); generated by LexExport items",
            ["bases"] = bases,
            ["lines"] = lineJson,
            ["items"] = Sorted(itemsJson),
        };
    }

    // Every attribute the base item and the line touch, per tier: (base + sums) × (1 + fractions) × layers.
    private static JsonObject MergeArmor(List<Row> baseRows, List<Row> lineRows, Dictionary<string, Effect> effects)
    {
        Dictionary<string, double[]> baseValue = new Dictionary<string, double[]>();
        Dictionary<string, double[]> sums = new Dictionary<string, double[]>();
        Dictionary<string, double[]> fractions = new Dictionary<string, double[]>();
        Dictionary<string, double[]> layers = new Dictionary<string, double[]>();
        List<string> order = new List<string>();

        foreach (Row row in baseRows.Concat(lineRows))
        {
            if (!effects.TryGetValue(row.Effect, out Effect effect) || effect.Kind == "OTHER" || row.Values[0] == "")
                continue;
            if (!double.TryParse(row.Values[0], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                continue;
            if (!order.Contains(effect.Attribute))
                order.Add(effect.Attribute);
            double[] values = row.Values.Select(Number).ToArray();
            switch (effect.Kind)
            {
                case "BASE":
                    Accumulate(baseValue, effect.Attribute, values, 0.0, (a, b) => a + b);
                    break;
                case "SUM":
                    Accumulate(sums, effect.Attribute, values, 0.0, (a, b) => a + b);
                    break;
                case "FRACTIONAL":
                    Accumulate(fractions, effect.Attribute, values, 0.0, (a, b) => a + b);
                    break;
                case "LAYER":
                    Accumulate(layers, effect.Attribute, values, 1.0, (a, b) => a * b);
                    break;
            }
        }

        JsonObject stats = new JsonObject();
        foreach (string attribute in order)
        {
            // A pawn attribute with no base row (biotic resistance) starts at 1, a multiplier;
            // anything else at 0.
            double start = layers.ContainsKey(attribute) && !baseValue.ContainsKey(attribute) ? 1.0 : 0.0;
            JsonArray tiers = new JsonArray();
            for (int t = 0; t < Tiers; t++)
            {
                double value = baseValue.TryGetValue(attribute, out double[] b) ? b[t] : start;
                value += sums.TryGetValue(attribute, out double[] s) ? s[t] : 0.0;
                value *= 1.0 + (fractions.TryGetValue(attribute, out double[] f) ? f[t] : 0.0);
                value *= layers.TryGetValue(attribute, out double[] l) ? l[t] : 1.0;
                tiers.Add(Math.Round(value, 6));
            }
            stats[attribute.StartsWith("m_") ? attribute[2..] : attribute] = tiers;
        }
        return stats;
    }

    private static void Accumulate(Dictionary<string, double[]> into, string key, double[] values, double start, Func<double, double, double> op)
    {
        if (!into.TryGetValue(key, out double[] current))
        {
            current = Enumerable.Repeat(start, Tiers).ToArray();
            into[key] = current;
        }
        for (int t = 0; t < Tiers; t++)
            current[t] = op(current[t], values[t]);
    }

    // Manf_Aldrin_Armor_Onyx → "onyx"; a name two lines share gets the maker's too
    // ("predator_hk", "predator_armax"); Spectre01_Armor → "spectre1".
    private static Dictionary<int, string> LineSlugs(List<(int Id, string Label)> lines)
    {
        Dictionary<int, (string Maker, string Name)> parts = new Dictionary<int, (string, string)>();
        foreach ((int id, string label) in lines)
        {
            string[] bits = label.Split('_');
            // Manf_<Maker>_Armor_<Name>, Manf_<Maker>_Weap, or Manf_Spectre01_Armor.
            string maker = bits[1].ToLowerInvariant();
            string name = bits.Length >= 4 ? bits[3].ToLowerInvariant() : maker.Replace("0", "");
            parts[id] = (maker, name);
        }
        Dictionary<int, string> slugs = new Dictionary<int, string>();
        foreach ((int id, (string maker, string name)) in parts)
        {
            bool shared = parts.Count(p => p.Value.Name == name) > 1;
            slugs[id] = shared ? $"{name}_{maker}" : name;
        }
        return slugs;
    }

    // ---------------------------------------------------------------- weapons

    private static JsonObject BuildWeapons(IMEPackage engine, IMEPackage sfxGame, Bio2DA manufacturers,
        Dictionary<int, List<Row>> rows, Dictionary<string, Effect> effects)
    {
        // LE1's manufacturer line → stats classes.
        ExportEntry ranged = Export(sfxGame, "Default__BioWeaponRanged");
        Dictionary<int, List<ExportEntry>> bindings = new Dictionary<int, List<ExportEntry>>();
        foreach (StructProperty binding in ranged.GetProperty<ArrayProperty<StructProperty>>("StatsClassBindings"))
        {
            int manufacturer = binding.GetProp<IntProperty>("ManufacturerID").Value;
            if (sfxGame.GetEntry(binding.GetProp<ObjectProperty>("StatsClass").Value) is not ExportEntry statsClass)
                continue;
            if (!bindings.TryGetValue(manufacturer, out List<ExportEntry> list))
                bindings[manufacturer] = list = new List<ExportEntry>();
            if (!list.Contains(statsClass))
                list.Add(statsClass);
        }

        JsonObject itemsJson = new JsonObject();
        JsonObject lineJson = new JsonObject();
        for (int r = 0; r < manufacturers.RowCount; r++)
        {
            string label = Cell(manufacturers, r, "Label");
            int lineId = int.Parse(manufacturers.RowNames[r]);
            int manfRef = int.Parse(Cell(manufacturers, r, "Name"));
            if (!label.EndsWith("_Weap") || manfRef <= 0)
                continue;
            List<Row> lineRows = rows.GetValueOrDefault(lineId, new List<Row>());
            JsonObject modifiers = new JsonObject();
            foreach (Row row in lineRows)
            {
                if (effects.TryGetValue(row.Effect, out Effect effect) && effect.Kind != "OTHER" && row.Values[0] != ""
                    && double.TryParse(row.Values[0], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    modifiers[row.Effect] = Numbers(row.Values);
            }
            string manufacturer = Me1Talk.Text(engine, manfRef);
            JsonArray bound = new JsonArray();
            lineJson[label] = new JsonObject
            {
                ["manufacturer"] = manufacturer,
                ["raw"] = modifiers,
                ["stats_classes"] = bound,
            };

            foreach (ExportEntry statsClass in bindings.GetValueOrDefault(lineId, new List<ExportEntry>()))
            {
                bound.Add(statsClass.ObjectName.Instanced);
                List<ExportEntry> chain = ClassChain(statsClass);
                (string type, string slot, string prefix, int baseItem, string baseClass) = WeaponTypes
                    .FirstOrDefault(w => chain.Any(c => c.ObjectName.Instanced == w.BaseClass));
                if (type == null)
                {
                    Console.Error.WriteLine($"{statsClass.ObjectName.Instanced}: no weapon type");
                    continue;
                }
                string modelName = ModelName(statsClass.ObjectName.Instanced);
                string id = $"{prefix}_{modelName.ToLowerInvariant()}";
                // One item per stats class. The three Spectre lines share theirs (LE1 ignores ME1's
                // line modifiers); the priciest (Master Gear) names and prices it.
                JsonArray price = PriceRow(rows[baseItem], lineRows);
                if (itemsJson[id] is JsonObject existing && (double)existing["price"]![0]! >= (double)price[0]!)
                    continue;

                Row nameRow = lineRows.FirstOrDefault(row => row.Property == "GP_Manf_Weap_Name" + type);
                string name = nameRow != null ? Me1Talk.Text(engine, int.Parse(nameRow.Values[0])) : modelName;
                JsonObject raw = StatsDefaults(sfxGame, chain);
                itemsJson[id] = new JsonObject
                {
                    ["name"] = name,
                    ["slot"] = slot,
                    ["manufacturer"] = manufacturer,
                    ["line"] = label,
                    ["model"] = id,
                    ["price"] = price,
                    ["source"] = new JsonObject
                    {
                        ["game"] = "LE1",
                        ["class"] = statsClass.ObjectName.Instanced,
                        ["raw"] = raw,
                    },
                };
            }
        }

        return new JsonObject
        {
            ["source"] = "LE1 SFXGame.pcc Default__SFXWeaponStats_* (bound per line by Default__BioWeaponRanged.StatsClassBindings) and Engine.pcc BIOG_2DA_Equipment_X prices; generated by LexExport items",
            ["lines"] = lineJson,
            ["items"] = Sorted(itemsJson),
        };
    }

    // SFXWeaponStats_StrikerPistol → "Striker", _AvengerSniperRifle → "Avenger", _Kessler → "Kessler".
    private static string ModelName(string className)
    {
        string name = className["SFXWeaponStats_".Length..];
        foreach (string suffix in new[] { "AssaultRifle", "SniperRifle", "Pistol", "Shotgun" })
        {
            if (name.Length > suffix.Length && name.EndsWith(suffix))
                return name[..^suffix.Length];
        }
        return name;
    }

    // The class and its parents in this package, nearest first.
    private static List<ExportEntry> ClassChain(ExportEntry statsClass)
    {
        List<ExportEntry> chain = new List<ExportEntry>();
        ExportEntry current = statsClass;
        while (current != null)
        {
            chain.Add(current);
            current = current.SuperClass as ExportEntry;
        }
        return chain;
    }

    // The gun's numbers: every scalar, enum, and range on the class's defaults, a parent's
    // where the class doesn't set it. Ranges ([tier I, tier X], X/Y structs) become pairs,
    // curves [[in, out], ...].
    private static JsonObject StatsDefaults(IMEPackage pcc, List<ExportEntry> chain)
    {
        JsonObject raw = new JsonObject();
        foreach (ExportEntry cls in chain)
        {
            ExportEntry defaults = pcc.Exports.FirstOrDefault(e => e.InstancedFullPath == "Default__" + cls.ObjectName.Instanced);
            if (defaults == null)
                continue;
            foreach (Property p in defaults.GetProperties())
            {
                string key = p.Name.Instanced;
                if (raw.ContainsKey(key) || SkippedWeaponProps.Any(s => key.Contains(s)))
                    continue;
                JsonNode value = PropertyValue(p);
                if (value != null)
                    raw[key] = value;
            }
        }
        return Sorted(raw);
    }

    private static JsonNode PropertyValue(Property p)
    {
        switch (p)
        {
            case FloatProperty f:
                return Float(f.Value);
            case IntProperty i:
                return i.Value;
            case BoolProperty b:
                return b.Value;
            case EnumProperty en:
                return Unprefix(en.Value.Instanced);
            case ByteProperty by:
                return by.Value;
            case StructProperty sp when sp.GetProp<FloatProperty>("X") is FloatProperty x && sp.GetProp<FloatProperty>("Y") is FloatProperty y:
                return new JsonArray(Float(x.Value), Float(y.Value));
            case StructProperty sp when sp.GetProp<ArrayProperty<StructProperty>>("Points") is ArrayProperty<StructProperty> points:
                JsonArray curve = new JsonArray();
                foreach (StructProperty point in points)
                    curve.Add(new JsonArray(Float(point.GetProp<FloatProperty>("InVal").Value), Float(point.GetProp<FloatProperty>("OutVal").Value)));
                return curve;
            case ArrayProperty<StructProperty> structs when structs.Count > 0:
                // Arrays of plain-number structs (aim modes and the like) stay as objects.
                JsonArray list = new JsonArray();
                foreach (StructProperty s in structs)
                {
                    JsonObject o = new JsonObject();
                    foreach (Property c in s.Properties)
                    {
                        JsonNode v = PropertyValue(c);
                        if (v != null)
                            o[c.Name.Instanced] = v;
                    }
                    list.Add(o);
                }
                return list;
            default:
                return null;
        }
    }

    // FireMode_SemiAuto → "SemiAuto", as ItemCatalog has always stored it.
    private static string Unprefix(string value)
    {
        int underscore = value.IndexOf('_');
        return value.StartsWith("FireMode_") && underscore > 0 ? value[(underscore + 1)..] : value;
    }

    // The base weapon item's GE_Item_Price × (1 + the line's GE_Item_Price_F), per tier.
    private static JsonArray PriceRow(List<Row> baseRows, List<Row> lineRows)
    {
        Row priceRow = baseRows.First(r => r.Effect == "GE_Item_Price");
        Row fraction = lineRows.FirstOrDefault(r => r.Effect == "GE_Item_Price_F");
        JsonArray price = new JsonArray();
        for (int t = 0; t < Tiers; t++)
        {
            double f = fraction != null && fraction.Values[t] != "" ? Number(fraction.Values[t]) : 0.0;
            price.Add(Math.Round(Number(priceRow.Values[t]) * (1.0 + f), 4));
        }
        return price;
    }

    // ---------------------------------------------------------------- tables

    private static Dictionary<string, Effect> ReadEffects(Bio2DA table)
    {
        Dictionary<string, Effect> effects = new Dictionary<string, Effect>();
        for (int r = 0; r < table.RowCount; r++)
        {
            Dictionary<string, string> props = new Dictionary<string, string>();
            for (int k = 1; k <= 5; k++)
            {
                string name = Cell(table, r, "Property" + k);
                if (name != "")
                    props[name] = Cell(table, r, "Value" + k);
            }
            Effect effect = new Effect();
            if (Cell(table, r, "Class") == "BioGameEffectAttributeFloat" && props.TryGetValue("m_attributeName", out string attribute))
            {
                effect.Attribute = attribute;
                string aspect = props.GetValueOrDefault("m_aspect", "");
                string modifier = props.GetValueOrDefault("m_modifier", "");
                effect.Kind = aspect == "BIO_ATTRIBUTE_ASPECT_BASE" ? "BASE"
                    : modifier == "BIO_ATTR_MOD_SUM" ? "SUM"
                    : modifier == "BIO_ATTR_MOD_FRACTIONAL" ? "FRACTIONAL"
                    : modifier == "BIO_ATTR_MOD_LAYER" ? "LAYER"
                    : "OTHER";
            }
            else
            {
                effect.Kind = "OTHER";
            }
            effects[Cell(table, r, "Label")] = effect;
        }
        return effects;
    }

    private static Dictionary<int, List<Row>> ReadLevels(Bio2DA table)
    {
        Dictionary<int, List<Row>> rows = new Dictionary<int, List<Row>>();
        for (int r = 0; r < table.RowCount; r++)
        {
            string itemText = Cell(table, r, "Item");
            if (itemText == "")
                continue;
            int item = int.Parse(itemText);
            Row row = new Row
            {
                Property = Cell(table, r, "GamePropertyLabel"),
                Effect = Cell(table, r, "GameEffectLabel"),
            };
            for (int t = 0; t < Tiers; t++)
                row.Values[t] = Cell(table, r, "Level" + (t + 1));
            if (!rows.TryGetValue(item, out List<Row> list))
                rows[item] = list = new List<Row>();
            list.Add(row);
        }
        return rows;
    }

    private static Bio2DA Table(IMEPackage pcc, string path) => new Bio2DA(Export(pcc, path));

    private static ExportEntry Export(IMEPackage pcc, string path) =>
        pcc.Exports.First(e => e.InstancedFullPath.Equals(path, StringComparison.OrdinalIgnoreCase));

    private static string Cell(Bio2DA table, int row, string column)
    {
        int c = Array.IndexOf(table.ColumnNames.ToArray(), column);
        return c < 0 ? "" : table[row, c]?.DisplayableValue ?? "";
    }

    private static double Number(string text) =>
        text == "" ? 0.0 : double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);

    private static JsonArray Numbers(string[] values)
    {
        JsonArray list = new JsonArray();
        foreach (string v in values)
        {
            if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                list.Add(Math.Round(d, 6));
            else
                list.Add(v);
        }
        return list;
    }

    // A float as its shortest exact text (40.9, not 40.900002).
    private static double Float(float value) =>
        double.Parse(value.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    private static JsonObject Sorted(JsonObject o)
    {
        JsonObject sorted = new JsonObject();
        foreach (KeyValuePair<string, JsonNode> pair in o.OrderBy(p => p.Key, StringComparer.Ordinal).ToList())
        {
            o.Remove(pair.Key);
            sorted[pair.Key] = pair.Value;
        }
        return sorted;
    }

    private static void Write(string path, JsonObject json)
    {
        string text = json.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, text.Replace("\r\n", "\n") + "\n");
    }
}
