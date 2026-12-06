using System.Collections.Concurrent;
using System.Numerics;
using System.Text;
using System.Text.Json;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using BioMorphFaceBinary = LegendaryExplorerCore.Unreal.BinaryConverters.BioMorphFace;

namespace LexExport;

// The face sliders' data for one species (plan: alien-face-sliders.md, chunk 1): every curated
// head's shape as a difference from the species' canonical base head, in the canonical head's
// vertex order, so the sliders (combinations of heads) work on any head of the species.
//
// The canonical head is ME1's base head (*_HED_PROBase_MDL). LE1's and LE2's faces share its
// mesh (vertex count, order, and UVs). LE3 re-made three: its turian base was re-unwrapped, its
// krogan base lists the same vertices in another order, and its asari base has more vertices.
// A base head that isn't the canonical one gets a correspondence both ways, each vertex to the
// nearest point on the other mesh's surface (within the same section): canonical -> its own
// brings its faces into canonical order, its own -> canonical (stored) lets the game move one
// of its heads by a slider.
//
// A face is what the game draws (MorphFace): its own vertices skinned to its base head's bind
// pose, with the face bones posed at their final positions. Stored relative to the canonical
// head as what it draws: the vertex change is the drawn change (posed - own base, carried onto
// the canonical head), and the bone change is final - own base bone. A game that moves bones
// by a bone change takes their skinning's share back out of the vertices, so a blend of faces
// draws as the blend of their drawn changes (version 1 stored the vertices less the bones'
// share, which a region mask can't cut cleanly: LE3's asari move their brow bones 7 cm and
// their brow vertices back by as much). Normals stay the base head's (a BioMorphFace moves
// positions only), so none are stored.
//
// The file (little-endian, glTF space: meters, Y up; strings a u16 byte count and UTF-8):
//   "MEZF", u32 version (2), string species
//   u32 vertex count V, u32 bone count B, u32 variant count K, u32 head count H,
//   u32 skin bone count J, u32 section count S
//   B x (string bone, float3 canonical local position)        bones some face moves
//   J x string bone                                            bones the canonical skin weighs
//   V x float3                                                 canonical base positions
//   V x (4 x u8 skin bone, 4 x u8 weight / 255)                canonical skinning
//   S x (u32 triangle count T, T x 3 x u32 vertex)             canonical triangles per section
//   K x (string base head, u32 vertex count N,                 base heads; variant 0 is the
//        N x (3 x u32 canonical vertex, 3 x f32 weight))       canonical one (N = 0: the same
//                                                              mesh as the canonical head)
//   H x (string head id, u16 variant, V x float3 drawn change, B x float3 bone change)
//
//   faces <parts.json> <species> <out.bin> [--check <parts folder>]
//     --check rebuilds each head from the file, in its own vertex order, and compares it with
//     its exported .glb (<parts folder>/heads/<species>/<id>.glb).
public static partial class FacesCommand
{
    private const string Magic = "MEZF";
    private const uint FileVersion = 2;

    // UE units (centimeters): base heads this close everywhere are the same mesh.
    private const float SameMeshTolerance = 0.01f;
    // A bone counts as moved by some face beyond this (UE units).
    private const float BoneMoveTolerance = 0.001f;

    // A base head's LOD 0, copied out of its package (UE space).
    private sealed class BaseMesh
    {
        public string Key;
        public Vector3[] Positions;
        public Vector3[] Normals;
        public Vector2[] Uvs;
        // Triangles per section, as vertex index triples.
        public int[][] SectionTriangles;
        // Each vertex's section (the first that draws it; -1 for none).
        public int[] SectionOf;
        public string[] BoneNames;
        public Vector3[] BoneLocal;
        public Quaternion[] BoneRotation;
        public int[] BoneParent;
        // Per vertex, up to four (mesh bone, weight).
        public (int Bone, float Weight)[][] Influences;
    }

    private sealed class Face
    {
        public string Id;
        public BaseMesh Base;
        public Vector3[] Raw;
        public Dictionary<string, Vector3> Final;
    }

    // One point on a mesh's surface: three vertices and their weights.
    private readonly struct SurfacePoint(int a, int b, int c, float wa, float wb, float wc, float distance)
    {
        public readonly int A = a, B = b, C = c;
        public readonly float Wa = wa, Wb = wb, Wc = wc;
        public readonly float Distance = distance;

        public Vector3 Of(Vector3[] values) => values[A] * Wa + values[B] * Wb + values[C] * Wc;

        public Vector2 Of(Vector2[] values) => values[A] * Wa + values[B] * Wb + values[C] * Wc;
    }

    private sealed class Variant
    {
        public BaseMesh Mesh;
        // Null for the canonical head and any base head that's the same mesh.
        public SurfacePoint[] ToCanonical;
        public SurfacePoint[] FromCanonical;
    }

    public static int Run(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("faces <parts.json> <species> <out.bin> [--check <parts folder>]");
            return 1;
        }
        string checkFolder = null;
        for (int i = 3; i < args.Length; i++)
        {
            if (args[i] == "--check" && i + 1 < args.Length)
                checkFolder = args[++i];
        }
        using JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(args[0]));
        string id = $"faces_{args[1]}";
        JsonElement entry = manifest.RootElement.GetProperty("parts").EnumerateArray()
            .FirstOrDefault(p => p.GetProperty("id").GetString() == id);
        if (entry.ValueKind != JsonValueKind.Object)
        {
            Console.Error.WriteLine($"{Path.GetFileName(args[0])} has no {id} entry (run Scripts/make_parts.py).");
            return 1;
        }
        Write(entry, args[2], checkFolder);
        return 0;
    }

    // A parts.json faces entry: { "species", "out", "heads": [{ "id", "package", "face" }] }.
    public static void Export(JsonElement entry, string outDir) =>
        Write(entry, Path.Combine(outDir, entry.GetProperty("out").GetString()), null);

    private static void Write(JsonElement entry, string outPath, string checkFolder)
    {
        string species = entry.GetProperty("species").GetString();
        (string Id, string Package, string Face)[] heads = entry.GetProperty("heads").EnumerateArray()
            .Select(h => (h.GetProperty("id").GetString(), h.GetProperty("package").GetString(), h.GetProperty("face").GetString()))
            .ToArray();
        Face[] faces = ReadFaces(heads);

        // The canonical head: the first LE1 face's base head.
        BaseMesh canonical = (faces.FirstOrDefault(f => f.Key().StartsWith("ME1:", StringComparison.Ordinal)) ?? faces[0]).Base;
        List<Variant> variants = new List<Variant> { new Variant { Mesh = canonical } };
        foreach (BaseMesh mesh in faces.Select(f => f.Base).Distinct())
        {
            if (mesh == canonical)
                continue;
            variants.Add(Correspond(canonical, mesh));
        }
        Console.WriteLine($"{species}: {faces.Length} faces, canonical {canonical.Key} ({canonical.Positions.Length} vertices), "
            + $"{variants.Count - 1} other base head(s).");

        // The other sex's base heads (FaceSexes.cs): each one more variant, aligned by its face
        // bones and mapped onto the canonical surface.
        List<SexBase> sexes = ReadSexes(entry);
        foreach (SexBase sex in sexes)
            variants.Add(CorrespondSex(sex, canonical));

        // The bones some face moves, in the canonical skeleton's order.
        Dictionary<string, int> canonicalBone = BoneIndex(canonical);
        Vector3[][] boneChanges = faces.Select(f => BoneChange(f, canonical)).ToArray();
        int[] moved = Enumerable.Range(0, canonical.BoneNames.Length)
            .Where(b => boneChanges.Any(c => c[b].Length() > BoneMoveTolerance))
            .ToArray();

        // Each face's drawn change in canonical order: its change from its own base head, as
        // drawn (bones posed), carried onto the canonical head.
        Vector3[][] vertexChanges = new Vector3[faces.Length][];
        Parallel.For(0, faces.Length, ParallelLimits.Options, f =>
        {
            Face face = faces[f];
            Variant variant = variants.First(v => v.Mesh == face.Base);
            Vector3[] posed = Posed(face.Base, face.Raw, BoneLocals(face.Base, face.Final));
            Vector3[] moved = posed.Select((p, v) => p - face.Base.Positions[v]).ToArray();
            vertexChanges[f] = variant.FromCanonical == null ? moved : variant.FromCanonical.Select(p => p.Of(moved)).ToArray();
        });

        // The bones the canonical skin weighs, in skeleton order.
        int[] skinBones = Enumerable.Range(0, canonical.BoneNames.Length)
            .Where(b => canonical.Influences.Any(i => i.Any(x => x.Bone == b)))
            .ToArray();
        if (skinBones.Length > 255)
            throw new InvalidDataException($"{species}: {skinBones.Length} skin bones (at most 255 fit a byte)");
        Dictionary<int, int> skinIndex = skinBones.Select((b, i) => (b, i)).ToDictionary(x => x.b, x => x.i);

        OutputFiles.Write(outPath, temporary =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(temporary))!);
            using FileStream stream = File.Create(temporary);
            using BinaryWriter writer = new BinaryWriter(stream);
            writer.Write(Encoding.ASCII.GetBytes(Magic));
            writer.Write(FileVersion);
            WriteString(writer, species);
            writer.Write((uint)canonical.Positions.Length);
            writer.Write((uint)moved.Length);
            writer.Write((uint)variants.Count);
            writer.Write((uint)faces.Length);
            writer.Write((uint)skinBones.Length);
            writer.Write((uint)canonical.SectionTriangles.Length);
            foreach (int b in moved)
            {
                WriteString(writer, canonical.BoneNames[b]);
                WriteVector(writer, UnrealSpace.Position(canonical.BoneLocal[b]));
            }
            foreach (int b in skinBones)
                WriteString(writer, canonical.BoneNames[b]);
            foreach (Vector3 at in canonical.Positions)
                WriteVector(writer, UnrealSpace.Position(at));
            foreach ((int Bone, float Weight)[] influences in canonical.Influences)
            {
                // Four slots, unused ones bone 0 with weight 0 (weights were bytes in the game).
                for (int k = 0; k < 4; k++)
                    writer.Write((byte)(k < influences.Length ? skinIndex[influences[k].Bone] : 0));
                for (int k = 0; k < 4; k++)
                    writer.Write((byte)(k < influences.Length ? (int)MathF.Round(influences[k].Weight * 255f) : 0));
            }
            foreach (int[] triangles in canonical.SectionTriangles)
            {
                writer.Write((uint)(triangles.Length / 3));
                foreach (int vertex in triangles)
                    writer.Write((uint)vertex);
            }
            foreach (Variant variant in variants)
            {
                WriteString(writer, variant.Mesh.Key);
                SurfacePoint[] map = variant.ToCanonical ?? [];
                writer.Write((uint)map.Length);
                foreach (SurfacePoint point in map)
                {
                    writer.Write((uint)point.A);
                    writer.Write((uint)point.B);
                    writer.Write((uint)point.C);
                    writer.Write(point.Wa);
                    writer.Write(point.Wb);
                    writer.Write(point.Wc);
                }
            }
            for (int f = 0; f < faces.Length; f++)
            {
                WriteString(writer, faces[f].Id);
                writer.Write((ushort)variants.FindIndex(v => v.Mesh == faces[f].Base));
                foreach (Vector3 change in vertexChanges[f])
                    WriteVector(writer, UnrealSpace.Position(change));
                foreach (int b in moved)
                    WriteVector(writer, UnrealSpace.Position(boneChanges[f][b]));
            }
        });
        Console.WriteLine($"{species}: {moved.Length} face bones, {new FileInfo(outPath).Length / 1024} KB -> {outPath}");
        foreach (SexBase sex in sexes.Where(x => x.UvMap != null))
            WriteUvMap(species, sex, canonical, variants, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(outPath))!, sex.UvMap));
        // The male head fitted onto each (FaceSexFit.cs, FaceSexFile.cs).
        foreach (SexBase sex in sexes.Where(x => x.Fit != null))
            WriteSexFile(species, sex, canonical, FitSex(sex, canonical), Path.Combine(Path.GetDirectoryName(Path.GetFullPath(outPath))!, sex.Fit));

        if (checkFolder != null)
            Check(species, faces, variants, vertexChanges, checkFolder);
    }

    // ---------------------------------------------------------------
    // READING
    // ---------------------------------------------------------------

    private static string Key(this Face face) => face.Base.Key;

    // Every head's face, its base heads read once each (by game and path). Packages open one at
    // a time per thread and close once their faces are copied out.
    private static Face[] ReadFaces((string Id, string Package, string Face)[] heads)
    {
        ConcurrentDictionary<string, Lazy<BaseMesh>> bases = new ConcurrentDictionary<string, Lazy<BaseMesh>>(StringComparer.OrdinalIgnoreCase);
        Face[] faces = new Face[heads.Length];
        IGrouping<string, int>[] byPackage = Enumerable.Range(0, heads.Length).GroupBy(h => heads[h].Package, StringComparer.OrdinalIgnoreCase).ToArray();
        Parallel.ForEach(byPackage, ParallelLimits.Options, group =>
        {
            string path = Program.ResolvePackage(group.Key);
            if (!File.Exists(path))
                throw new FileNotFoundException($"{Path.GetFileName(path)} is missing from the install.");
            using IMEPackage pcc = MEPackageHandler.OpenMEPackage(path);
            string game = group.Key.Split('/', '\\')[0].ToUpperInvariant();
            foreach (int h in group)
                faces[h] = ReadFace(pcc, game, heads[h].Id, heads[h].Face, bases);
        });
        return faces;
    }

    private static Face ReadFace(IMEPackage pcc, string game, string id, string facePath, ConcurrentDictionary<string, Lazy<BaseMesh>> bases)
    {
        ExportEntry export = pcc.FindExport(facePath)
            ?? throw new InvalidDataException($"{id}: no {facePath} in {Path.GetFileName(pcc.FilePath)}");
        BioMorphFaceBinary binary = ObjectBinary.From<BioMorphFaceBinary>(export);
        PropertyCollection props = export.GetProperties();
        IEntry baseEntry = pcc.GetEntry(props.GetProp<ObjectProperty>("m_oBaseHead")?.Value ?? 0)
            ?? throw new InvalidDataException($"{id}: {facePath} names no base head");
        string key = $"{game}:{baseEntry.InstancedFullPath}";
        // Read from the first face's package that asks (Lazy: once, though threads race).
        BaseMesh mesh = bases.GetOrAdd(key, _ => new Lazy<BaseMesh>(() => ReadBase(pcc, baseEntry, key))).Value;

        Dictionary<string, Vector3> final = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);
        foreach (StructProperty bone in props.GetProp<ArrayProperty<StructProperty>>("m_aFinalSkeleton") ?? Enumerable.Empty<StructProperty>())
        {
            string name = bone.GetProp<NameProperty>("nName")?.Value.Instanced;
            StructProperty at = bone.GetProp<StructProperty>("vPos");
            if (!string.IsNullOrEmpty(name) && at != null)
                final[name] = CommonStructs.GetVector3(at);
        }
        Vector3[] raw = binary.LODs[0];
        if (raw.Length != mesh.Positions.Length)
            throw new InvalidDataException($"{id}: {raw.Length} morph vertices for a {mesh.Positions.Length}-vertex base head");
        return new Face { Id = id, Base = mesh, Raw = raw, Final = final };
    }

    // The base head an entry names: an export of the face's package, or (an import) of its own
    // package's file, else of LE2's and LE3's persistent area level (TextureCache.AreaExport).
    private static BaseMesh ReadBase(IMEPackage pcc, IEntry entry, string key)
    {
        ExportEntry export = entry as ExportEntry;
        if (export == null && entry is ImportEntry import)
        {
            string[] path = import.InstancedFullPath.Split('.', 2);
            IMEPackage file = path.Length == 2 ? EntryScope.OpenShared(Path.Combine(Path.GetDirectoryName(pcc.FilePath)!, path[0] + ".pcc")) : null;
            export = file?.FindExport(path[1]) ?? TextureCache.AreaExport(pcc, import);
        }
        if (export == null)
            throw new InvalidDataException($"base head {entry.InstancedFullPath} not found");

        SkeletalMesh mesh = ObjectBinary.From<SkeletalMesh>(export);
        StaticLODModel lod = mesh.LODModels[0];
        GPUSkinVertex[] verts = lod.VertexBufferGPUSkin.VertexData;
        uint[] indices = MeshCommand.ReadIndices(lod);
        BaseMesh result = new BaseMesh
        {
            Key = key,
            Positions = verts.Select(v => v.Position).ToArray(),
            Normals = verts.Select(v => MeshCommand.SafeNormalize(MeshCommand.Unpack(v.TangentZ))).ToArray(),
            Uvs = verts.Select(v => new Vector2(v.UV.X, v.UV.Y)).ToArray(),
            BoneNames = mesh.RefSkeleton.Select(b => b.Name.Instanced).ToArray(),
            BoneLocal = mesh.RefSkeleton.Select(b => b.Position).ToArray(),
            BoneRotation = mesh.RefSkeleton.Select(b => b.Orientation).ToArray(),
            BoneParent = mesh.RefSkeleton.Select(b => b.ParentIndex).ToArray(),
            Influences = new (int, float)[verts.Length][],
            SectionOf = Enumerable.Repeat(-1, verts.Length).ToArray(),
        };
        result.SectionTriangles = new int[lod.Sections.Length][];
        for (int s = 0; s < lod.Sections.Length; s++)
        {
            int count = MeshCommand.SectionTriangles(key, lod.Sections[s], indices.Length);
            int[] triangles = new int[count * 3];
            for (int i = 0; i < triangles.Length; i++)
            {
                triangles[i] = (int)indices[lod.Sections[s].BaseIndex + i];
                if (result.SectionOf[triangles[i]] < 0)
                    result.SectionOf[triangles[i]] = s;
            }
            result.SectionTriangles[s] = triangles;
        }
        foreach (SkelMeshChunk chunk in lod.Chunks)
        {
            int count = chunk.NumRigidVertices + chunk.NumSoftVertices;
            for (int v = (int)chunk.BaseVertexIndex; v < chunk.BaseVertexIndex + count; v++)
            {
                List<(int, float)> influences = new List<(int, float)>(4);
                for (int k = 0; k < 4; k++)
                {
                    if (verts[v].InfluenceWeights[k] > 0)
                        influences.Add((chunk.BoneMap[verts[v].InfluenceBones[k]], verts[v].InfluenceWeights[k] / 255f));
                }
                result.Influences[v] = influences.ToArray();
            }
        }
        for (int v = 0; v < verts.Length; v++)
            result.Influences[v] ??= [];
        Console.WriteLine($"  base {key}: {verts.Length} vertices, {lod.Sections.Length} sections "
            + $"({string.Join(", ", result.SectionTriangles.Select(t => t.Length / 3))} triangles), {result.BoneNames.Length} bones.");
        return result;
    }

    // ---------------------------------------------------------------
    // SKINNING
    // ---------------------------------------------------------------

    private static Dictionary<string, int> BoneIndex(BaseMesh mesh)
    {
        Dictionary<string, int> index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int b = 0; b < mesh.BoneNames.Length; b++)
            index.TryAdd(mesh.BoneNames[b], b);
        return index;
    }

    // The mesh's bone local positions with a face's final ones in place.
    private static Vector3[] BoneLocals(BaseMesh mesh, Dictionary<string, Vector3> final)
    {
        Vector3[] locals = (Vector3[])mesh.BoneLocal.Clone();
        for (int b = 0; b < locals.Length; b++)
        {
            if (final.TryGetValue(mesh.BoneNames[b], out Vector3 at))
                locals[b] = at;
        }
        return locals;
    }

    // A face's bone changes on the canonical skeleton: each bone's final position less its own
    // base head's (LE3's asari base puts the brows centimeters from LE1's, so the face's change
    // is what carries over, not where its bones end up).
    private static Vector3[] BoneChange(Face face, BaseMesh canonical)
    {
        Dictionary<string, int> own = BoneIndex(face.Base);
        Vector3[] change = new Vector3[canonical.BoneNames.Length];
        for (int b = 0; b < change.Length; b++)
        {
            string name = canonical.BoneNames[b];
            if (face.Final.TryGetValue(name, out Vector3 final) && own.TryGetValue(name, out int o))
                change[b] = final - face.Base.BoneLocal[o];
        }
        return change;
    }

    // Vertices skinned on the mesh's bind pose with its bones at these local positions (bone
    // offsets only translate, so each bone's change is a translation; MorphFace.ApplyBoneOffsets).
    private static Vector3[] Posed(BaseMesh mesh, Vector3[] vertices, Vector3[] boneLocals)
    {
        Vector3[] shift = BoneShift(mesh, boneLocals);
        return vertices.Select((v, i) => v + shift[i]).ToArray();
    }

    // Each vertex's move when the mesh's bones go from the bind pose to these local positions.
    private static Vector3[] BoneShift(BaseMesh mesh, Vector3[] boneLocals)
    {
        Vector3[] before = WorldPositions(mesh, mesh.BoneLocal);
        Vector3[] after = WorldPositions(mesh, boneLocals);
        Vector3[] result = new Vector3[mesh.Positions.Length];
        for (int v = 0; v < result.Length; v++)
        {
            Vector3 move = Vector3.Zero;
            foreach ((int bone, float weight) in mesh.Influences[v])
                move += (after[bone] - before[bone]) * weight;
            result[v] = move;
        }
        return result;
    }

    // Each bone's position in mesh space (row vectors: a child's local, then its parent's).
    private static Vector3[] WorldPositions(BaseMesh mesh, Vector3[] locals)
    {
        Matrix4x4[] world = new Matrix4x4[locals.Length];
        for (int i = 0; i < locals.Length; i++)
        {
            Matrix4x4 local = Matrix4x4.CreateFromQuaternion(mesh.BoneRotation[i]) * Matrix4x4.CreateTranslation(locals[i]);
            world[i] = i == 0 ? local : local * world[mesh.BoneParent[i]];
        }
        return world.Select(m => m.Translation).ToArray();
    }

    // ---------------------------------------------------------------
    // CORRESPONDENCE
    // ---------------------------------------------------------------

    // A base head against the canonical one: the same mesh (LE1 and LE2), or each vertex mapped
    // onto the other's surface both ways.
    private static Variant Correspond(BaseMesh canonical, BaseMesh mesh)
    {
        Variant variant = new Variant { Mesh = mesh };
        if (mesh.Positions.Length == canonical.Positions.Length)
        {
            float worst = 0f;
            float worstUv = 0f;
            for (int v = 0; v < mesh.Positions.Length; v++)
            {
                worst = Math.Max(worst, Vector3.Distance(mesh.Positions[v], canonical.Positions[v]));
                worstUv = Math.Max(worstUv, Vector2.Distance(mesh.Uvs[v], canonical.Uvs[v]));
            }
            Console.WriteLine($"  {mesh.Key} against the canonical head, vertex by vertex: worst {worst:0.####} cm, UV {worstUv:0.####}.");
            if (worst < SameMeshTolerance && worstUv < 1e-3f)
            {
                // The same mesh (LE2's copy of LE1's): no map, but it's kept as its own variant
                // so the file names it.
                return variant;
            }
        }
        bool paired = mesh.SectionTriangles.Length == canonical.SectionTriangles.Length;
        variant.FromCanonical = MapOnto(canonical, mesh, paired);
        variant.ToCanonical = MapOnto(mesh, canonical, paired);
        Report($"  {mesh.Key}: canonical -> own", variant.FromCanonical);
        Report($"  {mesh.Key}: own -> canonical", variant.ToCanonical);
        return variant;
    }

    private static void Report(string label, SurfacePoint[] map)
    {
        float[] d = map.Select(p => p.Distance).OrderBy(x => x).ToArray();
        Console.WriteLine($"{label}: mean {d.Average():0.####} cm, median {d[d.Length / 2]:0.####}, "
            + $"99% {d[(int)(d.Length * 0.99)]:0.####}, worst {d[^1]:0.####}.");
    }

    // What a point skinned unlike the vertex costs, per unit of weight not shared (UE units):
    // within this much farther, the point skinned like the vertex wins. LE3's asari remodeled
    // the mouth, so the nearest point to an upper lip's vertex (on Head) can be the lower lip
    // (on the jaw) 2-4 mm away; a lid's edge must likewise move with its own lid.
    private const float SkinPenalty = 0.5f;
    // What a point facing away from the vertex costs, per unit of (1 - cos) (UE units): the
    // asari crest's ridges touch, and a vertex on one must stay on its own.
    private const float FacingPenalty = 0.25f;
    // A point this near (UE units) is the vertex itself, in another mesh's order.
    private const float TwinTolerance = 0.006f;

    // Each of from's vertices as the point of onto's surface nearest it, skinning considered
    // (SkinPenalty), within the section of the same index when both heads have as many sections
    // (eyes stay on eyes), and facing considered (FacingPenalty).
    private static SurfacePoint[] MapOnto(BaseMesh from, BaseMesh onto, bool paired)
    {
        int[] all = onto.SectionTriangles.SelectMany(t => t).ToArray();
        SurfacePoint[] result = new SurfacePoint[from.Positions.Length];
        Parallel.For(0, result.Length, ParallelLimits.Options, v =>
        {
            int section = from.SectionOf[v];
            int[] triangles = paired && section >= 0 ? onto.SectionTriangles[section] : all;
            result[v] = Nearest(from, v, onto, triangles);
        });
        return result;
    }

    private static SurfacePoint Nearest(BaseMesh from, int vertex, BaseMesh onto, int[] triangles) =>
        Nearest(from.Positions[vertex], from.Normals[vertex], Weights(from, [(vertex, 1f)]), onto, triangles, null);

    // The point of onto's surface (these triangles) nearest p, for a point skinned by these bone
    // weights and facing along normal. bounds (each triangle's center and radius, in the
    // triangles' order) skip triangles too far to compete.
    private static SurfacePoint Nearest(Vector3 p, Vector3 normal, Dictionary<string, float> own, BaseMesh onto, int[] triangles,
        (Vector3[] Center, float[] Radius)? bounds)
    {
        List<SurfacePoint> candidates = new List<SurfacePoint>();
        float bestDistance = float.MaxValue;
        for (int t = 0; t < triangles.Length; t += 3)
        {
            if (bounds is { } reach && Vector3.Distance(p, reach.Center[t / 3]) - reach.Radius[t / 3] > bestDistance + SkinPenalty + 2f * FacingPenalty)
                continue;
            int a = triangles[t], b = triangles[t + 1], c = triangles[t + 2];
            (Vector3 at, float u, float w) = ClosestOnTriangle(p, onto.Positions[a], onto.Positions[b], onto.Positions[c]);
            float distance = Vector3.Distance(p, at);
            if (distance > bestDistance + SkinPenalty + 2f * FacingPenalty)
                continue;
            bestDistance = Math.Min(bestDistance, distance);
            candidates.Add(new SurfacePoint(a, b, c, 1f - u - w, u, w, distance));
        }
        candidates.RemoveAll(c => c.Distance > bestDistance + SkinPenalty + 2f * FacingPenalty);
        if (candidates.Count == 1)
            return candidates[0];

        float Shared(SurfacePoint c)
        {
            Dictionary<string, float> theirs = Weights(onto, [(c.A, c.Wa), (c.B, c.Wb), (c.C, c.Wc)]);
            return Math.Clamp(own.Sum(kv => Math.Min(kv.Value, theirs.GetValueOrDefault(kv.Key))), 0f, 1f);
        }
        float Facing(SurfacePoint c) => Vector3.Dot(normal, MeshCommand.SafeNormalize(c.Of(onto.Normals)));

        // The same vertex (LE3's krogan list LE1's in another order, 0.04 mm apart, some lips
        // reweighted and facing the other way): only points there compete.
        float Cost(SurfacePoint c) => c.Distance + SkinPenalty * (1f - Shared(c)) + FacingPenalty * (1f - Facing(c));
        List<SurfacePoint> twins = candidates.Where(c => c.Distance < TwinTolerance).ToList();
        return twins.Count > 0 ? twins.MinBy(Cost) : candidates.MinBy(Cost);
    }

    // Bone weights by name of a blend of vertices.
    private static Dictionary<string, float> Weights(BaseMesh mesh, (int Vertex, float Weight)[] blend)
    {
        Dictionary<string, float> weights = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        foreach ((int vertex, float weight) in blend)
        {
            foreach ((int bone, float influence) in mesh.Influences[vertex])
                weights[mesh.BoneNames[bone]] = weights.GetValueOrDefault(mesh.BoneNames[bone]) + influence * weight;
        }
        return weights;
    }

    // The point of triangle abc nearest p, with its weights on b and c (Ericson, Real-Time
    // Collision Detection, 5.1.5).
    private static (Vector3 At, float V, float W) ClosestOnTriangle(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
    {
        Vector3 ab = b - a, ac = c - a, ap = p - a;
        float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
        if (d1 <= 0f && d2 <= 0f)
            return (a, 0f, 0f);
        Vector3 bp = p - b;
        float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
        if (d3 >= 0f && d4 <= d3)
            return (b, 1f, 0f);
        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0f && d1 >= 0f && d3 <= 0f)
        {
            float v = d1 / (d1 - d3);
            return (a + ab * v, v, 0f);
        }
        Vector3 cp = p - c;
        float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
        if (d6 >= 0f && d5 <= d6)
            return (c, 0f, 1f);
        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0f && d2 >= 0f && d6 <= 0f)
        {
            float w = d2 / (d2 - d6);
            return (a + ac * w, 0f, w);
        }
        float va = d3 * d6 - d5 * d4;
        if (va <= 0f && d4 - d3 >= 0f && d5 - d6 >= 0f)
        {
            float w = (d4 - d3) / (d4 - d3 + (d5 - d6));
            return (b + (c - b) * w, 1f - w, w);
        }
        float denominator = 1f / (va + vb + vc);
        float vv = vb * denominator, ww = vc * denominator;
        return (a + ab * vv + ac * ww, vv, ww);
    }

    // ---------------------------------------------------------------
    // CHECK
    // ---------------------------------------------------------------

    // Rebuilds each head from what the file holds (canonical base + its changes, skinned on the
    // canonical bind pose, then into its own order through its base head's map) and compares it
    // with its .glb, vertex by vertex, through the vertex ids the .glb carries.
    private static void Check(string species, Face[] faces, List<Variant> variants,
        Vector3[][] vertexChanges, string partsFolder)
    {
        Dictionary<string, List<(string Id, float Mean, float Worst)>> byVariant = new Dictionary<string, List<(string, float, float)>>();
        int missing = 0;
        foreach ((Face face, int f) in faces.Select((x, i) => (x, i)))
        {
            string glb = Path.Combine(partsFolder, "heads", species, face.Id + ".glb");
            if (!File.Exists(glb))
            {
                missing++;
                continue;
            }
            Variant variant = variants.First(v => v.Mesh == face.Base);
            Vector3[] truth = Posed(face.Base, face.Raw, BoneLocals(face.Base, face.Final)).Select(UnrealSpace.Position).ToArray();

            // Rebuilt from the file's numbers: the drawn change in canonical order, carried into
            // the face's own and added to its own base head.
            Vector3[] rebuilt = vertexChanges[f];
            Vector3[] carried = variant.ToCanonical == null ? rebuilt : variant.ToCanonical.Select(p => p.Of(rebuilt)).ToArray();
            Vector3[] own = carried.Select((c, v) => face.Base.Positions[v] + c).ToArray();

            // Each .glb vertex's own index (MeshCommand --vertex-ids), checked against the
            // face's own posed vertex it was written from (glTF space, exact).
            SharpGLTF.Schema2.ModelRoot model = SharpGLTF.Schema2.ModelRoot.Load(glb);
            double sum = 0;
            float worst = 0f;
            int count = 0, unmatched = 0;
            foreach (SharpGLTF.Schema2.MeshPrimitive primitive in model.LogicalMeshes.SelectMany(m => m.Primitives))
            {
                IList<Vector3> positions = primitive.GetVertexAccessor("POSITION").AsVector3Array();
                IList<Vector2> ids = primitive.GetVertexAccessor("TEXCOORD_1")?.AsVector2Array();
                for (int g = 0; g < positions.Count; g++)
                {
                    int v = ids == null ? -1 : (int)ids[g].X + (int)ids[g].Y * 1024;
                    if (v < 0 || v >= truth.Length || Vector3.Distance(truth[v], positions[g]) > 2e-5f)
                    {
                        unmatched++;
                        continue;
                    }
                    float error = Vector3.Distance(UnrealSpace.Position(own[v]), positions[g]);
                    sum += error;
                    worst = Math.Max(worst, error);
                    count++;
                }
            }
            if (unmatched > 0)
                Console.WriteLine($"  {face.Id}: {unmatched} .glb vertices have no vertex id or one that isn't theirs.");
            if (!byVariant.TryGetValue(variant.Mesh.Key, out List<(string, float, float)> results))
                byVariant[variant.Mesh.Key] = results = new List<(string, float, float)>();
            results.Add((face.Id, (float)(sum / Math.Max(count, 1)), worst));
        }
        Console.WriteLine($"{species} check (rebuilt from the file against each .glb, mm):");
        foreach ((string key, List<(string Id, float Mean, float Worst)> results) in byVariant)
        {
            (string Id, float Mean, float Worst) worstHead = results.MaxBy(r => r.Worst);
            Console.WriteLine($"  {key}: {results.Count} heads, mean {results.Average(r => r.Mean) * 1000:0.###}, "
                + $"worst {worstHead.Worst * 1000:0.###} ({worstHead.Id})");
        }
        if (missing > 0)
            Console.WriteLine($"  {missing} heads have no .glb to compare.");
    }

    // ---------------------------------------------------------------
    // WRITING
    // ---------------------------------------------------------------

    private static void WriteString(BinaryWriter writer, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        writer.Write((ushort)bytes.Length);
        writer.Write(bytes);
    }

    private static void WriteVector(BinaryWriter writer, Vector3 at)
    {
        writer.Write(at.X);
        writer.Write(at.Y);
        writer.Write(at.Z);
    }
}
