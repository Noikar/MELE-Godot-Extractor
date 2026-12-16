using System.Numerics;
using System.Text.Json.Nodes;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;

namespace LexExport;

// ---------------------------------------------------------------
// COMBAT ZONES (--paths): the volumes that keep a squad's fight in one part of the map
// ---------------------------------------------------------------
//
// ME3 gives each squad a list of combat zones and its AI only takes cover inside them
// (CovGoal_CombatZones, native). They're brush volumes: SFXCombatZone in ME3's multiplayer maps,
// BioPlaypenVolume / BioPlaypenVolumeAdditive in single-player ones. The path builder records
// which volumes hold each cover slot in its CoverSlotMarker's Volumes list (UE3's encompassing
// volumes: blocking and trigger volumes too, in no fixed order), by Actor within a level and by
// Guid across levels; the log checks those lists against a point-in-hull test.

public partial class LevelBuilder
{
    private static readonly Dictionary<string, string> ZoneKinds = new Dictionary<string, string>
    {
        ["SFXCombatZone"] = "combat",
        ["BioPlaypenVolume"] = "playpen",
        ["BioPlaypenVolumeAdditive"] = "playpen_additive",
    };

    private sealed class ZoneInfo
    {
        public string Key;              // NavKey of the volume actor
        public string GuidKey;          // its CombatZoneGuid, for references across levels
        public string Name;
        public string Kind;
        public List<Vector3[]> Triangles = new List<Vector3[]>();   // per convex piece, glTF space, 3 points per face
    }

    private readonly List<ZoneInfo> _zones = new List<ZoneInfo>();

    private static bool IsZoneClass(string className) => ZoneKinds.ContainsKey(className);

    // A sublevel's combat zones (called beside AddCover).
    private void AddZones(IMEPackage pcc)
    {
        foreach (ExportEntry actor in pcc.Exports.Where(e => IsZoneClass(e.ClassName)))
        {
            PropertyCollection props = actor.GetProperties();
            if (props.GetProp<ObjectProperty>("BrushComponent") is not ObjectProperty brushRef
                || !pcc.TryGetUExport(brushRef.Value, out ExportEntry brush)
                || brush.GetProperties().GetProp<StructProperty>("BrushAggGeom") is not StructProperty agg)
                continue;
            Matrix4x4 actorToWorld = UnrealTransform.ActorToWorld(props);
            ZoneInfo zone = new ZoneInfo
            {
                Key = NavKey(pcc, actor),
                GuidKey = GuidKey(props.GetProp<StructProperty>("CombatZoneGuid")),
                Name = actor.ObjectName.Instanced,
                Kind = ZoneKinds[actor.ClassName],
            };
            foreach (StructProperty convex in agg.GetProp<ArrayProperty<StructProperty>>("ConvexElems") ?? Enumerable.Empty<StructProperty>())
            {
                Vector3[] points = (convex.GetProp<ArrayProperty<StructProperty>>("VertexData") ?? Enumerable.Empty<StructProperty>())
                    .Select(p => UnrealSpace.Position(Vector3.Transform(UnrealTransform.Vector(p), actorToWorld))).ToArray();
                int[] faces = (convex.GetProp<ArrayProperty<IntProperty>>("FaceTriData") ?? Enumerable.Empty<IntProperty>())
                    .Select(i => i.Value).ToArray();
                if (points.Length < 4 || faces.Length < 12 || faces.Any(i => i < 0 || i >= points.Length))
                    continue;
                zone.Triangles.Add(faces.Select(i => points[i]).ToArray());
            }
            if (zone.Triangles.Count > 0)
                _zones.Add(zone);
        }
    }

    // A cover marker's encompassing volumes that may be zones: within a level by actor (only
    // zone classes are kept), across levels by guid (matched to a zone's CombatZoneGuid later).
    private static List<string> MarkerZoneKeys(IMEPackage pcc, PropertyCollection markerProps)
    {
        List<string> keys = new List<string>();
        foreach (StructProperty volume in markerProps.GetProp<ArrayProperty<StructProperty>>("Volumes") ?? new ArrayProperty<StructProperty>("Volumes"))
        {
            if (pcc.TryGetUExport(volume.GetProp<ObjectProperty>("Actor")?.Value ?? 0, out ExportEntry actor))
            {
                if (IsZoneClass(actor.ClassName))
                    keys.Add(NavKey(pcc, actor));
            }
            else if (GuidKey(volume.GetProp<StructProperty>("Guid")) is string guid)
                keys.Add(guid);
        }
        return keys;
    }

    // Each zone's index, by its actor key and its guid.
    private Dictionary<string, int> ZoneIndex()
    {
        Dictionary<string, int> index = new Dictionary<string, int>();
        for (int i = 0; i < _zones.Count; i++)
        {
            index[_zones[i].Key] = i;
            if (_zones[i].GuidKey != null)
                index[_zones[i].GuidKey] = i;
        }
        return index;
    }

    // "me_zones": [{ "name", "kind", "hulls": [[x, y, z, ...] per convex piece: 3 points a face] }].
    private JsonArray WriteZones()
    {
        JsonArray zones = new JsonArray();
        foreach (ZoneInfo zone in _zones)
        {
            JsonArray hulls = new JsonArray();
            foreach (Vector3[] triangles in zone.Triangles)
            {
                JsonArray flat = new JsonArray();
                foreach (Vector3 p in triangles)
                {
                    flat.Add(p.X);
                    flat.Add(p.Y);
                    flat.Add(p.Z);
                }
                hulls.Add(flat);
            }
            zones.Add(new JsonObject { ["name"] = zone.Name, ["kind"] = zone.Kind, ["hulls"] = hulls });
        }
        return zones;
    }

    // Whether a point is inside one of a zone's convex pieces: on the inner side of every face,
    // each face's normal turned away from its piece's middle (so winding doesn't matter).
    private static bool ZoneContains(ZoneInfo zone, Vector3 point)
    {
        foreach (Vector3[] triangles in zone.Triangles)
        {
            Vector3 middle = Vector3.Zero;
            foreach (Vector3 p in triangles)
                middle += p;
            middle /= triangles.Length;
            bool inside = true;
            for (int i = 0; i + 2 < triangles.Length && inside; i += 3)
            {
                Vector3 normal = Vector3.Cross(triangles[i + 1] - triangles[i], triangles[i + 2] - triangles[i]);
                if (normal.LengthSquared() < 1e-12f)
                    continue;
                if (Vector3.Dot(normal, middle - triangles[i]) > 0f)
                    normal = -normal;
                inside = Vector3.Dot(normal, point - triangles[i]) <= 0.01f;
            }
            if (inside)
                return true;
        }
        return false;
    }

    // The log: each zone and how many slots its markers place in it, and how many disagree with
    // the point-in-hull test (listed but outside, or inside but not listed).
    private string ZoneSummary()
    {
        if (_zones.Count == 0)
            return "Zones: none.";
        Dictionary<string, int> index = ZoneIndex();
        int[] listed = new int[_zones.Count];
        int listedOutside = 0, insideUnlisted = 0;
        foreach (CoverSlotInfo slot in _coverLinks.SelectMany(l => l.Slots))
        {
            HashSet<int> mine = slot.ZoneKeys.Where(index.ContainsKey).Select(k => index[k]).ToHashSet();
            for (int z = 0; z < _zones.Count; z++)
            {
                bool inside = ZoneContains(_zones[z], slot.At);
                if (mine.Contains(z))
                {
                    listed[z]++;
                    if (!inside)
                        listedOutside++;
                }
                else if (inside)
                    insideUnlisted++;
            }
        }
        string each = string.Join(", ", _zones.Select((z, i) => $"{i} {z.Name} ({z.Kind}, {z.Triangles.Count} pieces): {listed[i]} slots"));
        return $"Zones: {_zones.Count}: {each}; markers listed outside their zone {listedOutside}, inside a zone but not listed {insideUnlisted}.";
    }
}
