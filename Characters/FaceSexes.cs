using System.Numerics;
using System.Text;
using System.Text.Json;
using LegendaryExplorerCore.Packages;

namespace LexExport;

// A species' other-sex base heads (plan: alien-face-sliders.md, chunk 3), listed in its faces
// entry's "sexes": LE3's female turian is Nyreen's head, a plain mesh with no BioMorphFace, so
// she gets the male sliders and the male skin through two maps onto the canonical (male) head.
//
//   - Shape: her vertices on the canonical head's surface, as one more variant of the faces file,
//     so a slider moves her the way it moves LE3's remapped heads. She's aligned first by her
//     face bones: her vertices skinned with each bone moved from her rest to the canonical one
//     (the two skeletons' face bones differ by translations only, no rotation, and her other
//     bones sit where the male's do), then each mapped to the nearest canonical point with
//     skinning and facing weighed in (Nearest).
//   - Skin: the UV map, per texel of her texture layout, the canonical surface point it shows,
//     as UVs in each male texture layout (LE1's and LE2's, LE3's re-unwrapped one), so any male
//     head's skin shader can draw on her: the game samples his textures through it.
//
// The UV map file (little-endian; strings a u16 byte count and UTF-8):
//   "MEZU", u32 version (1), string species, string her base head key
//   u32 width W, u32 height H, u32 layout count L, u32 base head count N
//   N x (string base head key, u16 layout)      which layout each male base head's UVs are
//   H x W x L x (u16 u, u16 v)                  value / 65535; row 0 is v = 0, texel centers;
//                                               texels outside her layout take the nearest
//                                               covered texel's, so filtering never reads junk
//   H x W x u8                                  1 where her layout covers the texel
//
// Both are her own geometry against the male's, computed on each player's machine like every
// faces file; nothing of it ships.
public static partial class FacesCommand
{
    private const string UvMagic = "MEZU";
    private const uint UvVersion = 1;
    private const int DefaultUvSize = 1024;

    private sealed class SexBase
    {
        public string Sex;
        public string Head;
        public BaseMesh Mesh;
        // Her mesh with its face bones moved onto the canonical head's (AlignByBones).
        public BaseMesh Aligned;
        // The UV map's file name, beside the faces file (null: none).
        public string UvMap;
        public int UvSize;
    }

    // The entry's "sexes": [{ "sex", "head", "package", "mesh", "uv_map"?, "uv_size"? }].
    private static List<SexBase> ReadSexes(JsonElement entry)
    {
        List<SexBase> result = new List<SexBase>();
        if (!entry.TryGetProperty("sexes", out JsonElement sexes))
            return result;
        foreach (JsonElement sex in sexes.EnumerateArray())
        {
            string package = sex.GetProperty("package").GetString();
            string path = Program.ResolvePackage(package);
            if (!File.Exists(path))
                throw new FileNotFoundException($"{Path.GetFileName(path)} is missing from the install.");
            using IMEPackage pcc = MEPackageHandler.OpenMEPackage(path);
            string meshPath = sex.GetProperty("mesh").GetString();
            ExportEntry export = pcc.FindExport(meshPath)
                ?? throw new InvalidDataException($"no {meshPath} in {Path.GetFileName(path)}");
            string game = package.Split('/', '\\')[0].ToUpperInvariant();
            result.Add(new SexBase
            {
                Sex = sex.GetProperty("sex").GetString(),
                Head = sex.GetProperty("head").GetString(),
                Mesh = ReadBase(pcc, export, $"{game}:{export.InstancedFullPath}"),
                UvMap = sex.TryGetProperty("uv_map", out JsonElement uvMap) ? uvMap.GetString() : null,
                UvSize = sex.TryGetProperty("uv_size", out JsonElement uvSize) ? uvSize.GetInt32() : DefaultUvSize,
            });
        }
        return result;
    }

    // Her variant: her own vertices on the canonical surface, found from her aligned shape.
    private static Variant CorrespondSex(SexBase sex, BaseMesh canonical)
    {
        sex.Aligned = AlignByBones(sex.Mesh, canonical);
        bool paired = sex.Mesh.SectionTriangles.Length == canonical.SectionTriangles.Length;
        Variant variant = new Variant { Mesh = sex.Mesh, ToCanonical = MapOnto(sex.Aligned, canonical, paired) };
        Report($"  {sex.Sex} {sex.Mesh.Key}: own (aligned) -> canonical", variant.ToCanonical);
        return variant;
    }

    // The smooth field's spread around each moving bone, and the distance from them where it has
    // faded to half (UE units).
    private const float FieldSpread = 3f;
    private const float FieldReach = 6f;

    // Her vertices with each of her bones moved to the canonical head's bone of the same name
    // (bones it lacks stay; only translations: the face bones' rotations match). A vertex
    // skinned to moving bones follows them; one on the Head (most of the face plates) follows a
    // smooth field of the nearby bones' moves instead, so her face plates move with her lips and
    // jaw: skinned alone, they stayed put while her mouth moved 4.5 cm forward, and her cheeks
    // ended up inside the male's mouth and took its gums' texture.
    private static BaseMesh AlignByBones(BaseMesh mesh, BaseMesh canonical)
    {
        Vector3[] own = WorldPositions(mesh, mesh.BoneLocal);
        Vector3[] theirs = WorldPositions(canonical, canonical.BoneLocal);
        Dictionary<string, int> index = BoneIndex(canonical);
        Vector3[] shift = new Vector3[own.Length];
        for (int b = 0; b < own.Length; b++)
        {
            if (index.TryGetValue(mesh.BoneNames[b], out int c))
                shift[b] = theirs[c] - own[b];
        }
        // The bones that move, as the smooth field's sources.
        int[] sources = Enumerable.Range(0, shift.Length).Where(b => shift[b].Length() > BoneMoveTolerance).ToArray();
        float anchor = MathF.Exp(-FieldReach * FieldReach / (2f * FieldSpread * FieldSpread));
        Vector3[] positions = new Vector3[mesh.Positions.Length];
        for (int v = 0; v < positions.Length; v++)
        {
            Vector3 p = mesh.Positions[v];
            Vector3 skinned = Vector3.Zero;
            float onMoved = 0f;
            foreach ((int bone, float weight) in mesh.Influences[v])
            {
                skinned += shift[bone] * weight;
                if (shift[bone].Length() > BoneMoveTolerance)
                    onMoved += weight;
            }
            // The field: the moving bones' moves blended by nearness, fading to none past
            // FieldReach from them all (the anchor's weight).
            Vector3 field = Vector3.Zero;
            float total = anchor;
            foreach (int b in sources)
            {
                float d = Vector3.Distance(p, own[b]);
                float g = MathF.Exp(-d * d / (2f * FieldSpread * FieldSpread));
                field += shift[b] * g;
                total += g;
            }
            field /= total;
            positions[v] = p + skinned * onMoved + field * (1f - onMoved);
        }
        int largest = Enumerable.Range(0, shift.Length).MaxBy(b => shift[b].Length());
        Console.WriteLine($"  {mesh.Key}: aligned by its bones, the largest move {shift[largest].Length():0.##} cm ({mesh.BoneNames[largest]}).");
        return new BaseMesh
        {
            Key = mesh.Key,
            Positions = positions,
            Normals = mesh.Normals,
            Uvs = mesh.Uvs,
            SectionTriangles = mesh.SectionTriangles,
            SectionOf = mesh.SectionOf,
            BoneNames = mesh.BoneNames,
            BoneLocal = mesh.BoneLocal,
            BoneRotation = mesh.BoneRotation,
            BoneParent = mesh.BoneParent,
            Influences = mesh.Influences,
        };
    }

    // ---------------------------------------------------------------
    // UV MAP
    // ---------------------------------------------------------------

    private static void WriteUvMap(string species, SexBase sex, BaseMesh canonical, List<Variant> variants, string outPath)
    {
        // The male texture layouts: the canonical head's, and each other base head that's the
        // canonical's vertices with other UVs (LE3's turian). A base head that's another mesh
        // (LE3's asari) has none: its UVs blended through a map would cross its seams.
        List<Vector2[]> layouts = new List<Vector2[]> { canonical.Uvs };
        List<(string Key, int Layout)> keys = new List<(string, int)> { (canonical.Key, 0) };
        foreach (Variant variant in variants)
        {
            if (variant.Mesh == canonical || variant.Mesh == sex.Mesh)
                continue;
            if (variant.FromCanonical == null)
            {
                if (variant.ToCanonical == null)
                    keys.Add((variant.Mesh.Key, 0));
                continue;
            }
            if (variant.FromCanonical.Any(p => p.Distance >= TwinTolerance))
            {
                Console.WriteLine($"  {variant.Mesh.Key}: another mesh, no layout in the UV map.");
                continue;
            }
            keys.Add((variant.Mesh.Key, layouts.Count));
            layouts.Add(variant.FromCanonical.Select(p => p.Of(variant.Mesh.Uvs)).ToArray());
        }
        foreach (Vector2[] layout in layouts)
        {
            if (layout.Any(uv => uv.X < 0f || uv.X > 1f || uv.Y < 0f || uv.Y > 1f))
                throw new InvalidDataException($"{species}: a male texture layout reaches outside 0-1, which the UV map's u16s can't hold");
        }

        int size = sex.UvSize;
        (int[] owner, Vector3[] bary) = RasterizeUvs(sex.Mesh, size);
        int covered = owner.Count(t => t >= 0);

        // Each section's triangles with their bounds, for the nearest-point search.
        bool paired = sex.Mesh.SectionTriangles.Length == canonical.SectionTriangles.Length;
        int[] all = canonical.SectionTriangles.SelectMany(t => t).ToArray();
        (int[] Triangles, (Vector3[] Center, float[] Radius) Bounds)[] searches = canonical.SectionTriangles
            .Select(t => (t, TriangleBounds(canonical, t))).ToArray();
        (int[] Triangles, (Vector3[] Center, float[] Radius) Bounds) everything = (all, TriangleBounds(canonical, all));
        int[] her = sex.Mesh.SectionTriangles.SelectMany(t => t).ToArray();
        int[] sectionOfTriangle = sex.Mesh.SectionTriangles.SelectMany((t, s) => Enumerable.Repeat(s, t.Length / 3)).ToArray();

        // Per covered texel, its point on her aligned surface and the canonical point nearest it.
        float[] uvs = new float[size * size * layouts.Count * 2];
        float[] distance = new float[size * size];
        Parallel.For(0, size * size, ParallelLimits.Options, texel =>
        {
            int t = owner[texel];
            if (t < 0)
                return;
            int a = her[t * 3], b = her[t * 3 + 1], c = her[t * 3 + 2];
            Vector3 w = bary[texel];
            Vector3 p = sex.Aligned.Positions[a] * w.X + sex.Aligned.Positions[b] * w.Y + sex.Aligned.Positions[c] * w.Z;
            Vector3 normal = MeshCommand.SafeNormalize(sex.Mesh.Normals[a] * w.X + sex.Mesh.Normals[b] * w.Y + sex.Mesh.Normals[c] * w.Z);
            Dictionary<string, float> weights = Weights(sex.Mesh, [(a, w.X), (b, w.Y), (c, w.Z)]);
            int section = sectionOfTriangle[t];
            (int[] Triangles, (Vector3[] Center, float[] Radius) Bounds) search = paired ? searches[section] : everything;
            SurfacePoint point = Nearest(p, normal, weights, canonical, search.Triangles, search.Bounds);
            distance[texel] = point.Distance;
            for (int l = 0; l < layouts.Count; l++)
            {
                Vector2 uv = point.Of(layouts[l]);
                uvs[(texel * layouts.Count + l) * 2] = uv.X;
                uvs[(texel * layouts.Count + l) * 2 + 1] = uv.Y;
            }
        });
        float[] sorted = distance.Where((_, i) => owner[i] >= 0).OrderBy(d => d).ToArray();
        Console.WriteLine($"  {sex.Sex} UV map: {covered} of {size * size} texels hers, to the canonical surface (aligned): "
            + $"median {sorted[sorted.Length / 2]:0.##} cm, 99% {sorted[(int)(sorted.Length * 0.99)]:0.##}, worst {sorted[^1]:0.##}.");

        int[] source = NearestCovered(owner, size);
        OutputFiles.Write(outPath, temporary =>
        {
            using FileStream stream = File.Create(temporary);
            using BinaryWriter writer = new BinaryWriter(stream);
            writer.Write(Encoding.ASCII.GetBytes(UvMagic));
            writer.Write(UvVersion);
            WriteString(writer, species);
            WriteString(writer, sex.Mesh.Key);
            writer.Write((uint)size);
            writer.Write((uint)size);
            writer.Write((uint)layouts.Count);
            writer.Write((uint)keys.Count);
            foreach ((string key, int layout) in keys)
            {
                WriteString(writer, key);
                writer.Write((ushort)layout);
            }
            for (int texel = 0; texel < size * size; texel++)
            {
                int from = source[texel];
                for (int k = 0; k < layouts.Count * 2; k++)
                    writer.Write((ushort)MathF.Round(Math.Clamp(uvs[from * layouts.Count * 2 + k], 0f, 1f) * 65535f));
            }
            for (int texel = 0; texel < size * size; texel++)
                writer.Write((byte)(owner[texel] >= 0 ? 1 : 0));
        });
        Console.WriteLine($"  {sex.Sex} UV map: {layouts.Count} layout(s), {new FileInfo(outPath).Length / 1024} KB -> {outPath}");
    }

    // Each texel center of a size x size map in the mesh's UV layout: the triangle covering it
    // (an index into its sections' triangles, in order; -1 for none) and its weights there.
    private static (int[] Owner, Vector3[] Bary) RasterizeUvs(BaseMesh mesh, int size)
    {
        int[] owner = Enumerable.Repeat(-1, size * size).ToArray();
        Vector3[] bary = new Vector3[size * size];
        int[] triangles = mesh.SectionTriangles.SelectMany(t => t).ToArray();
        int outside = 0;
        for (int t = 0; t < triangles.Length / 3; t++)
        {
            Vector2 a = mesh.Uvs[triangles[t * 3]] * size, b = mesh.Uvs[triangles[t * 3 + 1]] * size, c = mesh.Uvs[triangles[t * 3 + 2]] * size;
            float area = Cross(b - a, c - a);
            if (MathF.Abs(area) < 1e-9f)
                continue;
            int x0 = Math.Max(0, (int)MathF.Floor(MathF.Min(a.X, MathF.Min(b.X, c.X))));
            int x1 = Math.Min(size - 1, (int)MathF.Ceiling(MathF.Max(a.X, MathF.Max(b.X, c.X))));
            int y0 = Math.Max(0, (int)MathF.Floor(MathF.Min(a.Y, MathF.Min(b.Y, c.Y))));
            int y1 = Math.Min(size - 1, (int)MathF.Ceiling(MathF.Max(a.Y, MathF.Max(b.Y, c.Y))));
            if (MathF.Min(a.X, MathF.Min(b.X, c.X)) < 0f || MathF.Max(a.X, MathF.Max(b.X, c.X)) > size
                || MathF.Min(a.Y, MathF.Min(b.Y, c.Y)) < 0f || MathF.Max(a.Y, MathF.Max(b.Y, c.Y)) > size)
                outside++;
            for (int y = y0; y <= y1; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    Vector2 p = new Vector2(x + 0.5f, y + 0.5f);
                    float wa = Cross(b - p, c - p) / area, wb = Cross(c - p, a - p) / area, wc = 1f - wa - wb;
                    // A hair of slack so texels on a shared edge aren't lost between triangles.
                    if (wa < -1e-4f || wb < -1e-4f || wc < -1e-4f || owner[y * size + x] >= 0)
                        continue;
                    owner[y * size + x] = t;
                    bary[y * size + x] = new Vector3(wa, wb, wc);
                }
            }
        }
        if (outside > 0)
            Console.WriteLine($"  {mesh.Key}: {outside} triangles reach outside the 0-1 UV square (their outer part is left out).");
        return (owner, bary);
    }

    private static float Cross(Vector2 u, Vector2 v) => u.X * v.Y - u.Y * v.X;

    // Each texel's nearest covered texel (itself when covered), by a breadth-first fill outward.
    private static int[] NearestCovered(int[] owner, int size)
    {
        int[] source = Enumerable.Repeat(-1, owner.Length).ToArray();
        Queue<int> queue = new Queue<int>();
        for (int texel = 0; texel < owner.Length; texel++)
        {
            if (owner[texel] >= 0)
            {
                source[texel] = texel;
                queue.Enqueue(texel);
            }
        }
        while (queue.Count > 0)
        {
            int texel = queue.Dequeue();
            int x = texel % size, y = texel / size;
            foreach ((int dx, int dy) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
            {
                int nx = x + dx, ny = y + dy;
                if (nx < 0 || ny < 0 || nx >= size || ny >= size || source[ny * size + nx] >= 0)
                    continue;
                source[ny * size + nx] = source[texel];
                queue.Enqueue(ny * size + nx);
            }
        }
        return source;
    }

    // Each triangle's center and the radius reaching its farthest corner, in the triangles' order.
    private static (Vector3[] Center, float[] Radius) TriangleBounds(BaseMesh mesh, int[] triangles)
    {
        Vector3[] center = new Vector3[triangles.Length / 3];
        float[] radius = new float[triangles.Length / 3];
        for (int t = 0; t < center.Length; t++)
        {
            Vector3 a = mesh.Positions[triangles[t * 3]], b = mesh.Positions[triangles[t * 3 + 1]], c = mesh.Positions[triangles[t * 3 + 2]];
            center[t] = (a + b + c) / 3f;
            radius[t] = MathF.Max(Vector3.Distance(center[t], a), MathF.Max(Vector3.Distance(center[t], b), Vector3.Distance(center[t], c)));
        }
        return (center, radius);
    }
}
