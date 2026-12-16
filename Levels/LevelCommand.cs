using System.Diagnostics;
using System.IO.Enumeration;
using System.Numerics;
using System.Text.Json.Nodes;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.Classes;
using SharpGLTF.Geometry;
using SharpGLTF.Geometry.VertexTypes;
using SharpGLTF.Materials;
using SharpGLTF.Memory;
using SharpGLTF.Scenes;

namespace LexExport;

using VERTEX = VertexBuilder<VertexPositionNormalTangent, VertexTexture2, VertexEmpty>;
using VERTEX_LIT = VertexBuilder<VertexPositionNormalTangent, VertexColor1Texture4, VertexEmpty>;
using COLLISION_VERTEX = VertexBuilder<VertexPosition, VertexEmpty, VertexEmpty>;

// Exports the static world of one or more level packages (usually a level's streamed
// sublevels) into a single .glb:
//
//   <package>/<actor>    every static mesh instance, sharing one glTF mesh per StaticMesh
//   Lights/<light>       point, spot, and directional lights (KHR_lights_punctual), with the
//                        original Unreal values in each node's extras
//   Markers/<tag>        player start locations, named by their Tag (e.g. start_sta60_01)
//   LightmapPages/Page_<n>_<map>  the original game's texture lightmaps (see AddRenderInstance)
//   Particles/<actor>    particle emitters, each with its system's description in its extras
//                        ("me_particles", see ParticleExport)
//   ParticleAssets/<asset>  what the emitters draw: a particle mesh, or a unit quad carrying a
//                        sprite material ("particle_asset": its key, in the node's extras)
//   Placeables/<package>_<actor>  skeletal placeables (BioDoors, consoles), each an empty node
//                        whose extras ("placeable") name its asset and carry its state machine
//   Decals/<package>_<actor>_<n>  static decals: one mesh per receiver, the receiver geometry
//                        the game cooked for it, lit by the receiver's lightmap (see AddDecal)
//   Pawns/<package>_<actor>  ambient NPCs (--npcs), each an empty node naming its model and clip
//                        (see LevelPawns.cs; the models are PawnAsset_<n> scene roots)
//   Vfx/<package>_<actor>_vfx<n>  placeables' mesh effects (holograms), each a group of mesh
//                        instances shown in some of its placeable's states (see AddPlaceableEffects)
//   Merged/<package>/<chunk>  the static meshes drawn with ME1's lightmaps, merged in world space
//                        by material, lightmap, and world cell, with a piece index (see LevelMerge.cs);
//                        their instances' other sections stay under <package>/<actor>
//
// Beside the Level root, each skeletal placeable model is a scene root of its own,
// PlaceableAsset_<mesh> ("placeable_asset": its name in the extras): its skeleton, skinned
// mesh, and every clip of its anim sets, which the game clones per placeable. The sounds its
// clips trigger ("placeable_sounds") are written beside the .glb (or to --sounds) as .ogg files. They can't sit
// under Level: SharpGLTF 1.0.3 requires every node name in a skin's tree to be unique, and
// actor and bone names repeat across sublevels and models.
//   Collision/Hull_<n>   one convex hull each, in world space: a mesh's simplified collision
//                        or a blocking volume
//   Collision/Trimesh_<package>  per-triangle collision, in world space, of the meshes that
//                        block the player with their full geometry
//   Collision/Trimesh_<package>_Weapons, and hulls with "weapons_only": the collision of meshes
//                        that stop only zero-extent traces (weapons, sight): BlockNonZeroExtent
//                        off, BlockZeroExtent on (ME3 leaves capsules to blocking volumes)
//
// The game's level loader turns the Collision meshes into physics shapes and drops them.
// Which collision a mesh uses follows Unreal 3's rule for actor movement: the simplified
// hulls when the StaticMesh sets UseSimpleBoxCollision and has any, else its triangles.
//
// Each mesh instance also carries the original game's precomputed lighting, which the
// loader can draw instead of lighting the level itself (the game's original-lighting mode).
public static class LevelCommand
{
    // args: package paths (wildcards allowed in the file name, e.g. ME1/BIOA_STA60_??_LAY.pcc),
    // "--max-texture <px>" (largest texture side to embed, default 1024; 0 = full size), and
    // "--markers <package> <tag pattern>" (start locations from another package, usually the
    // persistent level that holds a whole location's, e.g. ME1/BIOA_STA00.pcc start_sta60_*),
    // "--transit <package> <tag pattern>" (the Rapid Transit's arrival stages, likewise, e.g.
    // ME1/BIOA_STA00.pcc stage_callCab?),
    // "--sounds <dir>" (where placeables' and ambient sounds go; default: the .glb's folder),
    // "--npcs <tag patterns>" (comma-separated BioPawn Tags to export as NPCs, e.g. *_amb_*,Keeper),
    // and "--music-volumes <package> <MusicIDs>" (the BioMusicVolumes of another package, usually
    // the persistent level, whose MusicID is one of the comma-separated IDs; see LevelAudio.cs),
    // and "--stream-volumes <package>" (the BioTriggerStreams of another package, usually the
    // persistent level, that show the level's chunks; see LevelAudio.cs), "--merge-cell <m>"
    // (the merged chunks' world cell size in meters, default 32; 0 leaves every mesh separate),
    // and "--collision-bounds <min x,y,z> <max x,y,z>" (the playable area in glTF space, meters;
    // collision entirely outside it is dropped, see LevelBuilder.CollisionBounds), and
    // "--borrow <package> <actor patterns>" (only the comma-separated actors of another package,
    // wildcards allowed: ME1 keeps an elevator car in the package of the area it serves, so the
    // Presidium borrows the Citadel Tower's car from BIOA_STA70_01_PLC; "<actor>.<component>"
    // takes one component of a collection actor, such as one light; repeatable), each
    // optionally followed by "--borrow-clip <min x,y,z> <max x,y,z>" (glTF space: its meshes
    // keep only the triangles and collision touching that box, e.g. the bottom of a shaft).
    // "--streaming <package> <state>" keeps only the packages whose chunk the BioTriggerStreams
    // of another package (the persistent level) show in that streaming state (e.g. ME1/BIOA_STA00.pcc
    // Default: a normal visit), plus chunks no volume names at all (see StreamingFilter), and
    // "--streaming-extra <chunks>" (comma-separated) keeps those chunks too.
    // "--light-passes" exports the lights a level draws live over static shadow maps (LE3's MP
    // maps' sun and floodlights; see LevelBuilder.LightPasses).
    // "--paths" writes the level's walkable path network and enemy spawn points under Paths/
    // (LevelPawns.cs, WritePaths), which the server's NPCs walk.
    // "--exclude <package> <actors>" (comma-separated, wildcards allowed; repeatable) leaves those
    // actors of that package out entirely (Firebase White's Cerberus fighters flying overhead), or
    // with "<actor>.<component>" one component of a collection actor (the fighter on its helipad).
    // steps reports each package read, the build, and the save (and laterSteps more the caller
    // runs after it, such as the music) for the game's progress bar.
    public static int Run(string outPath, string[] args, EntrySteps steps = null, int laterSteps = 0)
    {
        LevelBuilder.DroppedSections.Clear();
        List<string> patterns = new List<string>();
        List<(string Package, string Tags)> markerSources = new List<(string Package, string Tags)>();
        List<(string Package, string Tags)> transitSources = new List<(string Package, string Tags)>();
        List<(string Package, string[] Ids)> musicSources = new List<(string Package, string[] Ids)>();
        List<string> streamSources = new List<string>();
        List<(string Package, string[] Actors, (Vector3, Vector3)? Clip)> borrowSources = new List<(string Package, string[] Actors, (Vector3, Vector3)? Clip)>();
        string npcs = null;
        (string Package, string State)? streaming = null;
        string[] streamingExtra = [];
        int maxTexture = 1024;
        float mergeCell = LevelBuilder.DefaultMergeCell;
        (Vector3, Vector3)? collisionBounds = null;
        bool lightPasses = false;
        bool paths = false;
        Dictionary<string, string[]> excluded = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        string soundsDir = Path.GetDirectoryName(Path.GetFullPath(outPath))!;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--max-texture" && i + 1 < args.Length)
                maxTexture = int.Parse(args[++i]);
            else if (args[i] == "--merge-cell" && i + 1 < args.Length)
                mergeCell = float.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture);
            else if (args[i] == "--sounds" && i + 1 < args.Length)
                soundsDir = args[++i];
            else if (args[i] == "--markers" && i + 2 < args.Length)
                markerSources.Add((args[++i], args[++i]));
            else if (args[i] == "--transit" && i + 2 < args.Length)
                transitSources.Add((args[++i], args[++i]));
            else if (args[i] == "--music-volumes" && i + 2 < args.Length)
                musicSources.Add((args[++i], args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
            else if (args[i] == "--stream-volumes" && i + 1 < args.Length)
                streamSources.Add(args[++i]);
            else if (args[i] == "--npcs" && i + 1 < args.Length)
                npcs = args[++i];
            else if (args[i] == "--streaming" && i + 2 < args.Length)
                streaming = (args[++i], args[++i]);
            else if (args[i] == "--streaming-extra" && i + 1 < args.Length)
                streamingExtra = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            else if (args[i] == "--collision-bounds" && i + 2 < args.Length)
                collisionBounds = (ParseVector(args[++i]), ParseVector(args[++i]));
            else if (args[i] == "--borrow" && i + 2 < args.Length)
                borrowSources.Add((args[++i], args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), null));
            else if (args[i] == "--borrow-clip" && i + 2 < args.Length && borrowSources.Count > 0)
                borrowSources[^1] = borrowSources[^1] with { Clip = (ParseVector(args[++i]), ParseVector(args[++i])) };
            else if (args[i] == "--light-passes")
                lightPasses = true;
            else if (args[i] == "--paths")
                paths = true;
            else if (args[i] == "--exclude" && i + 2 < args.Length)
                excluded[Path.GetFileNameWithoutExtension(args[++i])] = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            else
                patterns.Add(args[i]);
        }

        string[] files = patterns.SelectMany(ExpandPackages).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (streaming is (string streamPackage, string streamState))
        {
            using IMEPackage pcc = MEPackageHandler.OpenMEPackage(ExpandPackages(streamPackage).First());
            files = StreamingFilter(pcc, streamState, streamingExtra, files);
        }
        if (files.Length == 0)
        {
            Console.Error.WriteLine("No packages matched.");
            return 1;
        }

        LevelBuilder builder = new LevelBuilder(maxTexture, soundsDir)
        {
            MergeCell = mergeCell, CollisionBounds = collisionBounds, Steps = steps, LightPasses = lightPasses,
            Excluded = excluded, Paths = paths,
        };
        if (steps != null)
            steps.Total = files.Length + borrowSources.Count + 2 + laterSteps;
        if (npcs != null)
            builder.AddPawnPatterns(npcs);
        for (int f = 0; f < files.Length; f++)
        {
            steps?.Next($"Reading {Path.GetFileNameWithoutExtension(files[f])}");
            Console.WriteLine($"Reading {f + 1}/{files.Length} {Path.GetFileNameWithoutExtension(files[f])}");
            using IMEPackage pcc = MEPackageHandler.OpenMEPackage(files[f]);
            builder.AddPackage(pcc);
            ShaderAnalysis.Forget(pcc);
        }
        // Borrowed actors keep their own package's name, so their placeables, collision, and
        // lights' level restrictions read as they do in ME1.
        foreach ((string package, string[] actors, (Vector3, Vector3)? clip) in borrowSources)
        {
            string file = ExpandPackages(package).First();
            steps?.Next($"Reading {Path.GetFileNameWithoutExtension(file)}");
            Console.WriteLine($"Borrowing from {Path.GetFileNameWithoutExtension(file)}"
                + (clip is (Vector3 clipMin, Vector3 clipMax) ? $", clipped to {clipMin} .. {clipMax}" : ""));
            using IMEPackage pcc = MEPackageHandler.OpenMEPackage(file);
            builder.AddPackage(pcc, actors, clip);
            ShaderAnalysis.Forget(pcc);
        }
        foreach ((string package, string tags) in markerSources)
        {
            using IMEPackage pcc = MEPackageHandler.OpenMEPackage(ExpandPackages(package).First());
            builder.AddMarkers(pcc, tags);
        }
        foreach ((string package, string tags) in transitSources)
        {
            using IMEPackage pcc = MEPackageHandler.OpenMEPackage(ExpandPackages(package).First());
            builder.AddTransitStages(pcc, tags);
        }
        foreach ((string package, string[] ids) in musicSources)
        {
            using IMEPackage pcc = MEPackageHandler.OpenMEPackage(ExpandPackages(package).First());
            builder.AddMusicVolumes(pcc, ids);
        }
        HashSet<string> chunks = files.Select(f => LevelBuilder.Chunk(Path.GetFileNameWithoutExtension(f))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string package in streamSources)
        {
            using IMEPackage pcc = MEPackageHandler.OpenMEPackage(ExpandPackages(package).First());
            builder.AddStreamVolumes(pcc, chunks);
        }
        builder.Write(outPath);
        MaterialBaker.ForgetDecoded();
        return 0;
    }

    // The files whose chunk (LevelBuilder.Chunk) ME1 shows in a streaming state: some volume's
    // state of that name lists it in VisibleChunkNames (LoadChunkNames alone is loaded but hidden,
    // such as the Wards' 07toss cutscene set). A volume's first state named None counts as
    // Default (63 of the Citadel's 154 volumes, all free-roam ones). Chunks that no state of any
    // volume names are always kept (sublevels ME1 doesn't stream by volume), as are the extras.
    private static string[] StreamingFilter(IMEPackage pcc, string state, string[] extra, string[] files)
    {
        HashSet<string> shown = new HashSet<string>(extra, StringComparer.OrdinalIgnoreCase);
        HashSet<string> named = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ExportEntry actor in pcc.Exports.Where(e => e.ClassName == "BioTriggerStream"))
        {
            ArrayProperty<StructProperty> states = actor.GetProperties().GetProp<ArrayProperty<StructProperty>>("StreamingStates");
            for (int i = 0; i < (states?.Count ?? 0); i++)
            {
                PropertyCollection entry = states[i].Properties;
                string name = entry.GetProp<NameProperty>("StateName")?.Value.Instanced ?? "None";
                bool match = name.Equals(state, StringComparison.OrdinalIgnoreCase)
                    || (i == 0 && name == "None" && state.Equals("Default", StringComparison.OrdinalIgnoreCase));
                foreach (string list in (string[])["VisibleChunkNames", "LoadChunkNames", "UnloadChunkNames"])
                {
                    foreach (NameProperty chunk in entry.GetProp<ArrayProperty<NameProperty>>(list) ?? Enumerable.Empty<NameProperty>())
                    {
                        named.Add(chunk.Value.Instanced);
                        if (match && list == "VisibleChunkNames")
                            shown.Add(chunk.Value.Instanced);
                    }
                }
            }
        }

        List<string> kept = new List<string>();
        SortedSet<string> left = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in files)
        {
            string chunk = LevelBuilder.Chunk(Path.GetFileNameWithoutExtension(file));
            if (shown.Contains(chunk) || !named.Contains(chunk))
                kept.Add(file);
            else
                left.Add(chunk);
        }
        Console.WriteLine($"Streaming state {state} ({Path.GetFileNameWithoutExtension(pcc.FilePath)}): {kept.Count} of {files.Length} packages"
            + (left.Count > 0 ? $"; left out {string.Join(", ", left)}" : "")
            + (extra.Length > 0 ? $"; kept besides it {string.Join(", ", extra)}" : "") + ".");
        return kept.ToArray();
    }

    // "x,y,z" -> a vector, in the invariant culture.
    private static Vector3 ParseVector(string text)
    {
        float[] parts = text.Split(',').Select(p => float.Parse(p, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        return new Vector3(parts[0], parts[1], parts[2]);
    }

    // "ME1/BIOA_STA60_??_LAY.pcc" -> every matching package; localization packages are skipped.
    internal static IEnumerable<string> ExpandPackages(string pattern)
    {
        string path = Program.ResolvePackage(pattern);
        string name = Path.GetFileName(path);
        if (!name.Contains('*') && !name.Contains('?'))
            return File.Exists(path) ? [path] : throw new FileNotFoundException($"No package {path}.");
        return Directory.GetFiles(Path.GetDirectoryName(path)!, name)
            .Where(f => !Path.GetFileName(f).Contains("_LOC_", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);
    }
}

// Accumulates every package's actors into one scene. Static meshes drawn with ME1's lightmaps
// are merged into chunks under Merged/ (LevelMerge.cs).
public partial class LevelBuilder
{
    // A StaticMesh's LOD 0, read once and shared by every instance: its geometry in glTF
    // space and its collision in mesh-local Unreal space.
    private sealed class MeshGeometry
    {
        public string Name;
        public StaticMeshRenderData Lod;
        public Vector3[] GltfPositions;
        public Vector3[] Normals;
        public Vector4[] Tangents;               // glTF tangents (w: bitangent sign), Unreal's own tangent frame
        public Vector2[][] UVs;                  // [channel][vertex]
        public int LightmapChannel;              // the UV channel of its lightmap layout, 0 if none
        public bool LightmapInRange;             // it has one, and that layout stays within 0-1
        public bool FlipWinding;
        public BoxSphereBounds Bounds;           // the StaticMesh's own, in its local space
        public MaterialBuilder[] SectionMaterials; // per LOD element, from the mesh's own package; null = not drawn

        // The same geometry drawn with other section materials (particle meshes keep additive ones).
        public MeshGeometry WithMaterials(MaterialBuilder[] materials)
        {
            MeshGeometry copy = (MeshGeometry)MemberwiseClone();
            copy.SectionMaterials = materials;
            return copy;
        }
        public List<Vector3[]> Hulls;            // simplified collision, when the mesh uses it
        public Vector3[] Positions;              // for per-triangle collision
        public List<(int A, int B, int C)> CollisionTriangles;
        public bool[] Kept;                      // per triangle of Lod.IndexBuffer (index / 3), when clipped; null = all

        // Whether the triangle starting at Lod.IndexBuffer[i] is drawn.
        public bool Draws(long i) => Kept == null || Kept[i / 3];

        // Whether any triangle of a section is drawn.
        public bool DrawsSection(int s)
        {
            StaticMeshElement element = Lod.Elements[s];
            for (int t = 0; t < element.NumTriangles; t++)
            {
                if (Draws(element.FirstIndex + t * 3L))
                    return true;
            }
            return false;
        }

        // This instance's copy keeping only what touches a box in glTF space (a borrow's "clip"):
        // the triangles drawn, the per-triangle collision, and the hulls whose bounds reach it.
        // world: the instance's Unreal world matrix.
        public MeshGeometry Clipped(Matrix4x4 world, Vector3 boxMin, Vector3 boxMax)
        {
            MeshGeometry copy = (MeshGeometry)MemberwiseClone();
            Matrix4x4 toGltf = UnrealTransform.ToGltf(world);
            Vector3[] at = GltfPositions.Select(p => Vector3.Transform(p, toGltf)).ToArray();
            ushort[] indices = Lod.IndexBuffer;
            copy.Kept = new bool[indices.Length / 3];
            for (int k = 0; k < copy.Kept.Length; k++)
                copy.Kept[k] = TriangleTouchesBox(at[indices[k * 3]], at[indices[k * 3 + 1]], at[indices[k * 3 + 2]], boxMin, boxMax);

            Vector3 Collision(Vector3 p) => UnrealSpace.Position(Vector3.Transform(p, world));
            if (Hulls != null)
            {
                copy.Hulls = Hulls.Where(hull =>
                {
                    Vector3[] points = hull.Select(Collision).ToArray();
                    Vector3 min = points.Aggregate(Vector3.Min), max = points.Aggregate(Vector3.Max);
                    return min.X <= boxMax.X && min.Y <= boxMax.Y && min.Z <= boxMax.Z
                        && max.X >= boxMin.X && max.Y >= boxMin.Y && max.Z >= boxMin.Z;
                }).ToList();
            }
            if (CollisionTriangles != null)
            {
                Vector3[] collisionAt = Positions.Select(Collision).ToArray();
                copy.CollisionTriangles = CollisionTriangles
                    .Where(t => TriangleTouchesBox(collisionAt[t.A], collisionAt[t.B], collisionAt[t.C], boxMin, boxMax)).ToList();
            }
            return copy;
        }
    }

    // Reports the build and the save (LevelCommand.Run reports the packages).
    public EntrySteps Steps { get; init; }

    private readonly int _maxTexture;
    private readonly SceneBuilder _scene = new("Level");
    private readonly NodeBuilder _root = new("Level");
    private readonly NodeBuilder _lights;
    private readonly NodeBuilder _markers;
    private readonly NodeBuilder _collision;
    // The package being read's trimesh for meshes that cast no shadow.
    private PrimitiveBuilder<MaterialBuilder, VertexPosition, VertexEmpty, VertexEmpty> _shadowlessTrimesh;
    // ... and for meshes that only stop zero-extent traces (BlocksWeapons without BlocksPlayer).
    private PrimitiveBuilder<MaterialBuilder, VertexPosition, VertexEmpty, VertexEmpty> _weaponsTrimesh;
    private int _weaponsTriangles, _weaponsHulls;
    private readonly NodeBuilder _lightmapPagesNode;
    private readonly NodeBuilder _particles;
    private readonly NodeBuilder _particleAssets;
    private readonly NodeBuilder _placeablesNode;
    private readonly NodeBuilder _targetsNode;
    private readonly NodeBuilder _decalsNode;
    private readonly NodeBuilder _effectsNode;
    private readonly MaterialBuilder _collisionMaterial = new MaterialBuilder("Collision").WithUnlitShader();

    // Shared across packages: sublevels carry duplicate copies of the same meshes and textures.
    private readonly Dictionary<string, MeshGeometry> _geometry = new(StringComparer.OrdinalIgnoreCase);
    // Render meshes per StaticMesh, second UV set, and material overrides (null: nothing drawn).
    private readonly Dictionary<string, IMeshBuilder<MaterialBuilder>> _renders = new(StringComparer.OrdinalIgnoreCase);
    // Section materials per StaticMesh and material overrides (see SectionMaterials).
    private readonly Dictionary<string, MaterialBuilder[]> _sectionMaterials = new(StringComparer.OrdinalIgnoreCase);
    // Lightmap atlas pages by package and textures, or -1 when a page couldn't be decoded.
    private readonly Dictionary<string, int> _lightmapPages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MaterialBuilder> _materials = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MemoryImage?> _images = new(StringComparer.OrdinalIgnoreCase);
    // Textures the translated material shaders sample, by key (see TextureCache.CarriedTextures).
    private readonly Dictionary<string, MemoryImage?> _carriedTextures = new(StringComparer.OrdinalIgnoreCase);
    // Particle systems' emitter descriptions, and the assets they draw, by path.
    private readonly Dictionary<string, JsonArray> _particleSystems = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _particleAssetKeys = new(StringComparer.OrdinalIgnoreCase);
    // Skeletal placeable models by SkeletalMesh path -> asset name.
    private readonly Dictionary<string, string> _skeletalAssets = new(StringComparer.OrdinalIgnoreCase);
    // Exported sound effects by SoundCue path (null when it couldn't be exported).
    private readonly Dictionary<string, JsonObject> _sounds = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _soundsDir;
    // The current package's drawn mesh components (by export index): where each sits and its
    // original lighting, for the decals projected onto them.
    private readonly Dictionary<int, (Matrix4x4 World, JsonObject Lighting)> _receivers = new();

    private int _instances, _lightCount, _shadowLights, _steeringLights, _hullCount, _unlitHulls, _shadowlessTriangles, _trimeshTriangles, _droppedHulls, _droppedTriangles;

    // The level's playable area in glTF space (--collision-bounds; the manifest's
    // "collision_bounds"). Collision entirely outside it is dropped: ME1 gives far scenery
    // (the Presidium's end caps, a shell around the Wards kilometers across) full collision
    // nobody can reach, and the server holds every map of a location in one physics world,
    // where it would reach into the other maps. The scenery still draws.
    public (Vector3 Min, Vector3 Max)? CollisionBounds { get; set; }

    // --light-passes: lights UE3 drew live over static shadow maps instead of baking them into
    // the lightmaps (LE3's MP maps: the sun and the floodlights; every lightmapped surface they
    // reach is black without them). Lit materials carry their per-light passes, each lightmapped
    // instance the lights it draws live ("me_light_passes": each light's GUID, its shadow map's
    // page or -1, the atlas scale and bias; LevelLightPasses.cs), and each light its GUID, linear
    // color, and cone. Off by default, so the levels that never needed it export as before.
    public bool LightPasses { get; set; }

    // Write the path network and spawn points under Paths/ (WritePaths).
    public bool Paths { get; set; }

    // --exclude: actor name patterns left out, by package name (without its extension).
    public Dictionary<string, string[]> Excluded { get; set; } = new Dictionary<string, string[]>();

    // While a borrow with a clip is read (--borrow-clip): the box in glTF space its meshes are
    // cut to (MeshGeometry.Clipped).
    private (Vector3 Min, Vector3 Max)? _clip;
    // While a borrowed collection actor is read: the component patterns it keeps, from borrow
    // patterns "<actor>.<component>" (one sky light of the Tower's StaticLightCollectionActor);
    // null keeps them all.
    private string[] _onlyComponents;
    // While a collection actor is read: the component patterns --exclude leaves out of it.
    private string[] _excludedComponents;
    private int _excludedComponentCount;
    private int _pageCount, _textureLit, _vertexLit, _placeables, _emitters, _markerCount, _skeletalPlaceables;
    private int _decals, _decalMeshes, _decalsUnlit, _effects;
    private int _targetSigns, _targetLoot;
    private readonly List<string> _targetNames = new();
    private readonly Dictionary<string, int> _skipped = new();

    // An effects export (PowerVfx): only ParticleAssets (and MaterialTextures, at the end), so
    // the game's level import never mistakes it for a level, which has Lights and Collision.
    private LevelBuilder(int maxTexture)
    {
        _maxTexture = maxTexture;
        _particleAssets = _root.CreateNode("ParticleAssets");
        _scene.AddNode(_root);
    }

    public LevelBuilder(int maxTexture, string soundsDir)
    {
        _maxTexture = maxTexture;
        _soundsDir = soundsDir;
        _lights = _root.CreateNode("Lights");
        _markers = _root.CreateNode("Markers");
        _collision = _root.CreateNode("Collision");
        _lightmapPagesNode = _root.CreateNode("LightmapPages");
        _particles = _root.CreateNode("Particles");
        _particleAssets = _root.CreateNode("ParticleAssets");
        _placeablesNode = _root.CreateNode("Placeables");
        _targetsNode = _root.CreateNode("Targets");
        _decalsNode = _root.CreateNode("Decals");
        _effectsNode = _root.CreateNode("Vfx");
        _mergedNode = _root.CreateNode("Merged");
        _scene.AddNode(_root);
    }

    // only: when set, just the actors whose name matches one of these patterns (--borrow).
    // clip: when set, their meshes keep only what touches this box in glTF space (--borrow-clip).
    public void AddPackage(IMEPackage pcc, string[] only = null, (Vector3 Min, Vector3 Max)? clip = null)
    {
        _clip = clip;
        try
        {
            AddPackageActors(pcc, only);
            // The path network walkers route through and NPCs walk (LevelPawns.cs, AddPathNetwork).
            if ((_pawnsNode != null || Paths) && only == null)
                AddPathNetwork(pcc);
            // Its cover slots, written beside the paths (LevelCover.cs).
            if (Paths && only == null)
            {
                AddCover(pcc);
                AddZones(pcc);
            }
        }
        finally
        {
            _clip = null;
        }
    }

    private void AddPackageActors(IMEPackage pcc, string[] only)
    {
        string packageName = Path.GetFileNameWithoutExtension(pcc.FilePath);
        ExportEntry levelExport = pcc.Exports.FirstOrDefault(e => e.ClassName == "Level");
        if (levelExport == null)
        {
            Console.WriteLine($"{packageName}: no level, skipped.");
            return;
        }

        TextureCache textures = new TextureCache(pcc, new List<string>(), _materials, _images)
        {
            MaxTextureSize = _maxTexture,
            GuessDiffuse = true,
            SurfaceShading = true,
            CarriedTextures = _carriedTextures,
            // Follow imports into the shared packages: LE1's remastered effects (the steam
            // jets' FXS_ME1_VentStream_METR_INST) parent to materials in BIOC_Materials.
            SharedShaders = true,
            LightPasses = LightPasses,
        };
        NodeBuilder packageNode = _root.CreateNode(packageName);
        MeshBuilder<VertexPosition, VertexEmpty, VertexEmpty> trimesh = new MeshBuilder<VertexPosition, VertexEmpty, VertexEmpty>($"Trimesh_{packageName}");
        PrimitiveBuilder<MaterialBuilder, VertexPosition, VertexEmpty, VertexEmpty> trimeshPrimitive = trimesh.UsePrimitive(_collisionMaterial);
        // The triangles of meshes that cast no shadow go in a trimesh of their own, which light
        // passes through (AddHull).
        MeshBuilder<VertexPosition, VertexEmpty, VertexEmpty> shadowless = new MeshBuilder<VertexPosition, VertexEmpty, VertexEmpty>($"Trimesh_{packageName}_Shadowless");
        _shadowlessTrimesh = shadowless.UsePrimitive(_collisionMaterial);
        MeshBuilder<VertexPosition, VertexEmpty, VertexEmpty> weapons = new MeshBuilder<VertexPosition, VertexEmpty, VertexEmpty>($"Trimesh_{packageName}_Weapons");
        _weaponsTrimesh = weapons.UsePrimitive(_collisionMaterial);
        int weaponsBefore = _weaponsTriangles;
        int instancesBefore = _instances, lightsBefore = _lightCount, hullsBefore = _hullCount, trisBefore = _trimeshTriangles;
        int shadowlessBefore = _shadowlessTriangles;
        _receivers.Clear();
        _movers = FindMovers(pcc);
        // Elevator cars, and which actors ride with each (LevelCars.cs).
        FindCars(pcc, packageName, only);
        // Decals go last: they draw on their receivers, which may come later in the actor list.
        List<(ExportEntry Actor, ExportEntry Component)> decals = new List<(ExportEntry Actor, ExportEntry Component)>();
        List<string> borrowed = new List<string>();
        HashSet<string> matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string[] excludedHere = Excluded.TryGetValue(packageName, out string[] patterns) ? patterns : [];
        int excludedCount = 0;
        int excludedComponentsBefore = _excludedComponentCount;

        Level level = ObjectBinary.From<Level>(levelExport);
        foreach (int actorIndex in level.Actors)
        {
            if (actorIndex == 0 || !pcc.TryGetUExport(actorIndex, out ExportEntry actor))
                continue;
            if (excludedHere.Any(p => FileSystemName.MatchesSimpleExpression(p, actor.ObjectName.Instanced, ignoreCase: true)))
            {
                excludedCount++;
                continue;
            }
            if (only != null)
            {
                string actorName = actor.ObjectName.Instanced;
                string[] hits = only.Where(p => FileSystemName.MatchesSimpleExpression(BorrowActor(p), actorName, ignoreCase: true)).ToArray();
                // A borrowed car brings what rides with it (its doors, console, and lights).
                if (hits.Length == 0 && _carOf.ContainsKey(actor.UIndex))
                    hits = [actorName];
                if (hits.Length == 0)
                    continue;
                matched.UnionWith(hits);
                borrowed.Add(actorName);
                // A plain actor pattern keeps all of it, even when another names one component.
                _onlyComponents = hits.Any(p => !p.Contains('.'))
                    ? null
                    : hits.Select(p => p[(p.IndexOf('.') + 1)..]).ToArray();
            }
            // "<actor>.<component>" exclusions: the components left out of this actor.
            string[] componentExclusions = excludedHere
                .Where(p => p.Contains('.') && FileSystemName.MatchesSimpleExpression(BorrowActor(p), actor.ObjectName.Instanced, ignoreCase: true))
                .Select(p => p[(p.IndexOf('.') + 1)..])
                .ToArray();
            _excludedComponents = componentExclusions.Length > 0 ? componentExclusions : null;
            try
            {
                if (actor.GetProperties().GetProp<ObjectProperty>("Decal") is ObjectProperty decalProp
                    && pcc.TryGetUExport(decalProp.Value, out ExportEntry decalComponent)
                    && decalComponent.ClassName == "DecalComponent")
                    decals.Add((actor, decalComponent));
                else
                    AddActor(pcc, actor, packageNode, textures, trimeshPrimitive);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"  {actor.ObjectName.Instanced} ({actor.ClassName}) failed: {(Environment.GetEnvironmentVariable("LEXEXPORT_TRACE") == "1" ? ex.ToString() : ex.Message)}");
            }
            finally
            {
                _onlyComponents = null;
                _excludedComponents = null;
            }
        }
        foreach ((ExportEntry actor, ExportEntry component) in decals)
        {
            try
            {
                AddDecal(pcc, packageName, actor, component, textures);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"  {actor.ObjectName.Instanced} (decal) failed: {(Environment.GetEnvironmentVariable("LEXEXPORT_TRACE") == "1" ? ex.ToString() : ex.Message)}");
            }
        }
        // After the decals, which only need the receivers' transforms and lighting.
        WriteMergedChunks(packageName);
        FinishCars();

        if (_trimeshTriangles - trisBefore > _shadowlessTriangles - shadowlessBefore)
            _scene.AddRigidMesh(trimesh, _collision.CreateNode(trimesh.Name));
        if (_shadowlessTriangles > shadowlessBefore)
        {
            NodeBuilder shadowlessNode = _collision.CreateNode(shadowless.Name);
            shadowlessNode.Extras = new JsonObject { ["blocks_light"] = false };
            _scene.AddRigidMesh(shadowless, shadowlessNode);
        }
        if (_weaponsTriangles > weaponsBefore)
        {
            NodeBuilder weaponsNode = _collision.CreateNode(weapons.Name);
            weaponsNode.Extras = new JsonObject { ["blocks_light"] = false, ["weapons_only"] = true };
            _scene.AddRigidMesh(weapons, weaponsNode);
        }

        Console.WriteLine($"{packageName}: {_instances - instancesBefore} mesh instances, {_lightCount - lightsBefore} lights, "
            + $"{_hullCount - hullsBefore} hulls, {_trimeshTriangles - trisBefore} collision triangles.");
        if (excludedHere.Length > 0)
            Console.WriteLine($"Excluded {excludedCount} actors and {_excludedComponentCount - excludedComponentsBefore} components "
                + $"from {packageName} ({string.Join(", ", excludedHere)}).");
        if (only != null)
        {
            Console.WriteLine($"Borrowed {borrowed.Count} actors from {packageName}: {string.Join(", ", borrowed)}");
            foreach (string pattern in only.Where(p => !matched.Contains(p)))
                Console.Error.WriteLine($"  warning: no actor in {packageName} matches {pattern}");
        }
    }

    // The actor part of a borrow pattern ("<actor>" or "<actor>.<component>").
    private static string BorrowActor(string pattern)
    {
        int dot = pattern.IndexOf('.');
        return dot < 0 ? pattern : pattern[..dot];
    }

    // Whether a collection actor's component is read (_onlyComponents, _excludedComponents).
    private bool KeepsComponent(ExportEntry component)
    {
        string name = component.ObjectName.Instanced;
        if (_excludedComponents != null && _excludedComponents.Any(p => FileSystemName.MatchesSimpleExpression(p, name, ignoreCase: true)))
        {
            _excludedComponentCount++;
            return false;
        }
        return _onlyComponents == null || _onlyComponents.Any(p => FileSystemName.MatchesSimpleExpression(p, name, ignoreCase: true));
    }

    private void AddActor(IMEPackage pcc, ExportEntry actor, NodeBuilder packageNode, TextureCache textures,
        PrimitiveBuilder<MaterialBuilder, VertexPosition, VertexEmpty, VertexEmpty> trimesh)
    {
        PropertyCollection props = actor.GetProperties();
        string cls = actor.ClassName;

        if (cls == "StaticMeshCollectionActor")
        {
            StaticMeshCollectionActor collection = ObjectBinary.From<StaticMeshCollectionActor>(actor);
            for (int i = 0; i < collection.Components.Count; i++)
            {
                if (!pcc.TryGetUExport(collection.Components[i], out ExportEntry component) || !KeepsComponent(component))
                    continue;
                // A collected component keeps its own transform (its original actor's scale is
                // in its Scale3D), applied under the stored matrix, which holds no scale: LE3's
                // Firebase White mirrors and scales 862 of its 1,085 components that way.
                Matrix4x4 world = UnrealTransform.ComponentToActor(component.GetProperties()) * collection.LocalToWorldTransforms[i];
                AddMeshInstance(pcc, actor, null, component, world, packageNode, textures, trimesh);
            }
            return;
        }
        if (cls == "StaticLightCollectionActor")
        {
            StaticLightCollectionActor collection = ObjectBinary.From<StaticLightCollectionActor>(actor);
            for (int i = 0; i < collection.Components.Count; i++)
            {
                if (pcc.TryGetUExport(collection.Components[i], out ExportEntry component) && KeepsComponent(component))
                    AddLight(component, collection.LocalToWorldTransforms[i], actor);
            }
            return;
        }

        Matrix4x4 actorToWorld = UnrealTransform.ActorToWorld(props);

        if (props.GetProp<ObjectProperty>("StaticMeshComponent") is ObjectProperty meshProp
            && pcc.TryGetUExport(meshProp.Value, out ExportEntry meshComponent))
        {
            Matrix4x4 world = UnrealTransform.ComponentToActor(meshComponent.GetProperties()) * actorToWorld;
            AddMeshInstance(pcc, actor, props, meshComponent, world, packageNode, textures, trimesh);
        }
        else if (props.GetProp<ObjectProperty>("PlaceableMesh") is ObjectProperty placeableProp
            && pcc.TryGetUExport(placeableProp.Value, out ExportEntry placeableComponent)
            && placeableComponent.ClassName == "StaticMeshComponent")
        {
            // BioWare's placeables (BioInert props, BioUseable terminals and lockers) draw their
            // intact state from PlaceableMesh; DestroyedMesh only shows once they're destroyed.
            Matrix4x4 world = UnrealTransform.ComponentToActor(placeableComponent.GetProperties()) * actorToWorld;
            AddMeshInstance(pcc, actor, props, placeableComponent, world, packageNode, textures, trimesh);
            _placeables++;
            if (placeableComponent.GetProperties().GetProp<ObjectProperty>("StaticMesh") is ObjectProperty staticRef
                && pcc.TryGetUExport(staticRef.Value, out ExportEntry staticMesh)
                && _geometry.TryGetValue(staticMesh.InstancedFullPath, out MeshGeometry staticGeometry))
                AddTarget(pcc, actor, props, world, staticGeometry.Bounds);
            AddPlaceableEffects(pcc, actor, props, actorToWorld, textures);
        }
        else if (props.GetProp<ObjectProperty>("PlaceableMesh") is ObjectProperty skeletalProp
            && pcc.TryGetUExport(skeletalProp.Value, out ExportEntry skeletalComponent)
            && skeletalComponent.ClassName == "SkeletalMeshComponent")
        {
            AddSkeletalPlaceable(pcc, actor, props, skeletalComponent, actorToWorld, textures);
            AddPlaceableEffects(pcc, actor, props, actorToWorld, textures);
        }
        else if (props.GetProp<ObjectProperty>("LightComponent") is ObjectProperty lightProp
            && pcc.TryGetUExport(lightProp.Value, out ExportEntry lightComponent))
        {
            AddLight(lightComponent, UnrealTransform.WithoutScale(actorToWorld), actor);
        }
        else if (props.GetProp<ObjectProperty>("ParticleSystemComponent") is ObjectProperty particleProp
            && pcc.TryGetUExport(particleProp.Value, out ExportEntry particleComponent))
        {
            AddEmitter(pcc, actor, particleComponent, actorToWorld, textures);
        }
        else if (cls.Contains("BlockingVolume"))
        {
            AddBlockingVolume(pcc, actor, props, actorToWorld);
        }
        else if (IsAmbientSound(actor, props))
        {
            AddAmbientSound(pcc, actor, props, actorToWorld);
        }
        else if (IsStartActor(cls))
        {
            AddMarker(actor, props, actorToWorld);
        }
        else if (cls == "BioPawn" && TryAddPawn(pcc, actor))
        {
        }
        else if (cls == "BioStage" && _carOf.TryGetValue(actor.UIndex, out CarBuild stageCar))
        {
            AddCarStage(stageCar, actor, props);
        }
        else
        {
            _skipped[cls] = _skipped.GetValueOrDefault(cls) + 1;
        }
    }

    private static bool IsStartActor(string cls) => cls is "PlayerStart" or "BioStartLocation" or "BioStartPoint";

    // Only the start locations of a package whose Tag matches the pattern (wildcards allowed).
    // A location's starts usually live in its persistent level (BIOA_STA00 for the Citadel),
    // tagged by the sublevel they belong to (start_sta60_01 is in the Wards).
    public void AddMarkers(IMEPackage pcc, string tagPattern)
    {
        ExportEntry levelExport = pcc.Exports.FirstOrDefault(e => e.ClassName == "Level");
        if (levelExport == null)
            return;
        int before = _markerCount;
        foreach (int actorIndex in ObjectBinary.From<Level>(levelExport).Actors)
        {
            if (actorIndex == 0 || !pcc.TryGetUExport(actorIndex, out ExportEntry actor) || !IsStartActor(actor.ClassName))
                continue;
            PropertyCollection props = actor.GetProperties();
            if (FileSystemName.MatchesSimpleExpression(tagPattern, StartTag(actor, props), ignoreCase: true))
                AddMarker(actor, props, UnrealTransform.ActorToWorld(props));
        }
        Console.WriteLine($"{Path.GetFileNameWithoutExtension(pcc.FilePath)}: {_markerCount - before} start markers matching {tagPattern}.");
    }

    // The Rapid Transit's arrival points: BioStages whose Tag matches (ME1's CitadelCabService
    // Kismet finds stage_callCab0..9 by tag and teleports the player onto one). They go under
    // Markers/ like the start locations, marked "transit_stage" so the game can tell them apart.
    // A location's stages all sit in its persistent level, so every level of it gets all of them;
    // the game keeps those near its own kiosks.
    public void AddTransitStages(IMEPackage pcc, string tagPattern)
    {
        ExportEntry levelExport = pcc.Exports.FirstOrDefault(e => e.ClassName == "Level");
        if (levelExport == null)
            return;
        int count = 0;
        foreach (int actorIndex in ObjectBinary.From<Level>(levelExport).Actors)
        {
            if (actorIndex == 0 || !pcc.TryGetUExport(actorIndex, out ExportEntry actor) || actor.ClassName != "BioStage")
                continue;
            PropertyCollection props = actor.GetProperties();
            string tag = StartTag(actor, props);
            if (!FileSystemName.MatchesSimpleExpression(tagPattern, tag, ignoreCase: true))
                continue;
            NodeBuilder node = new NodeBuilder(tag, new JsonObject { ["transit_stage"] = new JsonObject { ["tag"] = tag } });
            _markers.AddNode(node);
            node.LocalMatrix = UnrealTransform.ToGltf(UnrealTransform.WithoutScale(UnrealTransform.ActorToWorld(props)));
            count++;
        }
        Console.WriteLine($"{Path.GetFileNameWithoutExtension(pcc.FilePath)}: {count} transit stages matching {tagPattern}.");
    }

    // Start actors are found by Tag (what ME1's level transitions name), else by object name.
    private static string StartTag(ExportEntry actor, PropertyCollection props)
    {
        string tag = props.GetProp<NameProperty>("Tag")?.Value.Instanced;
        return string.IsNullOrEmpty(tag) || tag == "None" ? actor.ObjectName.Instanced : tag;
    }

    private void AddMarker(ExportEntry actor, PropertyCollection props, Matrix4x4 actorToWorld)
    {
        NodeBuilder marker = _markers.CreateNode(StartTag(actor, props));
        marker.LocalMatrix = UnrealTransform.ToGltf(UnrealTransform.WithoutScale(actorToWorld));
        _markerCount++;
    }

    // A BioWare placeable's name, which ME1 shows at the top of the screen while it's aimed at
    // (the Citadel's arrow signs: "To Flux"): a BioInert or BioUseable that is targetable and
    // has a name. Each of the three is its behavior's own when its override flag is set, else
    // its actor type's: m_bTargetable (m_bTargetableOverride; the behavior's class default is
    // true, the placeable types' false), ActorGameNameStrRef (ActorGameNameOverride; Me1Talk),
    // and the tip line under the name, m_nTargetTipTextOverridden / m_nTargetTipText
    // (m_bTargetTipTextOverride: the Wards' big overhead signs say "Directions"). Those overhead
    // signs are hidden invisible placeables (biog_apl_invisible_p) scaled over the hologram,
    // tagged sign_*. Written as Targets/<package>_<actor> at the middle of its mesh's box, with
    // extras "target": name, tip, type (its actor type's path in BIOG_APL_TYPES,
    // "Static_Interactive.Sign_Long_StaticInt_Type"), size (the box in glTF axes, m), sign (a
    // Sign_ type or a sign_ tag), loot (ME1 files the lootable types under Containers: lockers,
    // safes, aid stations), package. The game names signs by default; a map's layout turns the
    // rest on one by one (levels.md, "Targets").
    private void AddTarget(IMEPackage pcc, ExportEntry actor, PropertyCollection props, Matrix4x4 world, BoxSphereBounds bounds)
    {
        if (actor.ClassName is not ("BioInert" or "BioUseable") || pcc.Game != MEGame.LE1)
            return;
        if (!pcc.TryGetUExport(props.GetProp<ObjectProperty>("m_oBehavior")?.Value ?? 0, out ExportEntry behavior))
            return;
        if (!pcc.TryGetUExport(InheritedProp<ObjectProperty>(behavior, "m_oActorType")?.Value ?? 0, out ExportEntry type))
            return;
        bool Overridden(string flag) => InheritedProp<BoolProperty>(behavior, flag)?.Value == true;
        bool targetable = Overridden("m_bTargetableOverride")
            ? InheritedProp<BoolProperty>(behavior, "m_bTargetable")?.Value ?? true
            : InheritedProp<BoolProperty>(type, "m_bTargetable")?.Value ?? false;
        if (!targetable)
            return;
        int nameId = Overridden("ActorGameNameOverride")
            ? InheritedProp<StringRefProperty>(behavior, "ActorGameNameStrRef")?.Value ?? 0
            : InheritedProp<StringRefProperty>(type, "ActorGameNameStrRef")?.Value ?? 0;
        string name = Me1Talk.Text(pcc, nameId);
        if (string.IsNullOrWhiteSpace(name))
            return;
        int tipId = Overridden("m_bTargetTipTextOverride")
            ? InheritedProp<StringRefProperty>(behavior, "m_nTargetTipTextOverridden")?.Value ?? 0
            : InheritedProp<StringRefProperty>(type, "m_nTargetTipText")?.Value ?? 0;
        string tip = Me1Talk.Text(pcc, tipId);

        // The mesh's box in world space (its corners through the world matrix), then glTF axes.
        Vector3 min = new Vector3(float.MaxValue);
        Vector3 max = new Vector3(float.MinValue);
        for (int corner = 0; corner < 8; corner++)
        {
            Vector3 sign = new Vector3((corner & 1) != 0 ? 1f : -1f, (corner & 2) != 0 ? 1f : -1f, (corner & 4) != 0 ? 1f : -1f);
            Vector3 point = UnrealSpace.Position(Vector3.Transform(bounds.Origin + bounds.BoxExtent * sign, world));
            min = Vector3.Min(min, point);
            max = Vector3.Max(max, point);
        }
        Vector3 size = max - min;

        string typePath = type.InstancedFullPath;
        if (typePath.StartsWith("BIOG_APL_TYPES.", StringComparison.OrdinalIgnoreCase))
            typePath = typePath["BIOG_APL_TYPES.".Length..];
        string tag = props.GetProp<NameProperty>("Tag")?.Value.Instanced ?? "";
        bool isSign = type.ObjectName.Instanced.StartsWith("Sign_", StringComparison.OrdinalIgnoreCase)
            || tag.StartsWith("sign_", StringComparison.OrdinalIgnoreCase);
        bool loot = typePath.StartsWith("Containers.", StringComparison.OrdinalIgnoreCase);
        string packageName = Path.GetFileNameWithoutExtension(pcc.FilePath);
        JsonObject target = new JsonObject
        {
            ["name"] = name,
            ["tip"] = tip,
            ["type"] = typePath,
            ["size"] = new JsonArray(size.X, size.Y, size.Z),
            ["sign"] = isSign,
            ["loot"] = loot,
            // The layout files it in its area's folder by this.
            ["package"] = Path.GetFileNameWithoutExtension(pcc.FilePath),
        };
        NodeBuilder node = new NodeBuilder($"{packageName}_{actor.ObjectName.Instanced}", new JsonObject { ["target"] = target });
        _targetsNode.AddNode(node);
        node.LocalMatrix = Matrix4x4.CreateTranslation((min + max) * 0.5f);
        _targetNames.Add(name);
        if (isSign)
            _targetSigns++;
        if (loot)
            _targetLoot++;
    }

    // A BioWare placeable drawn by a SkeletalMeshComponent (doors, elevator consoles, bank
    // machines): an empty node at the component's transform, whose extras name its model (a
    // PlaceableAsset_<mesh> scene root) and carry what the game needs to run it (see PlaceableExtras).
    private void AddSkeletalPlaceable(IMEPackage pcc, ExportEntry actor, PropertyCollection props, ExportEntry component,
        Matrix4x4 actorToWorld, TextureCache levelTextures)
    {
        PropertyCollection componentProps = component.GetProperties();
        if (componentProps.GetProp<ObjectProperty>("SkeletalMesh") is not ObjectProperty meshRef
            || !pcc.TryGetUExport(meshRef.Value, out ExportEntry meshExport))
        {
            _skipped[actor.ClassName + " (no mesh)"] = _skipped.GetValueOrDefault(actor.ClassName + " (no mesh)") + 1;
            return;
        }

        JsonObject placeable = PlaceableExtras(pcc, actor, props);
        placeable["asset"] = SkeletalAsset(pcc, meshExport, componentProps, levelTextures);
        // Whether this one blocks at all; what blocks is its model's physics bodies.
        placeable["blocks"] = BlocksPlayer(props, componentProps);
        AddActorLighting(pcc, actor, component, placeable, "m_pLightEnvComponent");
        // Actor names repeat across sublevels (BioDoor_21 is in two), and the game builds
        // networked nodes from these names, so they must be unique.
        string packageName = Path.GetFileNameWithoutExtension(pcc.FilePath);
        // Which lights reach it (a light's "ue_levels").
        placeable["package"] = packageName;
        NodeBuilder node = new NodeBuilder($"{packageName}_{actor.ObjectName.Instanced}", new JsonObject { ["placeable"] = placeable });
        _placeablesNode.AddNode(node);
        // A car's doors and console ride with it (the game moves them; LevelCars.cs).
        if (_carOf.TryGetValue(actor.UIndex, out CarBuild car))
            car.Placeables.Add(node.Name);
        node.LocalMatrix = UnrealTransform.ToGltf(UnrealTransform.ComponentToActor(componentProps) * actorToWorld);
        _skeletalPlaceables++;
        // Doors never get names; read the mesh's bounds only for the classes that may.
        if (actor.ClassName is "BioInert" or "BioUseable")
            AddTarget(pcc, actor, props, UnrealTransform.ComponentToActor(componentProps) * actorToWorld,
                ObjectBinary.From<SkeletalMesh>(meshExport).Bounds);
    }

    // A placeable's visual effects that are made of meshes: its appearance (actor type's
    // m_oApperance) lists effects per state (VisualEffects: BVFX_SPAWN shows one on entering
    // a state, BVFX_DEATH removes it), and an effect whose BioVFXTemplate has a prefab spawns
    // that prefab's actors at the placeable (the Rapid Transit kiosk's Cab_Holo, a Keeper
    // console's holo panels). ME1 never places these in the level. Each effect becomes a
    // Vfx/<package>_<actor>_vfx<n> group (its name starts with the package, which is what lights'
    // level restrictions match) holding the prefab's meshes in world space, whose extras
    // ("placeable_vfx") say which placeable runs it and in which states it shows. Prefab
    // emitters and material-curve effects (the status-light flashes) are left out.
    private void AddPlaceableEffects(IMEPackage pcc, ExportEntry actor, PropertyCollection props, Matrix4x4 actorToWorld,
        TextureCache textures)
    {
        PropertyCollection Props(int index) => pcc.TryGetUExport(index, out ExportEntry e) ? e.GetProperties() : null;

        pcc.TryGetUExport(props.GetProp<ObjectProperty>("m_oBehavior")?.Value ?? 0, out ExportEntry behavior);
        PropertyCollection type = Props(behavior == null ? 0 : InheritedProp<ObjectProperty>(behavior, "m_oActorType")?.Value ?? 0);
        PropertyCollection appearance = Props(type?.GetProp<ObjectProperty>("m_oApperance")?.Value ?? 0);
        ArrayProperty<StructProperty> effects = appearance?.GetProp<ArrayProperty<StructProperty>>("VisualEffects");
        if (effects == null)
            return;

        string packageName = Path.GetFileNameWithoutExtension(pcc.FilePath);
        string placeableName = $"{packageName}_{actor.ObjectName.Instanced}";
        string starting = InheritedProp<NameProperty>(behavior, "StartingState")?.Value.Instanced;
        if (string.IsNullOrEmpty(starting) || starting == "None")
            starting = type.GetProp<NameProperty>("DefaultStartingState")?.Value.Instanced;
        // The effect follows the actor, not its scale.
        Matrix4x4 placeableToWorld = UnrealTransform.WithoutScale(actorToWorld);

        for (int i = 0; i < effects.Count; i++)
        {
            PropertyCollection template = Props(effects[i].Properties.GetProp<ObjectProperty>("m_oEffectTemplate")?.Value ?? 0);
            if (template?.GetProp<ObjectProperty>("oPrefab") is not ObjectProperty prefabRef
                || !pcc.TryGetUExport(prefabRef.Value, out ExportEntry prefab))
                continue;

            JsonArray spawn = new JsonArray();
            JsonArray death = new JsonArray();
            foreach (StructProperty state in effects[i].Properties.GetProp<ArrayProperty<StructProperty>>("m_States") ?? Enumerable.Empty<StructProperty>())
            {
                string name = state.Properties.GetProp<NameProperty>("m_nmAPLState")?.Value.Instanced;
                string when = state.Properties.GetProp<EnumProperty>("m_VFXState")?.Value.Instanced
                    ?? state.Properties.GetProp<ByteProperty>("m_VFXState")?.Value.ToString();
                if (when == "BVFX_SPAWN")
                    spawn.Add(name);
                else if (when == "BVFX_DEATH")
                    death.Add(name);
            }
            if (spawn.Count == 0)
                continue;

            NodeBuilder group = new NodeBuilder($"{placeableName}_vfx{i}", new JsonObject
            {
                ["placeable_vfx"] = new JsonObject
                {
                    ["placeable"] = placeableName,
                    ["effect"] = prefab.ObjectName.Instanced,
                    ["starting_state"] = starting,
                    ["spawn"] = spawn,
                    ["death"] = death,
                },
            });
            int meshes = 0;
            List<string> leftOut = new List<string>();
            foreach (ObjectProperty memberRef in prefab.GetProperties().GetProp<ArrayProperty<ObjectProperty>>("PrefabArchetypes") ?? Enumerable.Empty<ObjectProperty>())
            {
                if (!pcc.TryGetUExport(memberRef.Value, out ExportEntry member))
                    continue;
                PropertyCollection memberProps = member.GetProperties();
                if (memberProps.GetProp<ObjectProperty>("StaticMeshComponent") is not ObjectProperty componentRef
                    || !pcc.TryGetUExport(componentRef.Value, out ExportEntry component))
                {
                    leftOut.Add(member.ClassName);
                    continue;
                }
                PropertyCollection componentProps = component.GetProperties();
                if (componentProps.GetProp<ObjectProperty>("StaticMesh") is not ObjectProperty meshRef
                    || !pcc.TryGetUExport(meshRef.Value, out ExportEntry meshExport))
                    continue;
                if (!_geometry.TryGetValue(meshExport.InstancedFullPath, out MeshGeometry geometry))
                    _geometry[meshExport.InstancedFullPath] = geometry = ReadGeometry(pcc, meshExport, textures);
                // Prefab members sit relative to the prefab's origin, here the placeable.
                Matrix4x4 world = UnrealTransform.ComponentToActor(componentProps) * UnrealTransform.ActorToWorld(memberProps) * placeableToWorld;
                AddRenderInstance(pcc, member, component, componentProps, meshExport, geometry, world, group, textures,
                    $"{group.Name}_{meshes}");
                meshes++;
            }
            if (meshes == 0)
                continue;
            _effectsNode.AddNode(group);
            _effects++;
            string note = leftOut.Count > 0 ? $"; left out {string.Join(", ", leftOut)}" : "";
            Console.WriteLine($"  effect {prefab.ObjectName.Instanced} on {placeableName}: {meshes} mesh(es), shown in {string.Join("/", spawn)}{note}");
        }
    }

    // A property of an export, or of the archetype it was made from when it doesn't override it:
    // actors placed from a prefab (a Keeper's console) keep most of theirs on the prefab's
    // archetypes, e.g. a placeable behavior's m_oActorType.
    private static T InheritedProp<T>(ExportEntry export, string name) where T : Property
    {
        for (ExportEntry e = export; e != null; e = e.Archetype as ExportEntry)
        {
            if (e.GetProperties().GetProp<T>(name) is T found)
                return found;
        }
        return null;
    }

    // A skeletal placeable's model, exported once per SkeletalMesh: its skeleton under a
    // PlaceableAsset_<mesh> scene root, the skinned mesh (materials baked from their compiled shaders, as
    // characters' are, except unlit ones such as a door's glass, which are the level's own), and every clip in the component's anim sets under its SequenceName
    // (state_closed, trans_closed_opened, ...). Placeables move whole bones (a door's panels
    // slide), so every bone keeps its translation keys. The sounds each clip's AnimNotify_Sounds
    // play go in the root's extras as "placeable_sounds": clip -> [{ time, file, volume,
    // min_radius, max_radius }] (see SoundExport).
    private string SkeletalAsset(IMEPackage pcc, ExportEntry meshExport, PropertyCollection componentProps, TextureCache levelTextures)
    {
        if (_skeletalAssets.TryGetValue(meshExport.InstancedFullPath, out string existing))
            return existing;

        string name = meshExport.ObjectName.Instanced;
        if (_skeletalAssets.ContainsValue(name))
            name += "_" + _skeletalAssets.Count;
        _skeletalAssets[meshExport.InstancedFullPath] = name;

        SkeletalMesh mesh = ObjectBinary.From<SkeletalMesh>(meshExport);
        MergedSkeleton skeleton = new MergedSkeleton();
        skeleton.Add(mesh.RefSkeleton);
        NodeBuilder[] joints = skeleton.BuildNodes(out NodeBuilder armature);
        // Filled in below; the extras are read when the scene is written.
        JsonObject sounds = new JsonObject();
        JsonObject assetExtras = new JsonObject { ["placeable_asset"] = name };
        NodeBuilder assetNode = new NodeBuilder($"PlaceableAsset_{name}", assetExtras);
        assetNode.AddNode(armature);
        _scene.AddNode(assetNode);

        List<string> clips = new List<string>();
        foreach (ObjectProperty setRef in componentProps.GetProp<ArrayProperty<ObjectProperty>>("AnimSets") ?? Enumerable.Empty<ObjectProperty>())
        {
            if (!pcc.TryGetUExport(setRef.Value, out ExportEntry animSet))
                continue;
            foreach (ObjectProperty sequenceRef in animSet.GetProperties().GetProp<ArrayProperty<ObjectProperty>>("Sequences") ?? Enumerable.Empty<ObjectProperty>())
            {
                if (!pcc.TryGetUExport(sequenceRef.Value, out ExportEntry sequence))
                    continue;
                string clip = sequence.GetProperties().GetProp<NameProperty>("SequenceName")?.Value.Instanced ?? sequence.ObjectName.Instanced;
                AnimationBaker.Bake(pcc, sequence.InstancedFullPath, clip, skeleton, joints, inPlace: false);
                clips.Add(clip);
                if (ClipSounds(pcc, sequence) is JsonArray clipSounds)
                    sounds[clip] = clipSounds;
            }
        }
        if (sounds.Count > 0)
            assetExtras["placeable_sounds"] = sounds;
        JsonArray collision = PhysicsBodies(pcc, componentProps, skeleton, out string collisionLog);
        if (collision.Count > 0)
            assetExtras["placeable_collision"] = collision;

        TextureCache textures = new TextureCache(pcc, new List<string>())
        {
            BakeShaders = true,
            MaxTextureSize = _maxTexture,
            UnlitSource = levelTextures,
            SharedShaders = true,
        };
        _scene.AddSkinnedMesh(MeshCommand.BuildMesh(name, mesh, skeleton, textures), Matrix4x4.Identity, joints);
        Console.WriteLine($"  placeable model {name}: {skeleton.Bones.Count} bones, clips {string.Join(", ", clips)}; collision {collisionLog}.");
        return name;
    }

    // A skeletal placeable's collision: its PhysicsAsset's bodies that block the player (UE3's
    // extent checks against a skeletal mesh skip bodies with bBlockNonZeroExtent off, whatever
    // bNoCollision says; that one is only for rigid-body physics). Each body is
    // { bone, hulls: [[x, y, z, ...], ...] }, its points in the bone's frame in glTF space, so
    // the game can attach it to the bone and have it follow the clips (a door's sliding panels).
    private static JsonArray PhysicsBodies(IMEPackage pcc, PropertyCollection componentProps, MergedSkeleton skeleton, out string log)
    {
        JsonArray bodies = new JsonArray();
        if (componentProps.GetProp<ObjectProperty>("PhysicsAsset") is not ObjectProperty assetRef
            || !pcc.TryGetUExport(assetRef.Value, out ExportEntry physicsAsset))
        {
            log = "none (no physics asset)";
            return bodies;
        }

        int total = 0, passThrough = 0, hullCount = 0;
        foreach (ObjectProperty bodyRef in physicsAsset.GetProperties().GetProp<ArrayProperty<ObjectProperty>>("BodySetup") ?? Enumerable.Empty<ObjectProperty>())
        {
            if (!pcc.TryGetUExport(bodyRef.Value, out ExportEntry body))
                continue;
            total++;
            PropertyCollection bodyProps = body.GetProperties();
            string bone = bodyProps.GetProp<NameProperty>("BoneName")?.Value.Instanced;
            if (bodyProps.GetProp<BoolProperty>("bBlockNonZeroExtent")?.Value == false || bone == null || !skeleton.Contains(bone))
            {
                passThrough++;
                continue;
            }
            if (bodyProps.GetProp<StructProperty>("AggGeom") is not StructProperty agg)
                continue;
            JsonArray hulls = new JsonArray();
            foreach (Vector3[] hull in ReadAggGeom(agg))
            {
                JsonArray points = new JsonArray();
                foreach (Vector3 point in hull)
                {
                    Vector3 p = UnrealSpace.Position(point);
                    points.Add(p.X);
                    points.Add(p.Y);
                    points.Add(p.Z);
                }
                hulls.Add(points);
            }
            if (hulls.Count == 0)
                continue;
            hullCount += hulls.Count;
            bodies.Add(new JsonObject { ["bone"] = bone, ["hulls"] = hulls });
        }
        log = $"{bodies.Count} of {total} bodies ({hullCount} hulls, {passThrough} pass-through) from {physicsAsset.ObjectName.Instanced}";
        return bodies;
    }

    // What the game needs to run a placeable, from its BioArtPlaceableBehavior and its actor
    // type: its class, starting state, the state pair a use toggles between (m_State0/1; a door
    // whose pair is Closed/Closed is locked shut), its use case, and its state machine (BioFSM:
    // each state's looping clip and the clip that plays on the way to each next state).
    private static JsonObject PlaceableExtras(IMEPackage pcc, ExportEntry actor, PropertyCollection props)
    {
        static string NameOf(PropertyCollection p, string name)
        {
            string value = p?.GetProp<NameProperty>(name)?.Value.Instanced;
            return string.IsNullOrEmpty(value) || value == "None" ? null : value;
        }
        static string EnumOf(PropertyCollection p, string name)
        {
            string value = p?.GetProp<EnumProperty>(name)?.Value.Instanced;
            return string.IsNullOrEmpty(value) || value == "None" ? null : value;
        }
        PropertyCollection Props(ObjectProperty reference) =>
            reference != null && pcc.TryGetUExport(reference.Value, out ExportEntry e) ? e.GetProperties() : null;

        JsonObject placeable = new JsonObject { ["class"] = actor.ClassName };
        PropertyCollection behavior = Props(props.GetProp<ObjectProperty>("m_oBehavior"));
        PropertyCollection type = pcc.TryGetUExport(props.GetProp<ObjectProperty>("m_oBehavior")?.Value ?? 0, out ExportEntry behaviorExport)
            ? Props(InheritedProp<ObjectProperty>(behaviorExport, "m_oActorType")) : null;
        string starting = NameOf(behavior, "StartingState") ?? NameOf(type, "DefaultStartingState");
        string state0 = NameOf(behavior, "m_State0"), state1 = NameOf(behavior, "m_State1");
        string useCase = EnumOf(behavior, "m_eUseCase") ?? EnumOf(type, "m_eUseCase");
        if (starting != null)
            placeable["starting_state"] = starting;
        if (state0 != null || state1 != null)
            placeable["use_states"] = new JsonArray(state0, state1);
        if (useCase != null)
            placeable["use_case"] = useCase;
        placeable["locked"] = state0 != null && state0 == state1;

        PropertyCollection fsm = Props(Props(props.GetProp<ObjectProperty>("FSM"))?.GetProp<ObjectProperty>("FSMData"));
        JsonObject states = new JsonObject();
        foreach (ObjectProperty stateRef in fsm?.GetProp<ArrayProperty<ObjectProperty>>("PlaceableStates") ?? Enumerable.Empty<ObjectProperty>())
        {
            PropertyCollection state = Props(stateRef);
            string stateName = NameOf(state, "StateName");
            if (stateName == null)
                continue;
            JsonObject transitions = new JsonObject();
            foreach (ObjectProperty transitionRef in state.GetProp<ArrayProperty<ObjectProperty>>("StateTransitions") ?? Enumerable.Empty<ObjectProperty>())
            {
                PropertyCollection transition = Props(transitionRef);
                if (NameOf(transition, "TransitionToState") is string to)
                    transitions[to] = NameOf(transition, "AnimationName");
            }
            states[stateName] = new JsonObject { ["anim"] = NameOf(state, "AnimationName"), ["transitions"] = transitions };
        }
        if (states.Count > 0)
            placeable["states"] = states;
        return placeable;
    }

    // The sounds an AnimSequence's AnimNotify_Sounds play, with their times, or null for none.
    private JsonArray ClipSounds(IMEPackage pcc, ExportEntry sequence) =>
        SoundExport.ClipSounds(pcc, sequence, _soundsDir, _sounds);

    // A particle emitter actor: its system's supported emitters (ParticleExport) in the node's
    // extras, and what they draw under ParticleAssets. Components that don't start active
    // (effects that Kismet turns on) are left out.
    private void AddEmitter(IMEPackage pcc, ExportEntry actor, ExportEntry component, Matrix4x4 actorToWorld, TextureCache textures)
    {
        PropertyCollection componentProps = component.GetProperties();
        if (componentProps.GetProp<BoolProperty>("bAutoActivate")?.Value == false
            || componentProps.GetProp<ObjectProperty>("Template") is not ObjectProperty templateRef
            || !pcc.TryGetUExport(templateRef.Value, out ExportEntry system))
        {
            _skipped[actor.ClassName + " (inactive)"] = _skipped.GetValueOrDefault(actor.ClassName + " (inactive)") + 1;
            return;
        }
        if (!_particleSystems.TryGetValue(system.InstancedFullPath, out JsonArray emitters))
        {
            List<string> notes = new List<string>();
            emitters = new JsonArray();
            foreach (ParticleExport.Emitter emitter in ParticleExport.Read(pcc, system, notes))
            {
                string asset = ParticleAsset(pcc, emitter, textures);
                if (asset == null)
                {
                    notes.Add($"{emitter.Json["name"]}: nothing to draw");
                    continue;
                }
                emitter.Json["asset"] = asset;
                emitters.Add(emitter.Json);
            }
            _particleSystems[system.InstancedFullPath] = emitters;
            Console.WriteLine($"  particles {system.ObjectName.Instanced}: {emitters.Count} emitter(s)"
                + (notes.Count > 0 ? $"; {string.Join("; ", notes)}" : ""));
        }
        if (emitters.Count == 0)
            return;

        JsonObject extras = new JsonObject
        {
            ["me_particles"] = new JsonObject { ["system"] = system.InstancedFullPath, ["emitters"] = emitters.DeepClone() },
        };
        NodeBuilder node = new NodeBuilder(actor.ObjectName.Instanced, extras);
        _particles.AddNode(node);
        node.LocalMatrix = UnrealTransform.ToGltf(UnrealTransform.ComponentToActor(componentProps) * actorToWorld);
        _emitters++;
    }

    // The key of what an emitter draws, exported once: a mesh emitter's mesh with its materials
    // (or the emitter's), or a unit quad (glTF's XY plane, facing +Z) with a sprite material.
    // Null when there's nothing to draw.
    private string ParticleAsset(IMEPackage pcc, ParticleExport.Emitter emitter, TextureCache textures)
    {
        string materialKey = emitter.Material?.InstancedFullPath ?? "";
        string key = emitter.Mesh != null
            ? emitter.Mesh.InstancedFullPath + (emitter.OverrideMaterial ? "|" + materialKey : "")
            : "sprite|" + materialKey;
        if (_particleAssetKeys.Contains(key))
            return key;

        IMeshBuilder<MaterialBuilder> render;
        if (emitter.Mesh != null)
        {
            // An effect's mesh may come from a shared package (SFXGame), along with its materials.
            IMEPackage owner = emitter.Mesh.FileRef;
            if (!_geometry.TryGetValue(emitter.Mesh.InstancedFullPath, out MeshGeometry geometry))
                _geometry[emitter.Mesh.InstancedFullPath] = geometry = ReadGeometry(owner, emitter.Mesh, textures);
            MaterialBuilder overrideMaterial = emitter.OverrideMaterial && emitter.Material != null
                ? textures.MaterialFor(emitter.Material, emitter.Material.ObjectName.Instanced) : null;
            MaterialBuilder[] materials = geometry.Lod.Elements
                .Select(e => overrideMaterial ?? (owner == pcc
                    ? textures.MaterialFor(e.Material, $"{geometry.Name}_mat{e.MaterialIndex}")
                    : textures.MaterialFor(TextureCache.Resolve(owner, e.Material), $"{geometry.Name}_mat{e.MaterialIndex}")))
                .ToArray();
            render = BuildRender(geometry.WithMaterials(materials), [], textures, 0, null);
        }
        else
        {
            if (emitter.Material == null)
                return null;
            MeshBuilder<VertexPositionNormalTangent, VertexTexture2, VertexEmpty> quad = new MeshBuilder<VertexPositionNormalTangent, VertexTexture2, VertexEmpty>("ParticleQuad");
            PrimitiveBuilder<MaterialBuilder, VertexPositionNormalTangent, VertexTexture2, VertexEmpty> primitive = quad.UsePrimitive(textures.MaterialFor(emitter.Material, emitter.Material.ObjectName.Instanced));
            VERTEX Corner(float x, float y) => new(
                new VertexPositionNormalTangent(new Vector3(x, y, 0f), Vector3.UnitZ, new Vector4(1f, 0f, 0f, 1f)),
                new VertexTexture2(new Vector2(x + 0.5f, 0.5f - y), new Vector2(x + 0.5f, 0.5f - y)));
            primitive.AddQuadrangle(Corner(-0.5f, -0.5f), Corner(0.5f, -0.5f), Corner(0.5f, 0.5f), Corner(-0.5f, 0.5f));
            render = quad;
        }
        if (render == null)
            return null;
        NodeBuilder node = new NodeBuilder($"Asset_{_particleAssetKeys.Count}", new JsonObject { ["particle_asset"] = key });
        _particleAssets.AddNode(node);
        _scene.AddRigidMesh(render, node);
        _particleAssetKeys.Add(key);
        return key;
    }

    private void AddMeshInstance(IMEPackage pcc, ExportEntry actor, PropertyCollection actorProps, ExportEntry component,
        Matrix4x4 world, NodeBuilder packageNode, TextureCache textures,
        PrimitiveBuilder<MaterialBuilder, VertexPosition, VertexEmpty, VertexEmpty> trimesh)
    {
        PropertyCollection componentProps = component.GetProperties();
        if (componentProps.GetProp<ObjectProperty>("StaticMesh") is not ObjectProperty meshRef
            || !pcc.TryGetUExport(meshRef.Value, out ExportEntry meshExport))
            return;
        if (!_geometry.TryGetValue(meshExport.InstancedFullPath, out MeshGeometry geometry))
            _geometry[meshExport.InstancedFullPath] = geometry = ReadGeometry(pcc, meshExport, textures);
        // A borrow's clip keeps only the part of the mesh near where it's seen (the Tower's
        // elevator shaft, 620 m tall, around the Presidium's stop).
        if (_clip is (Vector3 clipMin, Vector3 clipMax))
        {
            geometry = geometry.Clipped(world, clipMin, clipMax);
            if (!geometry.Kept.Contains(true))
                return;
        }

        // BioLedgeMeshActors trace walkway edges for gameplay; their meshes have no material
        // and the game never draws them, but they still collide.
        // Placeables using biog_apl_invisible_p's mesh are invisible use and target points.
        bool hidden = actorProps?.GetProp<BoolProperty>("bHidden")?.Value == true
            || componentProps.GetProp<BoolProperty>("HiddenGame")?.Value == true
            || actor.ClassName == "BioLedgeMeshActor"
            || meshExport.InstancedFullPath == "biog_apl_invisible_p.Invisible";
        // A car, and the static meshes riding with it, draw and collide in the car's frame
        // (LevelCars.cs): never merged, and their collision moves with it.
        if (_carOf.TryGetValue(actor.UIndex, out CarBuild car))
        {
            if (!hidden)
                AddRenderInstance(pcc, actor, component, componentProps, meshExport, geometry, world, car.Node, textures,
                    parentWorld: car.Initial);
            if (BlocksPlayer(actorProps, componentProps))
                AddCarCollision(car, geometry, world, !hidden && componentProps.GetProp<BoolProperty>("CastShadow")?.Value != false);
            return;
        }
        JsonObject mover = MoverExtras(actor, actorProps, UnrealTransform.ComponentToActor(componentProps));
        if (!hidden)
            AddRenderInstance(pcc, actor, component, componentProps, meshExport, geometry, world, packageNode, textures,
                mover: mover, mergeable: mover == null);

        // A mover's collision would stay at its start (LevelMovers.cs).
        if (mover != null)
            return;
        // Collision that stops only weapons and sight goes on its own layer in game. Its
        // geometry follows the player's rule (UE3 picks zero-extent traces' by
        // UseSimpleLineCollision, which matches UseSimpleBoxCollision unless a designer split them).
        bool weaponsOnly = !BlocksPlayer(actorProps, componentProps);
        if (weaponsOnly && !BlocksWeapons(actorProps, componentProps))
            return;
        // UE3's light traces only meet primitives that cast shadows (TRACE_ShadowCast). The
        // weapons-only collision lets light through, so characters' shadows stay as they were.
        bool castsShadow = !weaponsOnly && !hidden && componentProps.GetProp<BoolProperty>("CastShadow")?.Value != false;
        if (weaponsOnly)
            trimesh = _weaponsTrimesh;
        else if (!castsShadow)
            trimesh = _shadowlessTrimesh;
        if (geometry.Hulls != null)
        {
            foreach (Vector3[] hull in geometry.Hulls)
                AddHull(hull, world, castsShadow, weaponsOnly);
        }
        else if (geometry.CollisionTriangles != null)
        {
            // Mirrored instances reverse the apparent winding, which one-sided trimesh
            // collision cares about.
            bool flip = geometry.FlipWinding ^ (world.GetDeterminant() < 0);
            COLLISION_VERTEX[] transformed = geometry.Positions.Select(p => new COLLISION_VERTEX(UnrealSpace.Position(Vector3.Transform(p, world)))).ToArray();
            foreach ((int a, int b, int c) in geometry.CollisionTriangles)
            {
                if (CollisionBounds is (Vector3 areaMin, Vector3 areaMax) && !TriangleTouchesBox(
                    transformed[a].Geometry.Position, transformed[b].Geometry.Position, transformed[c].Geometry.Position, areaMin, areaMax))
                {
                    _droppedTriangles++;
                    continue;
                }
                if (flip)
                    trimesh.AddTriangle(transformed[a], transformed[c], transformed[b]);
                else
                    trimesh.AddTriangle(transformed[a], transformed[b], transformed[c]);
                if (weaponsOnly)
                {
                    _weaponsTriangles++;
                    continue;
                }
                _trimeshTriangles++;
                if (!castsShadow)
                    _shadowlessTriangles++;
            }
        }
    }

    // One drawn instance, with the original game's precomputed lighting for it in its extras
    // ("me_lightmap"). ME lights each static mesh in one of two ways, and the loader's lightmap
    // shader decodes both the way the game's own base-pass shaders do:
    //   - texture: a region of a shared atlas page (a color map and a directional map) at
    //     CoordinateScale/CoordinateBias within the page, through the mesh's lightmap UVs.
    //   - vertex: the same two maps as two samples per vertex. They go into the mesh itself
    //     (COLOR_0, and TEXCOORD_2/3, which Godot reads as CUSTOM0), so the instance gets its
    //     own copy of the mesh.
    // Both are stored quantized; scale0 and scale1 (the light-map scales) bring them back.
    // mergeable: the instance stands still and is always shown, so its lightmapped sections may
    // join its package's merged chunks (LevelMerge.cs); its other sections stay on its own node.
    private void AddRenderInstance(IMEPackage pcc, ExportEntry actor, ExportEntry component, PropertyCollection componentProps,
        ExportEntry meshExport, MeshGeometry geometry, Matrix4x4 world, NodeBuilder packageNode, TextureCache textures,
        string nodeName = null, JsonObject mover = null, bool mergeable = false, Matrix4x4? parentWorld = null)
    {
        // The component's material overrides, per element.
        int[] overrides = componentProps.GetProp<ArrayProperty<ObjectProperty>>("Materials")?.Select(o => o.Value).ToArray() ?? [];
        string overrideKey = overrides.Length > 0 ? "|" + string.Join(",", overrides.Select(o => pcc.GetEntry(o)?.InstancedFullPath)) : "";
        string materialsKey = meshExport.InstancedFullPath + overrideKey;
        if (!_sectionMaterials.TryGetValue(materialsKey, out MaterialBuilder[] materials))
            _sectionMaterials[materialsKey] = materials = SectionMaterials(geometry, overrides, textures);
        // A clipped instance draws none of the sections it clipped away entirely.
        if (geometry.Kept != null)
            materials = materials.Select((m, s) => geometry.DrawsSection(s) ? m : null).ToArray();
        string name = nodeName ?? actor.ObjectName.Instanced;

        LightMap lightMap = ReadLightMap(component);
        JsonObject lighting = new JsonObject { ["type"] = "none" };
        // A level with live lights keeps every instance on its own node: which lights reach it
        // (and their shadow maps' place in their pages) are its own (LevelLightPasses.cs).
        if (LightPasses)
            mergeable = false;
        IMeshBuilder<MaterialBuilder> render;
        // The sections drawn on the instance's own node (the rest are merged).
        MaterialBuilder[] own = materials;
        bool merged = false;
        LightMap_1D vertexMap = lightMap as LightMap_1D;
        byte[] vertexSamples = vertexMap != null ? ReadVertexSamples(component, geometry.GltfPositions.Length) : null;
        if (vertexSamples != null)
        {
            int uv2 = geometry.LightmapInRange ? geometry.LightmapChannel : 0;
            if (mergeable)
                own = AddMergePiece(name, geometry, materials, world, uv2, -1, Vector4.Zero, vertexMap.ScaleVector1, vertexMap.ScaleVector2, vertexSamples, out merged);
            render = BuildRender(geometry, own, uv2, vertexSamples);
            lighting = new JsonObject
            {
                ["type"] = "vertex",
                ["scale0"] = Json(vertexMap.ScaleVector1),
                ["scale1"] = Json(vertexMap.ScaleVector2),
            };
        }
        else
        {
            LightMap_2D textureMap = lightMap as LightMap_2D;
            int page = textureMap != null && geometry.LightmapChannel > 0 ? LightmapPage(pcc, textureMap) : -1;
            // The second UV set is the mesh's lightmap layout when it has a usable one. A texture
            // lightmap needs that layout even when it strays outside 0-1, which the game allows
            // but Godot's lightmapper doesn't (lightmap_uv: false below keeps it out of bakes).
            int uv2 = page >= 0 || geometry.LightmapInRange ? geometry.LightmapChannel : 0;
            if (mergeable && page >= 0)
            {
                Vector4 scaleBias = new Vector4(textureMap.CoordinateScale.X, textureMap.CoordinateScale.Y,
                    textureMap.CoordinateBias.X, textureMap.CoordinateBias.Y);
                own = AddMergePiece(name, geometry, materials, world, uv2, page, scaleBias, textureMap.ScaleVector1, textureMap.ScaleVector2, null, out merged);
            }
            // The sections left once the rest are merged are a mesh of their own, shared the same way.
            // A clipped instance's mesh is its own.
            string key = $"{meshExport.InstancedFullPath}|{uv2}{overrideKey}{(merged ? "|unmerged" : "")}"
                + (geometry.Kept != null ? $"|clipped:{pcc.FilePath}:{component.UIndex}" : "");
            if (!_renders.TryGetValue(key, out render))
                _renders[key] = render = BuildRender(geometry, own, uv2, null);
            if (page >= 0)
            {
                lighting = new JsonObject
                {
                    ["type"] = "texture",
                    ["page"] = page,
                    ["scale_bias"] = new JsonArray(textureMap.CoordinateScale.X, textureMap.CoordinateScale.Y,
                        textureMap.CoordinateBias.X, textureMap.CoordinateBias.Y),
                    ["scale0"] = Json(textureMap.ScaleVector1),
                    ["scale1"] = Json(textureMap.ScaleVector2),
                };
            }
        }
        if (render == null && !merged)
            return;
        if (lighting["type"].GetValue<string>() != "none")
            _mergeSeparate += own.Count(m => m != null);

        if (render != null)
        {
            // Meshes without their own 0-1 lightmap UVs carry other UVs (often their tiling shading
            // UVs) in the second set; the loader keeps those out of Godot lightmap bakes.
            JsonObject extras = new JsonObject { ["me_lightmap"] = lighting };
            if (!geometry.LightmapInRange)
                extras["lightmap_uv"] = false;
            if (mover != null)
                extras["me_mover"] = mover;
            if (lighting["type"].GetValue<string>() == "none")
                AddMeshLighting(pcc, actor, component, extras);
            // UE3's ObjectWorldPositionAndRadius, for the shaders that read it: the mesh's bounds
            // moved by the instance and padded by 1 cm, as StaticMeshComponent::UpdateBounds does.
            if (own.Any(m => Reads(m, "object_bounds")))
            {
                BoxSphereBounds bounds = geometry.Bounds.TransformBy(world);
                extras["me_bounds"] = new JsonArray(bounds.Origin.X, bounds.Origin.Y, bounds.Origin.Z, bounds.SphereRadius + 1f);
            }
            NodeBuilder node = new NodeBuilder(name, extras);
            packageNode.AddNode(node);
            // Under a car, in the car's frame (parentWorld: the car node's own world frame).
            node.LocalMatrix = parentWorld is Matrix4x4 parent
                ? UnrealTransform.ToGltf(world) * Inverse(UnrealTransform.ToGltf(parent))
                : UnrealTransform.ToGltf(world);
            _scene.AddRigidMesh(render, node);
            // Lightmapped: which lights it draws live is settled once every light is read.
            if (LightPasses && lighting["type"].GetValue<string>() != "none")
                RecordLitInstance(pcc, component, node, geometry, world, lightMap);
        }
        _instances++;
        _receivers[component.UIndex] = (world, lighting);
        string type = lighting["type"].GetValue<string>();
        if (type == "texture")
            _textureLit++;
        else if (type == "vertex")
            _vertexLit++;
    }

    private static LightMap ReadLightMap(ExportEntry component)
    {
        try
        {
            StaticMeshComponent binary = ObjectBinary.From<StaticMeshComponent>(component);
            return binary.LODData.Length > 0 ? binary.LODData[0].LightMap : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // A vertex lightmap's raw samples, 8 bytes per vertex: the color map, then the directional
    // map, each an FColor (bytes B, G, R, A). Null unless there is one sample per vertex.
    // LEX 6.4.1's LightMap_1D parser misreads LE1's samples (Coefficient1 comes back all zero
    // and the color map lands in Coefficient2), so they're read from the component's binary:
    // the samples' bulk data header is flags 0, element count, byte size, file offset.
    private static byte[] ReadVertexSamples(ExportEntry component, int vertexCount)
    {
        int from = 4;
        return FindVertexSamples(component.GetBinaryData(), vertexCount, ref from);
    }

    // The first vertex-lightmap sample block for vertexCount vertices at or after from, which
    // then moves past it (a decal's receivers each carry their own, in order).
    private static byte[] FindVertexSamples(byte[] data, int vertexCount, ref int from)
    {
        int size = vertexCount * 8;
        for (int o = Math.Max(from, 4); o + 12 + size <= data.Length; o++)
        {
            if (BitConverter.ToInt32(data, o) != vertexCount || BitConverter.ToInt32(data, o + 4) != size
                || BitConverter.ToInt32(data, o - 4) != 0)
                continue;
            from = o + 12 + size;
            return data.AsSpan(o + 12, size).ToArray();
        }
        return null;
    }

    // How far a decal sits off its receiver (centimeters), so the two don't z-fight.
    private const float DecalLift = 0.5f;

    // A static decal, drawn the way UE3 drew it: on the receiver geometry its DecalComponent
    // cooked (StaticReceivers: each receiver's triangles inside the decal's frustum, in the
    // receiver's local space, with its lightmap coordinates), with the decal material's own
    // shader over the receiver's lightmap. A vertex-lit receiver comes with the decal's own
    // samples, one per decal vertex. One mesh per receiver, placed like the receiver. Receivers
    // that aren't drawn, or have no original lighting, are left out.
    // The cooked decal UVs are all zero (UE3 projects them as the level loads), so they're
    // projected here from the decal's hit frame: Width along HitTangent and Height along
    // HitBinormal, centered on HitLocation, with the texture reading upright and unmirrored when
    // seen along the decal actor's facing, as through a projector.
    private void AddDecal(IMEPackage pcc, string packageName, ExportEntry actor, ExportEntry component, TextureCache textures)
    {
        PropertyCollection props = component.GetProperties();
        int materialRef = props.GetProp<ObjectProperty>("DecalMaterial")?.Value ?? 0;
        if (materialRef == 0 || props.GetProp<StructProperty>("HitLocation") is not StructProperty hit
            || props.GetProp<StructProperty>("HitTangent") is not StructProperty hitTangent
            || props.GetProp<StructProperty>("HitBinormal") is not StructProperty hitBinormal)
            return;
        float Float(string name, float fallback) => props.GetProp<FloatProperty>(name)?.Value ?? fallback;
        float width = Float("Width", 200f), height = Float("Height", 200f);
        float tileX = Float("TileX", 1f), tileY = Float("TileY", 1f);
        float offsetX = Float("OffsetX", 0f), offsetY = Float("OffsetY", 0f);
        Vector3 origin = UnrealTransform.Vector(hit);
        Vector3 tangent = UnrealTransform.Vector(hitTangent);
        Vector3 binormal = UnrealTransform.Vector(hitBinormal);
        // DecalRotation (degrees) turns the decal about its normal.
        float rotation = Float("DecalRotation", 0f) * MathF.PI / 180f;
        if (rotation != 0f)
        {
            (float sin, float cos) = MathF.SinCos(rotation);
            (tangent, binormal) = (tangent * cos + binormal * sin, binormal * cos - tangent * sin);
        }
        Vector2 Project(Vector3 world)
        {
            Vector3 d = world - origin;
            return new Vector2(0.5f + offsetX - Vector3.Dot(d, tangent) * tileX / width,
                0.5f + offsetY - Vector3.Dot(d, binormal) * tileY / height);
        }

        MaterialBuilder material = textures.MaterialFor(materialRef, $"{actor.ObjectName.Instanced}_decal");
        DecalComponent decal = ObjectBinary.From<DecalComponent>(component);
        byte[] binary = component.GetBinaryData();
        int samplesFrom = 4;
        int meshes = 0;
        Vector2 uvMin = new(float.MaxValue), uvMax = new(float.MinValue);
        foreach (StaticReceiverData receiver in decal.StaticReceivers)
        {
            int count = receiver.Vertices.Length;
            // Read in order for every vertex-lit receiver, drawn or not.
            LightMap_1D vertexMap = receiver.LightMap as LightMap_1D;
            byte[] samples = vertexMap != null ? FindVertexSamples(binary, count, ref samplesFrom) : null;
            if (count == 0 || !_receivers.TryGetValue(receiver.Component, out (Matrix4x4 World, JsonObject Lighting) on))
                continue;
            JsonObject lighting;
            if (samples != null)
                lighting = new JsonObject { ["type"] = "vertex", ["scale0"] = Json(vertexMap.ScaleVector1), ["scale1"] = Json(vertexMap.ScaleVector2) };
            else if (on.Lighting["type"]?.GetValue<string>() == "texture")
                lighting = (JsonObject)on.Lighting.DeepClone();
            else
            {
                _decalsUnlit++;
                continue;
            }

            Vector3[] positions = new Vector3[count];
            Vector3[] normals = new Vector3[count];
            Vector4[] tangents = new Vector4[count];
            Vector2[] uvs = new Vector2[count];
            for (int v = 0; v < count; v++)
            {
                DecalVertex vertex = receiver.Vertices[v];
                Vector3 normal = MeshCommand.SafeNormalize(MeshCommand.Unpack(vertex.TangentZ));
                positions[v] = UnrealSpace.Position(vertex.Position + normal * DecalLift);
                normals[v] = MeshCommand.SafeNormalize(UnrealSpace.Direction(normal));
                tangents[v] = Tangent(normals[v], vertex.TangentX, vertex.TangentZ);
                uvs[v] = Project(Vector3.Transform(vertex.Position, on.World));
                uvMin = Vector2.Min(uvMin, uvs[v]);
                uvMax = Vector2.Max(uvMax, uvs[v]);
            }
            int triangles = Math.Min((int)receiver.NumTriangles, receiver.Indices.Length / 3);
            bool flip = MeshCommand.ShouldFlipWinding(receiver.Indices.Select(i => (uint)i).ToArray(), positions, normals);
            string name = $"{packageName}_{actor.ObjectName.Instanced}_{meshes}";

            IMeshBuilder<MaterialBuilder> mesh;
            if (samples == null)
            {
                VERTEX[] vertices = new VERTEX[count];
                for (int v = 0; v < count; v++)
                    vertices[v] = new VERTEX(new VertexPositionNormalTangent(positions[v], normals[v], tangents[v]),
                        new VertexTexture2(uvs[v], receiver.Vertices[v].LightMapCoordinate));
                mesh = DecalMesh(name, material, vertices, receiver.Indices, triangles, flip);
            }
            else
            {
                VERTEX_LIT[] vertices = new VERTEX_LIT[count];
                for (int v = 0; v < count; v++)
                {
                    Vector4 color = Unit(samples, v * 8);
                    Vector4 directional = Unit(samples, v * 8 + 4);
                    vertices[v] = new VERTEX_LIT(new VertexPositionNormalTangent(positions[v], normals[v], tangents[v]),
                        new VertexColor1Texture4(color, uvs[v], uvs[v], new Vector2(directional.X, directional.Y), new Vector2(directional.Z, 0f)));
                }
                mesh = DecalMesh(name, material, vertices, receiver.Indices, triangles, flip);
            }
            if (mesh == null)
                continue;

            // Decals take no part in Godot lightmap bakes (lightmap_uv: false).
            NodeBuilder node = new NodeBuilder(name, new JsonObject { ["me_lightmap"] = lighting, ["decal"] = true, ["lightmap_uv"] = false });
            _decalsNode.AddNode(node);
            node.LocalMatrix = UnrealTransform.ToGltf(on.World);
            _scene.AddRigidMesh(mesh, node);
            meshes++;
        }
        Console.WriteLine($"  decal {actor.ObjectName.Instanced}: {pcc.GetEntry(materialRef)?.ObjectName.Instanced}, {meshes} of {decal.StaticReceivers.Length} receivers"
            + (meshes > 0 ? $", UVs ({uvMin.X:0.##}, {uvMin.Y:0.##}) to ({uvMax.X:0.##}, {uvMax.Y:0.##})" : ""));
        _decals++;
        _decalMeshes += meshes;
    }

    // One decal receiver's triangles; null when none survive (all degenerate).
    private static IMeshBuilder<MaterialBuilder> DecalMesh<TvM>(string name, MaterialBuilder material,
        VertexBuilder<VertexPositionNormalTangent, TvM, VertexEmpty>[] vertices, ushort[] indices, int triangles, bool flip)
        where TvM : struct, IVertexMaterial
    {
        MeshBuilder<VertexPositionNormalTangent, TvM, VertexEmpty> mesh = new MeshBuilder<VertexPositionNormalTangent, TvM, VertexEmpty>(name);
        PrimitiveBuilder<MaterialBuilder, VertexPositionNormalTangent, TvM, VertexEmpty> primitive = mesh.UsePrimitive(material);
        for (int t = 0; t < triangles; t++)
        {
            VertexBuilder<VertexPositionNormalTangent, TvM, VertexEmpty> a = vertices[indices[t * 3]];
            VertexBuilder<VertexPositionNormalTangent, TvM, VertexEmpty> b = vertices[indices[t * 3 + 1]];
            VertexBuilder<VertexPositionNormalTangent, TvM, VertexEmpty> c = vertices[indices[t * 3 + 2]];
            if (flip)
                primitive.AddTriangle(a, c, b);
            else
                primitive.AddTriangle(a, b, c);
        }
        return primitive.Triangles.Count > 0 ? mesh : null;
    }

    private static JsonArray Json(Vector3 v) => new JsonArray(v.X, v.Y, v.Z);

    // Unreal 3 blocks a moving actor when both the actor and its component collide and block,
    // and the component blocks non-zero-extent (capsule) traces.
    private static bool BlocksPlayer(PropertyCollection actorProps, PropertyCollection componentProps)
    {
        if (actorProps != null)
        {
            if (actorProps.GetProp<BoolProperty>("bCollideActors")?.Value == false
                || actorProps.GetProp<BoolProperty>("bBlockActors")?.Value == false)
                return false;
            string collisionType = actorProps.GetProp<EnumProperty>("CollisionType")?.Value.Instanced;
            if (collisionType is "COLLIDE_NoCollision" or "COLLIDE_TouchAll" or "COLLIDE_TouchWeapons" or "COLLIDE_BlockWeapons")
                return false;
        }
        return componentProps.GetProp<BoolProperty>("CollideActors")?.Value != false
            && componentProps.GetProp<BoolProperty>("BlockActors")?.Value != false
            && componentProps.GetProp<BoolProperty>("BlockNonZeroExtent")?.Value != false;
    }

    // Unreal 3 stops a zero-extent trace (a weapon's, a line of sight) at a component that
    // collides and blocks zero-extent checks, on an actor that collides; bBlockActors only
    // concerns movement, and COLLIDE_BlockWeapons means just this.
    private static bool BlocksWeapons(PropertyCollection actorProps, PropertyCollection componentProps)
    {
        if (actorProps != null)
        {
            if (actorProps.GetProp<BoolProperty>("bCollideActors")?.Value == false)
                return false;
            string collisionType = actorProps.GetProp<EnumProperty>("CollisionType")?.Value.Instanced;
            if (collisionType is "COLLIDE_NoCollision" or "COLLIDE_TouchAll" or "COLLIDE_TouchWeapons")
                return false;
        }
        return componentProps.GetProp<BoolProperty>("CollideActors")?.Value != false
            && componentProps.GetProp<BoolProperty>("BlockZeroExtent")?.Value != false;
    }

    private static MeshGeometry ReadGeometry(IMEPackage pcc, ExportEntry meshExport, TextureCache textures)
    {
        StaticMesh mesh = ObjectBinary.From<StaticMesh>(meshExport);
        PropertyCollection meshProps = meshExport.GetProperties();
        StaticMeshRenderData lod = mesh.LODModels[0];
        Vector3[] positions = lod.PositionVertexBuffer.VertexData;
        StaticMeshVertexBuffer.StaticMeshFullVertex[] vertexData = lod.VertexBuffer.VertexData;
        ushort[] indices = lod.IndexBuffer;

        int uvCount = (int)lod.VertexBuffer.NumTexCoords;
        bool fullUVs = lod.VertexBuffer.bUseFullPrecisionUVs;
        Vector2[][] uvs = new Vector2[uvCount][];
        for (int channel = 0; channel < uvCount; channel++)
        {
            uvs[channel] = new Vector2[positions.Length];
            for (int v = 0; v < positions.Length; v++)
            {
                uvs[channel][v] = fullUVs
                    ? vertexData[v].FullPrecisionUVs[channel]
                    : new Vector2(vertexData[v].HalfPrecisionUVs[channel].X, vertexData[v].HalfPrecisionUVs[channel].Y);
            }
        }

        // UV channel 0 shades. An unset LightMapCoordinateIndex means channel 1, which usually
        // carries a padded 0-1 lightmap layout. Not always, though (movers, which Unreal never
        // lightmaps, can tile there). Godot rasters every mesh into the shared atlas, so one
        // layout outside 0-1 covers the whole atlas and blocks every other mesh from the bake.
        int lightmapChannel = meshProps.GetProp<IntProperty>("LightMapCoordinateIndex")?.Value ?? 1;
        if (lightmapChannel <= 0 || lightmapChannel >= uvCount)
            lightmapChannel = 0;
        bool inRange = lightmapChannel > 0
            && uvs[lightmapChannel].All(uv => uv.X >= -0.01f && uv.X <= 1.01f && uv.Y >= -0.01f && uv.Y <= 1.01f);

        Vector3[] gltfPositions = new Vector3[positions.Length];
        Vector3[] normals = new Vector3[positions.Length];
        Vector4[] tangents = new Vector4[positions.Length];
        for (int v = 0; v < positions.Length; v++)
        {
            gltfPositions[v] = UnrealSpace.Position(positions[v]);
            normals[v] = MeshCommand.SafeNormalize(UnrealSpace.Direction(MeshCommand.Unpack(vertexData[v].TangentZ)));
            tangents[v] = Tangent(normals[v], vertexData[v].TangentX, vertexData[v].TangentZ);
        }
        uint[] wideIndices = indices.Select(i => (uint)i).ToArray();

        MeshGeometry geometry = new MeshGeometry
        {
            Name = meshExport.ObjectName.Instanced,
            Lod = lod,
            GltfPositions = gltfPositions,
            Normals = normals,
            Tangents = tangents,
            UVs = uvs,
            LightmapChannel = lightmapChannel,
            LightmapInRange = inRange,
            FlipWinding = MeshCommand.ShouldFlipWinding(wideIndices, gltfPositions, normals),
            Bounds = mesh.Bounds,
            // A mesh from another package (an effect's) gets its materials from its caller.
            SectionMaterials = textures.Package == pcc
                ? lod.Elements.Select(e => DrawnMaterial(textures, e.Material, $"{meshExport.ObjectName.Instanced}_mat{e.MaterialIndex}")).ToArray()
                : new MaterialBuilder[lod.Elements.Length],
            Positions = positions,
        };

        bool useSimple = meshProps.GetProp<BoolProperty>("UseSimpleBoxCollision")?.Value == true;
        List<Vector3[]> hulls = ReadBodySetup(pcc, meshProps);
        if (useSimple && hulls.Count > 0)
        {
            geometry.Hulls = hulls;
        }
        else
        {
            kDOPCollisionTriangle[] tree = mesh.kDOPTreeME3UDKLE?.Triangles;
            geometry.CollisionTriangles = tree != null
                ? tree.Select(t => ((int)t.Vertex1, (int)t.Vertex2, (int)t.Vertex3)).ToList()
                : Enumerable.Range(0, indices.Length / 3).Select(t => ((int)indices[t * 3], (int)indices[t * 3 + 1], (int)indices[t * 3 + 2])).ToList();
        }
        return geometry;
    }

    // A render mesh: shading UVs, the given channel as the second UV set, and, for a vertex
    // lightmap, its samples (raw quantized bytes; see AddRenderInstance). Null when none of
    // its sections are drawn.
    private static IMeshBuilder<MaterialBuilder> BuildRender(MeshGeometry g, int[] overrides, TextureCache textures,
        int uv2, byte[] samples) => BuildRender(g, SectionMaterials(g, overrides, textures), uv2, samples);

    // The same with each section's material already chosen (null: not drawn). A mesh whose
    // materials read UV channels 2 and 3 (in_uv_extra) carries them too: in TEXCOORD_2/3
    // (Godot's CUSTOM0), or on a vertex-lit mesh, whose CUSTOM0 holds its directional samples,
    // in TEXCOORD_4/5 (CUSTOM1).
    private static IMeshBuilder<MaterialBuilder> BuildRender(MeshGeometry g, MaterialBuilder[] materials, int uv2, byte[] samples)
    {
        int count = g.GltfPositions.Length;
        if (materials.Any(m => Reads(m, "in_uv_extra")))
        {
            // UE3 hands a material reading past the mesh's last channel that last channel.
            Vector2[] channel2 = g.UVs[Math.Min(2, g.UVs.Length - 1)];
            Vector2[] channel3 = g.UVs[Math.Min(3, g.UVs.Length - 1)];
            if (samples == null)
            {
                VERTEX_LIT[] extra = new VERTEX_LIT[count];
                for (int v = 0; v < count; v++)
                {
                    extra[v] = new VERTEX_LIT(new VertexPositionNormalTangent(g.GltfPositions[v], g.Normals[v], g.Tangents[v]),
                        new VertexColor1Texture4(Vector4.One, g.UVs[0][v], g.UVs[uv2][v], channel2[v], channel3[v]));
                }
                return AddSections(new MeshBuilder<VertexPositionNormalTangent, VertexColor1Texture4, VertexEmpty>(g.Name), extra, g, materials);
            }
            VertexBuilder<VertexPositionNormalTangent, VertexMerged, VertexEmpty>[] litExtra = new VertexBuilder<VertexPositionNormalTangent, VertexMerged, VertexEmpty>[count];
            for (int v = 0; v < count; v++)
            {
                Vector4 directional = Unit(samples, v * 8 + 4);
                litExtra[v] = new(new VertexPositionNormalTangent(g.GltfPositions[v], g.Normals[v], g.Tangents[v]),
                    new VertexMerged(Unit(samples, v * 8), g.UVs[0][v], g.UVs[uv2][v], new Vector2(directional.X, directional.Y),
                        new Vector2(directional.Z, 0f), channel2[v], channel3[v], Vector2.Zero));
            }
            return AddSections(new MeshBuilder<VertexPositionNormalTangent, VertexMerged, VertexEmpty>(g.Name), litExtra, g, materials);
        }
        if (samples == null)
        {
            VERTEX[] vertices = new VERTEX[count];
            for (int v = 0; v < count; v++)
                vertices[v] = new VERTEX(new VertexPositionNormalTangent(g.GltfPositions[v], g.Normals[v], g.Tangents[v]), new VertexTexture2(g.UVs[0][v], g.UVs[uv2][v]));
            return AddSections(new MeshBuilder<VertexPositionNormalTangent, VertexTexture2, VertexEmpty>(g.Name), vertices, g, materials);
        }

        VERTEX_LIT[] lit = new VERTEX_LIT[count];
        for (int v = 0; v < count; v++)
        {
            Vector4 color = Unit(samples, v * 8);
            Vector4 directional = Unit(samples, v * 8 + 4);
            lit[v] = new VERTEX_LIT(new VertexPositionNormalTangent(g.GltfPositions[v], g.Normals[v], g.Tangents[v]),
                new VertexColor1Texture4(color, g.UVs[0][v], g.UVs[uv2][v],
                    new Vector2(directional.X, directional.Y), new Vector2(directional.Z, 0f)));
        }
        return AddSections(new MeshBuilder<VertexPositionNormalTangent, VertexColor1Texture4, VertexEmpty>(g.Name), lit, g, materials);
    }

    // Each section's material: the component's override for its element, else the mesh's own.
    // Overrides come from the instance's own package; the mesh's own materials were resolved in
    // the package it was read from. Null for sections that aren't drawn.
    private static MaterialBuilder[] SectionMaterials(MeshGeometry g, int[] overrides, TextureCache textures)
    {
        MaterialBuilder[] materials = new MaterialBuilder[g.Lod.Elements.Length];
        for (int s = 0; s < materials.Length; s++)
        {
            StaticMeshElement element = g.Lod.Elements[s];
            materials[s] = element.MaterialIndex < overrides.Length && overrides[element.MaterialIndex] != 0
                ? DrawnMaterial(textures, overrides[element.MaterialIndex], $"{g.Name}_mat{element.MaterialIndex}")
                : g.SectionMaterials[s];
        }
        return materials;
    }

    // A vertex's glTF tangent from Unreal's TangentX and TangentZ (whose W holds the bitangent
    // sign), so the translated shaders see the original tangent frame: Unreal's bitangent is
    // cross(TangentZ, TangentX) * sign, and the axis swap to glTF is a reflection, which flips
    // cross products, so glTF's bitangent (cross(normal, tangent) * w) needs w = -sign.
    private static Vector4 Tangent(Vector3 normal, PackedNormal tangentX, PackedNormal tangentZ)
    {
        Vector3 t = UnrealSpace.Direction(MeshCommand.Unpack(tangentX));
        t -= normal * Vector3.Dot(normal, t);
        t = t.LengthSquared() > 1e-8f ? Vector3.Normalize(t) : AnyPerpendicular(normal);
        float sign = tangentZ.W >= 128 ? 1f : -1f;
        return new Vector4(t, -sign);
    }

    private static Vector3 AnyPerpendicular(Vector3 n) =>
        Vector3.Normalize(Vector3.Cross(n, MathF.Abs(n.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY));

    // An FColor (stored B, G, R, A) as 0-1 RGB.
    private static Vector4 Unit(byte[] bgra, int offset) =>
        new Vector4(bgra[offset + 2] / 255f, bgra[offset + 1] / 255f, bgra[offset] / 255f, 1f);

    // A section's material, or null for modulated sections (decals) and lit additive ones,
    // which without their shaders would be opaque cards. Unlit additive sections (the neon
    // signs) stay: MaterialFor makes them additive, with their translated shader.
    private static MaterialBuilder DrawnMaterial(TextureCache textures, int material, string fallbackName)
    {
        string blend = textures.BlendMode(material);
        bool unlitAdditive = blend == "BLEND_Additive" && textures.LightingModel(material) == "MLM_Unlit";
        if (unlitAdditive || blend is not ("BLEND_Additive" or "BLEND_Modulate"))
            return textures.MaterialFor(material, fallbackName);
        // Listed in the summary, once per mesh section, so what goes missing is visible.
        string dropped = $"{textures.MaterialName(material) ?? fallbackName} ({blend["BLEND_".Length..]})";
        DroppedSections.AddOrUpdate(dropped, 1, (_, n) => n + 1);
        return null;
    }

    // Material (blend) -> how many mesh sections DrawnMaterial dropped, for this run's level
    // (emptied when one starts): the entry's own, since levels export side by side
    // (ExtractQueue), else the process's.
    internal static System.Collections.Concurrent.ConcurrentDictionary<string, int> DroppedSections =>
        EntryScope.Current?.DroppedSections ?? ProcessDroppedSections;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> ProcessDroppedSections = new();

    private static IMeshBuilder<MaterialBuilder> AddSections<TvM>(MeshBuilder<VertexPositionNormalTangent, TvM, VertexEmpty> builder,
        VertexBuilder<VertexPositionNormalTangent, TvM, VertexEmpty>[] vertices, MeshGeometry g, MaterialBuilder[] materials)
        where TvM : struct, IVertexMaterial
    {
        ushort[] indices = g.Lod.IndexBuffer;
        int drawn = 0;
        for (int s = 0; s < g.Lod.Elements.Length; s++)
        {
            StaticMeshElement element = g.Lod.Elements[s];
            MaterialBuilder material = materials[s];
            if (material == null)
                continue;
            PrimitiveBuilder<MaterialBuilder, VertexPositionNormalTangent, TvM, VertexEmpty> primitive = builder.UsePrimitive(material);
            for (int t = 0; t < element.NumTriangles; t++)
            {
                long i = element.FirstIndex + t * 3L;
                if (!g.Draws(i))
                    continue;
                VertexBuilder<VertexPositionNormalTangent, TvM, VertexEmpty> a = vertices[indices[i]];
                VertexBuilder<VertexPositionNormalTangent, TvM, VertexEmpty> b = vertices[indices[i + 1]];
                VertexBuilder<VertexPositionNormalTangent, TvM, VertexEmpty> c = vertices[indices[i + 2]];
                if (g.FlipWinding)
                    primitive.AddTriangle(a, c, b);
                else
                    primitive.AddTriangle(a, b, c);
            }
            drawn++;
        }
        return drawn > 0 ? builder : null;
    }

    // A texture lightmap's atlas page, shared by many meshes, goes out once. glTF has no
    // free-standing textures, so each of its two maps is the base color of an unlit material
    // on a placeholder triangle (LightmapPages/Page_<n>_<map>, with "lightmap_page" and "map"
    // in its extras); the loader takes the textures and drops the node.
    private int LightmapPage(IMEPackage pcc, LightMap_2D map)
    {
        string key = $"{pcc.FilePath}|{map.Texture1}|{map.Texture2}";
        if (_lightmapPages.TryGetValue(key, out int page))
            return page;
        MemoryImage? color = DecodeLightmap(pcc, map.Texture1);
        MemoryImage? directional = DecodeLightmap(pcc, map.Texture2);
        page = color != null && directional != null ? _pageCount++ : -1;
        _lightmapPages[key] = page;
        if (page >= 0)
        {
            AddLightmapTexture(page, "color", color.Value);
            AddLightmapTexture(page, "directional", directional.Value);
        }
        return page;
    }

    // Lightmaps are small enough to keep at full size.
    private static MemoryImage? DecodeLightmap(IMEPackage pcc, int uIndex)
    {
        if (!pcc.TryGetUExport(uIndex, out ExportEntry export))
            return null;
        try
        {
            Texture2D texture = new LegendaryExplorerCore.Unreal.Classes.Texture2D(export);
            Texture2DMipInfo top = texture.Mips.First(m => m.storageType != StorageTypes.empty);
            // ME1's own data and mips; encoded by us only if its format has no DDS mapping.
            MemoryImage? image = DdsTextures.Original(export, top.width);
            if (image == null && MaterialBaker.Pixels.MipBgra(export, texture, top) is byte[] bgra)
                image = DdsTextures.Encode(bgra, top.width, top.height, normalMap: false);
            if (image == null)
                Console.Error.WriteLine($"  could not decode lightmap {export.InstancedFullPath}");
            return image;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  could not decode lightmap {export.InstancedFullPath}: {ex.Message}");
            return null;
        }
    }

    private void AddLightmapTexture(int page, string map, MemoryImage image)
    {
        string name = $"Page_{page}_{map}";
        MaterialBuilder material = new MaterialBuilder($"LightmapPage_{page}_{map}").WithUnlitShader().WithChannelImage(KnownChannel.BaseColor, image);
        MeshBuilder<VertexPosition, VertexTexture1, VertexEmpty> mesh = new MeshBuilder<VertexPosition, VertexTexture1, VertexEmpty>(name);
        mesh.UsePrimitive(material).AddTriangle(
            new(new VertexPosition(0f, 0f, 0f), new VertexTexture1(new Vector2(0f, 0f))),
            new(new VertexPosition(0.01f, 0f, 0f), new VertexTexture1(new Vector2(1f, 0f))),
            new(new VertexPosition(0f, 0f, 0.01f), new VertexTexture1(new Vector2(0f, 1f))));
        NodeBuilder node = new NodeBuilder(name, new JsonObject { ["lightmap_page"] = page, ["map"] = map });
        _lightmapPagesNode.AddNode(node);
        _scene.AddRigidMesh(mesh, node);
    }

    // The textures the translated material shaders sample, carried like the lightmap pages:
    // MaterialTextures/Texture_<n>, with "material_texture" (its key) in the node's extras.
    private void AddMaterialTextures() => AddMaterialTextures(_scene, _root, _carriedTextures);

    // The same under any node (an NPC look's PawnAsset root); returns how many it carried.
    internal static int AddMaterialTextures(SceneBuilder scene, NodeBuilder parent, Dictionary<string, MemoryImage?> carriedTextures)
    {
        NodeBuilder carrier = parent.CreateNode("MaterialTextures");
        int count = 0;
        foreach ((string key, MemoryImage? image) in carriedTextures.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!image.HasValue)
                continue;
            string name = $"Texture_{count++}";
            MaterialBuilder material = new MaterialBuilder(name).WithUnlitShader().WithChannelImage(KnownChannel.BaseColor, image.Value);
            MeshBuilder<VertexPosition, VertexTexture1, VertexEmpty> mesh = new MeshBuilder<VertexPosition, VertexTexture1, VertexEmpty>(name);
            mesh.UsePrimitive(material).AddTriangle(
                new(new VertexPosition(0f, 0f, 0f), new VertexTexture1(new Vector2(0f, 0f))),
                new(new VertexPosition(0.01f, 0f, 0f), new VertexTexture1(new Vector2(1f, 0f))),
                new(new VertexPosition(0f, 0f, 0.01f), new VertexTexture1(new Vector2(0f, 1f))));
            NodeBuilder node = new NodeBuilder(name, new JsonObject { ["material_texture"] = key });
            carrier.AddNode(node);
            scene.AddRigidMesh(mesh, node);
        }
        Console.WriteLine($"Material textures: {count} carried for the translated shaders.");
        return count;
    }

    // A StaticMesh's simplified collision (its RB_BodySetup's AggGeom), as point sets in
    // mesh-local Unreal space. Boxes become their 8 corners; spheres and capsules their
    // bounding boxes.
    private static List<Vector3[]> ReadBodySetup(IMEPackage pcc, PropertyCollection meshProps)
    {
        List<Vector3[]> hulls = new List<Vector3[]>();
        if (meshProps.GetProp<ObjectProperty>("BodySetup") is not ObjectProperty bodyRef
            || !pcc.TryGetUExport(bodyRef.Value, out ExportEntry body))
            return hulls;
        if (body.GetProperties().GetProp<StructProperty>("AggGeom") is StructProperty agg)
            hulls.AddRange(ReadAggGeom(agg));
        return hulls;
    }

    internal static List<Vector3[]> ReadAggGeom(StructProperty agg)
    {
        List<Vector3[]> hulls = new List<Vector3[]>();
        foreach (StructProperty convex in agg.GetProp<ArrayProperty<StructProperty>>("ConvexElems") ?? Enumerable.Empty<StructProperty>())
        {
            Vector3[] points = (convex.GetProp<ArrayProperty<StructProperty>>("VertexData") ?? Enumerable.Empty<StructProperty>())
                .Select(UnrealTransform.Vector).ToArray();
            if (points.Length >= 4)
                hulls.Add(points);
        }
        foreach (StructProperty box in agg.GetProp<ArrayProperty<StructProperty>>("BoxElems") ?? Enumerable.Empty<StructProperty>())
        {
            Vector3 half = new Vector3(
                box.GetProp<FloatProperty>("X")?.Value ?? 0f,
                box.GetProp<FloatProperty>("Y")?.Value ?? 0f,
                box.GetProp<FloatProperty>("Z")?.Value ?? 0f) * 0.5f;
            hulls.Add(BoxCorners(half, UnrealTransform.Matrix(box.GetProp<StructProperty>("TM"))));
        }
        foreach (StructProperty sphere in agg.GetProp<ArrayProperty<StructProperty>>("SphereElems") ?? Enumerable.Empty<StructProperty>())
        {
            float r = sphere.GetProp<FloatProperty>("Radius")?.Value ?? 0f;
            hulls.Add(BoxCorners(new Vector3(r), UnrealTransform.Matrix(sphere.GetProp<StructProperty>("TM"))));
        }
        foreach (StructProperty capsule in agg.GetProp<ArrayProperty<StructProperty>>("SphylElems") ?? Enumerable.Empty<StructProperty>())
        {
            float r = capsule.GetProp<FloatProperty>("Radius")?.Value ?? 0f;
            float length = capsule.GetProp<FloatProperty>("Length")?.Value ?? 0f;
            hulls.Add(BoxCorners(new Vector3(r, r, length * 0.5f + r), UnrealTransform.Matrix(capsule.GetProp<StructProperty>("TM"))));
        }
        return hulls;
    }

    private static Vector3[] BoxCorners(Vector3 half, Matrix4x4 tm)
    {
        Vector3[] corners = new Vector3[8];
        for (int i = 0; i < 8; i++)
        {
            Vector3 local = new Vector3((i & 1) != 0 ? half.X : -half.X, (i & 2) != 0 ? half.Y : -half.Y, (i & 4) != 0 ? half.Z : -half.Z);
            corners[i] = Vector3.Transform(local, tm);
        }
        return corners;
    }

    private void AddBlockingVolume(IMEPackage pcc, ExportEntry actor, PropertyCollection props, Matrix4x4 actorToWorld)
    {
        if (props.GetProp<ObjectProperty>("BrushComponent") is not ObjectProperty brushRef
            || !pcc.TryGetUExport(brushRef.Value, out ExportEntry brush))
            return;
        PropertyCollection brushProps = brush.GetProperties();
        if (!BlocksPlayer(props, brushProps))
            return;
        if (brushProps.GetProp<StructProperty>("BrushAggGeom") is StructProperty agg)
        {
            // Volumes cast no shadow, so lights shine through them.
            foreach (Vector3[] hull in ReadAggGeom(agg))
                AddHull(hull, actorToWorld, castsShadow: false);
        }
    }

    // A hull goes out as a fan of triangles over its points: the loader only reads the points
    // (Godot builds the convex shape from them), and a fan keeps every point in the mesh. One
    // that casts no shadow (blocking volumes, hidden meshes) carries "blocks_light": false, so
    // characters' light traces pass through it.
    // weaponsOnly: it stops only weapons and sight ("weapons_only": true).
    private void AddHull(Vector3[] localPoints, Matrix4x4 world, bool castsShadow, bool weaponsOnly = false)
    {
        COLLISION_VERTEX[] points = localPoints.Select(p => new COLLISION_VERTEX(UnrealSpace.Position(Vector3.Transform(p, world)))).ToArray();
        // Outside the playable area when its bounding box is (a slanted hull whose box touches
        // the area is kept, which only errs toward keeping collision).
        if (CollisionBounds is (Vector3 areaMin, Vector3 areaMax))
        {
            Vector3 min = points[0].Geometry.Position, max = min;
            foreach (COLLISION_VERTEX point in points)
            {
                min = Vector3.Min(min, point.Geometry.Position);
                max = Vector3.Max(max, point.Geometry.Position);
            }
            if (min.X > areaMax.X || min.Y > areaMax.Y || min.Z > areaMax.Z
                || max.X < areaMin.X || max.Y < areaMin.Y || max.Z < areaMin.Z)
            {
                _droppedHulls++;
                return;
            }
        }
        MeshBuilder<VertexPosition, VertexEmpty, VertexEmpty> hull = new MeshBuilder<VertexPosition, VertexEmpty, VertexEmpty>($"Hull_{_hullCount}");
        PrimitiveBuilder<MaterialBuilder, VertexPosition, VertexEmpty, VertexEmpty> primitive = hull.UsePrimitive(_collisionMaterial);
        for (int i = 1; i + 1 < points.Length; i++)
            primitive.AddTriangle(points[0], points[i], points[i + 1]);
        NodeBuilder node = _collision.CreateNode(hull.Name);
        if (weaponsOnly)
            node.Extras = new JsonObject { ["blocks_light"] = false, ["weapons_only"] = true };
        else if (!castsShadow)
            node.Extras = new JsonObject { ["blocks_light"] = false };
        _scene.AddRigidMesh(hull, node);
        _hullCount++;
        if (weaponsOnly)
            _weaponsHulls++;
        else if (!castsShadow)
            _unlitHulls++;
    }

    // Whether a triangle touches a box, by the separating axis test (Akenine-Möller): the box's
    // three axes, the triangle's normal, and the nine crossings of their edges. A big triangle
    // reaching through the box from far outside still counts.
    private static bool TriangleTouchesBox(Vector3 a, Vector3 b, Vector3 c, Vector3 boxMin, Vector3 boxMax)
    {
        Vector3 center = (boxMin + boxMax) * 0.5f;
        Vector3 half = (boxMax - boxMin) * 0.5f;
        Vector3 v0 = a - center, v1 = b - center, v2 = c - center;
        Vector3 e0 = v1 - v0, e1 = v2 - v1, e2 = v0 - v2;

        // Separated along an axis when the triangle's projection misses the box's.
        bool Separated(Vector3 axis)
        {
            float p0 = Vector3.Dot(v0, axis), p1 = Vector3.Dot(v1, axis), p2 = Vector3.Dot(v2, axis);
            float radius = half.X * MathF.Abs(axis.X) + half.Y * MathF.Abs(axis.Y) + half.Z * MathF.Abs(axis.Z);
            return MathF.Min(p0, MathF.Min(p1, p2)) > radius || MathF.Max(p0, MathF.Max(p1, p2)) < -radius;
        }

        if (Separated(Vector3.UnitX) || Separated(Vector3.UnitY) || Separated(Vector3.UnitZ))
            return false;
        if (Separated(Vector3.Cross(e0, e1)))
            return false;
        foreach (Vector3 edge in (ReadOnlySpan<Vector3>)[e0, e1, e2])
        {
            if (Separated(Vector3.Cross(Vector3.UnitX, edge)) || Separated(Vector3.Cross(Vector3.UnitY, edge))
                || Separated(Vector3.Cross(Vector3.UnitZ, edge)))
                return false;
        }
        return true;
    }

    // The levels a light may reach, or null for every level. A light can be limited to its own
    // level and the ones it names, e.g. the Wards' sky directional (in _00_ART) only reaches the
    // open areas 01, 02, 08, 09, and 10. ME1 names areas, not packages (there's no
    // BIOA_STA60_01.pcc), so the game matches these as package-name prefixes. Lightmaps already
    // honor this; the game's light environments need it.
    private static JsonArray LightLevels(ExportEntry component, PropertyCollection props)
    {
        if (props.GetProp<BoolProperty>("bOnlyAffectSameAndSpecifiedLevels")?.Value != true)
            return null;
        JsonArray levels = new JsonArray(Path.GetFileNameWithoutExtension(component.FileRef.FilePath));
        foreach (NameProperty level in props.GetProp<ArrayProperty<NameProperty>>("OtherLevelsToAffect") ?? Enumerable.Empty<NameProperty>())
        {
            string name = level.Value.Instanced;
            if (!string.IsNullOrEmpty(name) && name != "None")
                levels.Add(name);
        }
        return levels;
    }

    // Unreal light components become KHR_lights_punctual lights. Intensities are only a
    // starting point; the raw Unreal values ride along in the node's extras for the loader.
    private void AddLight(ExportEntry component, Matrix4x4 world, ExportEntry actor)
    {
        PropertyCollection props = component.GetProperties();
        if (props.GetProp<BoolProperty>("bEnabled")?.Value == false)
            return;

        float brightness = props.GetProp<FloatProperty>("Brightness")?.Value ?? 1f;
        float radius = props.GetProp<FloatProperty>("Radius")?.Value ?? 1024f;
        float falloff = props.GetProp<FloatProperty>("FalloffExponent")?.Value ?? 2f;
        Vector3 color = UnrealTransform.SrgbColor(props.GetProp<StructProperty>("LightColor"));

        // A sky light is a level's uniform ambient fill (upper and lower hemisphere). glTF has
        // no such light, so it goes out as an empty node whose extras hold its values.
        if (component.ClassName == "SkyLightComponent")
        {
            Vector3 lower = UnrealTransform.SrgbColor(props.GetProp<StructProperty>("LowerColor"));
            JsonObject skyExtras = new JsonObject
            {
                ["ue_class"] = component.ClassName,
                ["ue_brightness"] = brightness,
                ["ue_color"] = new JsonArray(color.X, color.Y, color.Z),
                ["ue_lower_brightness"] = props.GetProp<FloatProperty>("LowerBrightness")?.Value ?? 0f,
                ["ue_lower_color"] = new JsonArray(lower.X, lower.Y, lower.Z),
                ["ue_channels"] = LightChannels(component),
                ["ue_dynamic"] = DynamicLight(component, actor),
            };
            if (LightLevels(component, props) is JsonArray skyLevels)
                skyExtras["ue_levels"] = skyLevels;
            _lights.AddNode(new NodeBuilder($"SkyLight_{_lightCount++}", skyExtras));
            Console.WriteLine($"  sky light: brightness {brightness}, color {color}");
            return;
        }

        LightBuilder light;
        switch (component.ClassName)
        {
            case "PointLightComponent":
            case "DominantPointLightComponent":
                light = new LightBuilder.Point { Range = radius * UnrealSpace.UnitsToMeters };
                break;
            case "SpotLightComponent":
            case "DominantSpotLightComponent":
                // glTF needs 0 <= inner < outer <= 90 degrees, exclusive at 90 for the inner cone.
                float outer = Math.Clamp(props.GetProp<FloatProperty>("OuterConeAngle")?.Value ?? 44f, 1f, 89.9f);
                float inner = Math.Clamp(props.GetProp<FloatProperty>("InnerConeAngle")?.Value ?? 0f, 0f, outer - 0.1f);
                // SharpGLTF leaves out cone angles equal to glTF's defaults (inner 0, outer 45°),
                // and Godot 4.7's importer reads both keys without checking: a missing inner logs
                // an error, and a missing outer reads as 0, so the light is dropped. Keep both
                // just off their defaults so they're always written.
                const float NotDefault = 1e-4f;
                float innerRadians = MathF.Max(inner * MathF.PI / 180f, NotDefault);
                float outerRadians = outer * MathF.PI / 180f;
                if (MathF.Abs(outerRadians - MathF.PI / 4f) < NotDefault)
                    outerRadians = MathF.PI / 4f - NotDefault;
                light = new LightBuilder.Spot
                {
                    Range = radius * UnrealSpace.UnitsToMeters,
                    InnerConeAngle = innerRadians,
                    OuterConeAngle = outerRadians,
                };
                break;
            case "DirectionalLightComponent":
            case "DominantDirectionalLightComponent":
                light = new LightBuilder.Directional();
                break;
            default:
                _skipped[component.ClassName] = _skipped.GetValueOrDefault(component.ClassName) + 1;
                return;
        }
        light.Color = color;
        light.Intensity = brightness;

        JsonObject extras = new JsonObject
        {
            ["ue_class"] = component.ClassName,
            ["ue_brightness"] = brightness,
            ["ue_radius"] = radius,
            ["ue_falloff"] = falloff,
            ["ue_channels"] = LightChannels(component),
            ["ue_dynamic"] = DynamicLight(component, actor),
            ["ue_composite_shadow"] = CompositeShadow(component),
            ["ue_shadow_direction"] = ShadowDirection(component),
        };
        if (CompositeShadow(component))
        {
            _shadowLights++;
            if (ShadowDirection(component))
                _steeringLights++;
        }
        if (LightLevels(component, props) is JsonArray levels)
            extras["ue_levels"] = levels;
        // What a light pass needs (LightPasses): the GUID its instances' shadow maps name, its
        // linear color (glTF's light color is ours to read back only through the importer), and
        // a spot's own cone angles (the glTF ones are clamped to glTF's limits).
        if (LightPasses)
        {
            extras["ue_guid"] = GuidText(props.GetProp<StructProperty>("LightGuid"));
            extras["ue_color"] = new JsonArray(color.X, color.Y, color.Z);
            if (component.ClassName is "SpotLightComponent" or "DominantSpotLightComponent")
                extras["ue_cone"] = new JsonArray(props.GetProp<FloatProperty>("InnerConeAngle")?.Value ?? 0f,
                    props.GetProp<FloatProperty>("OuterConeAngle")?.Value ?? 44f);
        }
        NodeBuilder node = new NodeBuilder($"{component.ClassName.Replace("Component", "")}_{_lightCount}", extras);
        _lights.AddNode(node);
        // A car's lights ride with it (the game moves them; LevelCars.cs).
        if (_carOf.TryGetValue(actor.UIndex, out CarBuild car))
            car.Lights.Add(node.Name);

        // Unreal lights shine along their +X axis; glTF lights along their node's -Z.
        Vector3 position = UnrealSpace.Position(world.Translation);
        Vector3 forward = MeshCommand.SafeNormalize(UnrealSpace.Direction(new Vector3(world.M11, world.M12, world.M13)));
        if (LightPasses)
            RecordLiveLight(component, props, position, forward, radius, brightness);
        Vector3 up = MathF.Abs(forward.Y) > 0.99f ? Vector3.UnitX : Vector3.UnitY;
        node.LocalMatrix = Matrix4x4.CreateWorld(position, forward, up);
        _scene.AddLight(light, node);
        _lightCount++;
    }

    public void Write(string outPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        // Every package's path network is in: route the walkers' legs ME1 can't walk straight.
        RouteWalkers();
        if (Paths)
            WritePaths();
        // Every light is in: which ones each lightmapped instance draws live (LevelLightPasses.cs).
        if (LightPasses)
            AssignLightPasses();
        Steps?.Next("Building the level");
        AddMaterialTextures();
        Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        SharpGLTF.Schema2.ModelRoot model = _scene.ToGltf2(Program.GltfSettings);
        string dds = DdsTextures.Convert(model);
        double built = clock.Elapsed.TotalSeconds;
        Steps?.Next("Saving the level");
        OutputFiles.Write(outPath, temporary => model.SaveGLB(temporary, Program.GlbSettings));
        WriteLooks(outPath);
        Console.WriteLine($"Wrote {outPath}: {_renders.Count} meshes, {_instances} instances, {_materials.Count} materials, "
            + $"{_images.Count} textures, {_lightCount} lights, {_hullCount} hulls, {_trimeshTriangles} collision triangles "
            + $"(glTF built in {built:0.0} s, saved in {clock.Elapsed.TotalSeconds - built:0.0} s).");
        Console.WriteLine($"Textures: {dds}.");
        Console.WriteLine($"Character shadows: {_shadowLights} of {_lightCount} lights cast them, {_steeringLights} steer them; light passes through {_unlitHulls} of {_hullCount} hulls and {_shadowlessTriangles} of {_trimeshTriangles} collision triangles (volumes, hidden or shadowless meshes).");
        Console.WriteLine($"Weapons-only collision (stops shots and sight, not characters): {_weaponsHulls} hulls, {_weaponsTriangles} triangles.");
        if (CollisionBounds is (Vector3 areaMin, Vector3 areaMax))
            Console.WriteLine($"Collision bounds {areaMin} to {areaMax}: dropped {_droppedHulls} hulls and {_droppedTriangles} collision triangles outside.");
        Console.WriteLine($"Original lighting: {_textureLit} instances from {_pageCount} lightmap pages, {_vertexLit} from vertex lightmaps, "
            + $"{_instances - _textureLit - _vertexLit} without; {_placeables} placeables.");
        if (LightPasses)
            Console.WriteLine(LightPassSummary());
        Console.WriteLine(MergeSummary());
        Console.WriteLine($"Particles: {_emitters} emitters from {_particleSystems.Count(s => s.Value.Count > 0)} of {_particleSystems.Count} systems.");
        Console.WriteLine($"Start markers: {_markerCount}.");
        Console.WriteLine($"Decals: {_decals}, drawn on {_decalMeshes} receivers ({_decalsUnlit} without original lighting left out).");
        Console.WriteLine($"Skeletal placeables: {_skeletalPlaceables} from {_skeletalAssets.Count} models, "
            + $"{_sounds.Values.Count(v => v != null)} of {_sounds.Count} sounds to {_soundsDir}.");
        Console.WriteLine($"Placeable effects: {_effects}.");
        Console.WriteLine($"Targets (named placeables): {_targetNames.Count}, {_targetSigns} signs, {_targetLoot} lootable; "
            + string.Join(", ", _targetNames.GroupBy(n => n).OrderBy(g => g.Key).Select(g => g.Count() > 1 ? $"{g.Key} x{g.Count()}" : g.Key)) + ".");
        if (_moverCount > 0)
            Console.WriteLine($"Movers (looping matinees from level load): {_moverCount}.");
        if (_carCount > 0)
            Console.WriteLine($"Elevator cars: {_carCount}.");
        Console.WriteLine($"Ambient sounds: {_ambientSounds} ({_ambientMusic} music); music volumes: {_musicVolumeCount}; stream volumes: {_streamVolumeCount}.");
        if (_pawnsNode != null)
        {
            Console.WriteLine($"NPCs: {_pawns} from {_pawnAssets.Count} looks; {_pawnsAtStations} at action stations, "
                + $"{_pawnsRevealed} shown by Kismet, {_pawnsUnposed} without a pose.");
            if (_missingClips.Count > 0)
                Console.WriteLine("NPC clips not found: " + string.Join(", ", _missingClips));
            if (_unusableClips.Count > 0)
                Console.WriteLine("NPC clips left out (no track fits): " + string.Join(", ", _unusableClips));
            Console.WriteLine($"Walkers: {_walkers} ({_walkerPoints} points)"
                + (_walkersLeftOut.Count > 0 ? "; left standing: " + string.Join(", ", _walkersLeftOut) : "") + ".");
            foreach (string route in _walkerRoutes)
                Console.WriteLine("  " + route);
        }
        if (Paths)
        {
            Console.WriteLine(PathSummary());
            Console.WriteLine(CoverSummary());
            Console.WriteLine(ZoneSummary());
        }
        if (_skipped.Count > 0)
            Console.WriteLine("Skipped: " + string.Join(", ", _skipped.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} {kv.Value}")));
        if (DroppedSections.Count > 0)
            Console.WriteLine("Dropped sections: " + string.Join(", ", DroppedSections.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} {kv.Value}")));
    }
}

// Unreal 3 transforms (row-vector matrices, as System.Numerics uses) and their glTF form.
public static class UnrealTransform
{
    // An actor's LocalToWorld: pre-pivot, then scale, rotation, and location.
    public static Matrix4x4 ActorToWorld(PropertyCollection props)
    {
        float drawScale = props.GetProp<FloatProperty>("DrawScale")?.Value ?? 1f;
        Vector3 drawScale3D = props.GetProp<StructProperty>("DrawScale3D") is StructProperty s ? Vector(s) : Vector3.One;
        Vector3 prePivot = props.GetProp<StructProperty>("PrePivot") is StructProperty p ? Vector(p) : Vector3.Zero;
        return Matrix4x4.CreateTranslation(-prePivot)
            * ScaleRotationTranslation(drawScale * drawScale3D, props.GetProp<StructProperty>("Rotation"), Location(props, "Location"));
    }

    // A primitive component's own offset from its actor.
    public static Matrix4x4 ComponentToActor(PropertyCollection props)
    {
        float scale = props.GetProp<FloatProperty>("Scale")?.Value ?? 1f;
        Vector3 scale3D = props.GetProp<StructProperty>("Scale3D") is StructProperty s ? Vector(s) : Vector3.One;
        return ScaleRotationTranslation(scale * scale3D, props.GetProp<StructProperty>("Rotation"), Location(props, "Translation"));
    }

    public static Matrix4x4 WithoutScale(Matrix4x4 m)
    {
        Vector3 x = Vector3.Normalize(new Vector3(m.M11, m.M12, m.M13));
        Vector3 y = Vector3.Normalize(new Vector3(m.M21, m.M22, m.M23));
        Vector3 z = Vector3.Normalize(new Vector3(m.M31, m.M32, m.M33));
        return new Matrix4x4(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, m.M41, m.M42, m.M43, 1);
    }

    // Unreal world matrix -> glTF node matrix. Mesh vertices are converted by the Y/Z swap P
    // (and cm -> m), so a world matrix W becomes P·W·P, with its translation scaled to meters.
    public static Matrix4x4 ToGltf(Matrix4x4 w)
    {
        Matrix4x4 p = new Matrix4x4(1, 0, 0, 0, 0, 0, 1, 0, 0, 1, 0, 0, 0, 0, 0, 1);
        Matrix4x4 g = p * w * p;
        g.M41 *= UnrealSpace.UnitsToMeters;
        g.M42 *= UnrealSpace.UnitsToMeters;
        g.M43 *= UnrealSpace.UnitsToMeters;
        return g;
    }

    // Unreal's FRotationMatrix, with scale applied per axis row and the translation last.
    private static Matrix4x4 ScaleRotationTranslation(Vector3 scale, StructProperty rotator, Vector3 translation)
    {
        const float ToRadians = MathF.PI / 32768f;
        float pitch = (rotator?.GetProp<IntProperty>("Pitch")?.Value ?? 0) * ToRadians;
        float yaw = (rotator?.GetProp<IntProperty>("Yaw")?.Value ?? 0) * ToRadians;
        float roll = (rotator?.GetProp<IntProperty>("Roll")?.Value ?? 0) * ToRadians;
        float sp = MathF.Sin(pitch), cp = MathF.Cos(pitch);
        float sy = MathF.Sin(yaw), cy = MathF.Cos(yaw);
        float sr = MathF.Sin(roll), cr = MathF.Cos(roll);

        Matrix4x4 m = new Matrix4x4(
            cp * cy, cp * sy, sp, 0,
            sr * sp * cy - cr * sy, sr * sp * sy + cr * cy, -sr * cp, 0,
            -(cr * sp * cy + sr * sy), cy * sr - cr * sp * sy, cr * cp, 0,
            0, 0, 0, 1);
        m = Matrix4x4.CreateScale(scale) * m;
        m.Translation = translation;
        return m;
    }

    private static Vector3 Location(PropertyCollection props, string name) =>
        props.GetProp<StructProperty>(name) is StructProperty s ? Vector(s) : Vector3.Zero;

    public static Vector3 Vector(StructProperty v) => new Vector3(
        v.GetProp<FloatProperty>("X")?.Value ?? 0f,
        v.GetProp<FloatProperty>("Y")?.Value ?? 0f,
        v.GetProp<FloatProperty>("Z")?.Value ?? 0f);

    // A Matrix struct (XPlane..WPlane rows).
    public static Matrix4x4 Matrix(StructProperty m)
    {
        if (m == null)
            return Matrix4x4.Identity;
        Vector4 Row(string name) => m.GetProp<StructProperty>(name) is StructProperty r
            ? new Vector4(r.GetProp<FloatProperty>("X")?.Value ?? 0f, r.GetProp<FloatProperty>("Y")?.Value ?? 0f,
                r.GetProp<FloatProperty>("Z")?.Value ?? 0f, r.GetProp<FloatProperty>("W")?.Value ?? 0f)
            : Vector4.Zero;
        Vector4 x = Row("XPlane"), y = Row("YPlane"), z = Row("ZPlane"), w = Row("WPlane");
        return new Matrix4x4(x.X, x.Y, x.Z, x.W, y.X, y.Y, y.Z, y.W, z.X, z.Y, z.Z, z.W, w.X, w.Y, w.Z, w.W);
    }

    // An FColor (sRGB bytes; unset means white) as a linear color.
    public static Vector3 SrgbColor(StructProperty c)
    {
        static float Linear(int b) => MathF.Pow(b / 255f, 2.2f);
        if (c == null)
            return Vector3.One;
        return new Vector3(
            Linear(c.GetProp<ByteProperty>("R")?.Value ?? 255),
            Linear(c.GetProp<ByteProperty>("G")?.Value ?? 255),
            Linear(c.GetProp<ByteProperty>("B")?.Value ?? 255));
    }
}
