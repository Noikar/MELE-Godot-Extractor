using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using LegendaryExplorerCore.Coalesced;

namespace LexExport;

// `difficulty <out folder>`: ME3's difficulty numbers, written as committed JSON
// (Core/Combat/Data/difficulty.json: numbers and names only).
//
// LE3's Coalesced.bin holds biodifficulty.ini. Its sfxgame.sfxdifficultyhandler section lists
// the 5 single-player difficulties (level1difficultydata .. level5: Narrative, Casual, Normal,
// Hardcore, Insanity) and sfxgamempcontent.sfxdifficultyhandlermp the 3 multiplayer ones
// (Bronze, Silver, Gold), each a list of categories (Global, GethTrooper, ...) whose stats are
// a StatRange (X, Y). SFXDifficultyHandler.GetFloatAtDifficulty reads a stat as
// GetRangeValueByPct(StatRange, DifficultyScore), the score being the player's level over the
// section's maxplayerlevel (60 single-player, 20 multiplayer): X at level 1, Y at the top.
public static class DifficultyCommand
{
    private static readonly (string Section, string Mode, string[] Names)[] Sections =
    [
        ("sfxgame.sfxdifficultyhandler", "sp", ["narrative", "casual", "normal", "hardcore", "insanity"]),
        ("sfxgamempcontent.sfxdifficultyhandlermp", "mp", ["bronze", "silver", "gold"]),
    ];

    private static readonly Regex CategoryPattern = new Regex("Category=\"([^\"]+)\"");
    private static readonly Regex StatPattern = new Regex(
        "StatName=\"([^\"]+)\",StatRange=\\(X=([-0-9.eE+]+)f?,Y=([-0-9.eE+]+)f?\\)");

    public static int Run(string outFolder)
    {
        string bin = Program.ResolvePackage("ME3/Coalesced.bin");
        Dictionary<string, string> files;
        using (FileStream stream = File.OpenRead(bin))
            files = CoalescedConverter.DecompileGame3ToMemory(stream);
        string xml = files.First(f => Path.GetFileName(f.Key).Equals("BioDifficulty.xml", StringComparison.OrdinalIgnoreCase)).Value;
        XDocument document = XDocument.Parse(xml);

        JsonObject modes = new JsonObject();
        JsonObject difficulties = new JsonObject();
        foreach ((string sectionName, string mode, string[] names) in Sections)
        {
            XElement section = document.Descendants("Section").First(s => (string)s.Attribute("name") == sectionName);
            XElement Property(string name) => section.Elements("Property").FirstOrDefault(p => (string)p.Attribute("name") == name);
            int maxLevel = int.Parse(Property("maxplayerlevel")?.Value ?? "1", CultureInfo.InvariantCulture);
            modes[mode] = new JsonObject
            {
                ["max_player_level"] = maxLevel,
                ["difficulties"] = new JsonArray(names.Select(n => (JsonNode)n).ToArray()),
            };
            for (int level = 0; level < names.Length; level++)
            {
                XElement data = Property($"level{level + 1}difficultydata")
                    ?? throw new InvalidDataException($"{sectionName} has no level{level + 1}difficultydata");
                // A category listed twice keeps the later stats, as an ini merge would.
                SortedDictionary<string, SortedDictionary<string, (float X, float Y)>> categories =
                    new SortedDictionary<string, SortedDictionary<string, (float, float)>>(StringComparer.Ordinal);
                foreach (XElement value in data.Elements("Value"))
                {
                    Match category = CategoryPattern.Match(value.Value);
                    if (!category.Success)
                        continue;
                    if (!categories.TryGetValue(category.Groups[1].Value, out SortedDictionary<string, (float, float)> stats))
                    {
                        stats = new SortedDictionary<string, (float, float)>(StringComparer.Ordinal);
                        categories[category.Groups[1].Value] = stats;
                    }
                    foreach (Match stat in StatPattern.Matches(value.Value))
                    {
                        stats[stat.Groups[1].Value] = (float.Parse(stat.Groups[2].Value, CultureInfo.InvariantCulture),
                            float.Parse(stat.Groups[3].Value, CultureInfo.InvariantCulture));
                    }
                }
                JsonObject categoriesJson = new JsonObject();
                foreach ((string category, SortedDictionary<string, (float X, float Y)> stats) in categories)
                {
                    JsonObject statsJson = new JsonObject();
                    foreach ((string stat, (float x, float y)) in stats)
                        statsJson[stat] = new JsonArray(x, y);
                    categoriesJson[category] = statsJson;
                }
                difficulties[names[level]] = new JsonObject { ["mode"] = mode, ["categories"] = categoriesJson };
                Console.WriteLine($"{names[level]}: {categories.Count} categories, {categories.Sum(c => c.Value.Count)} stats");
            }
        }

        JsonObject root = new JsonObject
        {
            ["source"] = "LE3 Coalesced.bin biodifficulty.ini (sfxgame.sfxdifficultyhandler, sfxgamempcontent.sfxdifficultyhandlermp); each stat [level 1, max level]; generated by LexExport difficulty",
            ["modes"] = modes,
            ["difficulties"] = difficulties,
        };
        Directory.CreateDirectory(outFolder);
        string text = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).Replace("\r\n", "\n");
        // Each [x, y] pair on one line.
        text = Regex.Replace(text, @"\[\n\s*([-0-9.eE+]+),\n\s*([-0-9.eE+]+)\n\s*\]", "[$1, $2]");
        File.WriteAllText(Path.Combine(outFolder, "difficulty.json"), text + "\n");
        return 0;
    }
}
