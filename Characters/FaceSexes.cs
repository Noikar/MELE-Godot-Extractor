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
//                                               texels outside her skin's layout (her first
//                                               section; not the eyeballs) take the nearest
//                                               covered texel's, so filtering never reads junk
//   H x W x u8                                  1 where her skin's layout covers the texel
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
        // The fit's file name, beside the faces file (FaceSexFile.cs; null: none).
        public string Fit;
        // A UV point inside each mouth-interior island (gums, tongue, inner plates), his in the
        // canonical layout and hers in her own: her outer skin never takes his inside's texture.
        public Vector2[] InsideMale = [];
        public Vector2[] InsideFemale = [];
        // A UV point inside his eyelid island (canonical layout), and how close to her eyeball
        // (UE units) her skin must be to take it: his lid is black where it tucks against his
        // eyeball, which her wider, open socket shows (Nyreen's and Vetra's lids are skin with a
        // thin dark line at the eye).
        public Vector2[] LidMale = [];
        public float LidReach;
        // Her cheek spur: a UV point in each of her islands it's part of (her own layout), its
        // centerline root to tip (UE space) and reach (UE units), and a UV point in his crest horn
        // (canonical layout). Past its root no male plate is near it, so the nearest point was his
        // neck's soft skin; it takes his horn instead (SpurFrame).
        public Vector2[] SpurFemale = [];
        public Vector2[] SpurMale = [];
        public Vector3[] SpurCurve = [];
        public float SpurReach;
        // Her painted lid line's width per side (+Y, -Y), per 4 degrees from up around his fitted
        // eye's axis, measured on her own head texture (her albedo darker than 0.09 walking out
        // from her visible eye opening, smoothed over 24 degrees; floor_sheet.py, dump_floor.py)
        // and kept in the manifest in mm, UE units here (SocketFloor).
        public float[][] LidLine = [new float[90], new float[90]];
    }

    // The entry's "sexes": [{ "sex", "head", "package", "mesh", "uv_map"?, "uv_size"?, "fit"?,
    // "inside"?: { "male": [[u, v], ...], "female": [[u, v], ...] },
    // "lid"?: { "male": [[u, v], ...], "reach": <UE units> },
    // "spur"?: { "male": [[u, v], ...], "female": [[u, v], ...], "curve": [[x, y, z] glTF meters, ...],
    // "reach": <meters> }, "lid_line"?: [[mm x 90], [mm x 90]] }].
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
                Fit = sex.TryGetProperty("fit", out JsonElement fit) ? fit.GetString() : null,
                InsideMale = UvPoints(sex, "inside", "male"),
                InsideFemale = UvPoints(sex, "inside", "female"),
                LidMale = UvPoints(sex, "lid", "male"),
                LidReach = sex.TryGetProperty("lid", out JsonElement lid) && lid.TryGetProperty("reach", out JsonElement reach)
                    ? reach.GetSingle() : 0f,
                SpurFemale = UvPoints(sex, "spur", "female"),
                SpurMale = UvPoints(sex, "spur", "male"),
                // glTF meters to UE units: swap Y and Z, times 100.
                SpurCurve = sex.TryGetProperty("spur", out JsonElement spur) && spur.TryGetProperty("curve", out JsonElement curve)
                    ? curve.EnumerateArray().Select(c => new Vector3(c[0].GetSingle(), c[2].GetSingle(), c[1].GetSingle()) * 100f).ToArray()
                    : [],
                SpurReach = spur.ValueKind == JsonValueKind.Object && spur.TryGetProperty("reach", out JsonElement spurReach)
                    ? spurReach.GetSingle() * 100f : 0f,
                LidLine = sex.TryGetProperty("lid_line", out JsonElement lidLine)
                    ? lidLine.EnumerateArray().Select(w => w.EnumerateArray().Select(x => x.GetSingle() / 10f).ToArray()).ToArray()
                    : [new float[90], new float[90]],
            });
        }
        return result;
    }

    // A sex entry's UV points of a kind ("inside", "lid") and side ([] without them).
    private static Vector2[] UvPoints(JsonElement sex, string kind, string side)
    {
        if (!sex.TryGetProperty(kind, out JsonElement inside) || !inside.TryGetProperty(side, out JsonElement points))
            return [];
        return points.EnumerateArray()
            .Select(p => new Vector2(p[0].GetSingle(), p[1].GetSingle()))
            .ToArray();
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
        (List<Vector2[]> layouts, List<(string Key, int Layout)> keys) = MaleLayouts(species, sex, canonical, variants);

        // Only her skin, the first section: her eyeballs are the male's mesh with his UVs and take
        // his eye texture as it is (CharacterTint.bake_through). They share the skin's UV square,
        // so rasterized too they filled the gaps between her skin's islands with his eyeball,
        // which bled into the islands' edges through the mips.
        int size = sex.UvSize;
        int[] her = sex.Mesh.SectionTriangles[0];
        (int[] owner, Vector3[] bary) = RasterizeUvs(sex.Mesh, her, size);
        int covered = owner.Count(t => t >= 0);

        // His mouth's inside (gums, tongue, inner plates) only for hers: her lips and chin lie
        // nearest his gums once aligned, and took their pink and green.
        bool[] hisInside = InsideTriangles(canonical, sex.InsideMale, "his");
        bool[] herInside = InsideTriangles(sex.Mesh, sex.InsideFemale, "her");
        // His eyelid only right at her eyeball (LidReach).
        bool[] hisLid = InsideTriangles(canonical, sex.LidMale, "his lid");
        (Vector3 Center, float Radius)[] eyeballs = Eyeballs(sex.Mesh);
        Console.WriteLine($"  her eyeballs: {string.Join(", ", eyeballs.Select(e => $"radius {e.Radius:0.##} cm"))}; his lid within {sex.LidReach} cm of them.");
        int[] skin = canonical.SectionTriangles[0];
        int[] Keep(Func<int, bool> keep) => Enumerable.Range(0, skin.Length / 3).Where(keep)
            .SelectMany(t => new[] { skin[t * 3], skin[t * 3 + 1], skin[t * 3 + 2] }).ToArray();
        int[] outside = Keep(t => !hisInside[t]);
        int[] outsideNoLid = Keep(t => !hisInside[t] && !hisLid[t]);
        (int[] Triangles, (Vector3[] Center, float[] Radius) Bounds) anywhere = (skin, TriangleBounds(canonical, skin));
        (int[] Triangles, (Vector3[] Center, float[] Radius) Bounds) outer = (outside, TriangleBounds(canonical, outside));
        (int[] Triangles, (Vector3[] Center, float[] Radius) Bounds) outerNoLid = (outsideNoLid, TriangleBounds(canonical, outsideNoLid));

        // Her cheek spur past its root onto his crest horn (SexBase.SpurMale).
        SpurFrame spurFrame = SpurFrame.Build(sex, canonical, skin);
        int spurTexels = 0;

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
            // Her own (unaligned) point, measured against her own eyeballs.
            Vector3 own = sex.Mesh.Positions[a] * w.X + sex.Mesh.Positions[b] * w.Y + sex.Mesh.Positions[c] * w.Z;
            float toEye = eyeballs.Length == 0 ? 0f : eyeballs.Min(e => Vector3.Distance(own, e.Center) - e.Radius);
            (int[] Triangles, (Vector3[] Center, float[] Radius) Bounds) search =
                herInside[t] ? anywhere : toEye <= sex.LidReach ? outer : outerNoLid;
            SurfacePoint point;
            if (spurFrame != null && spurFrame.Carry(t, own, normal, out Vector3 onHorn, out Vector3 hornNormal))
            {
                // Skinning is left out: her spur and his horn hang off different bones.
                point = Nearest(onHorn, hornNormal, NoWeights, canonical, spurFrame.Horn, spurFrame.HornBounds);
                Interlocked.Increment(ref spurTexels);
            }
            else
                point = Nearest(p, normal, weights, canonical, search.Triangles, search.Bounds);
            distance[texel] = point.Distance;
            for (int l = 0; l < layouts.Count; l++)
            {
                Vector2 uv = point.Of(layouts[l]);
                uvs[(texel * layouts.Count + l) * 2] = uv.X;
                uvs[(texel * layouts.Count + l) * 2 + 1] = uv.Y;
            }
        });
        if (spurFrame != null)
            Console.WriteLine($"  her spur: {spurTexels} texels onto his crest horn.");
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

    // The male texture layouts: the canonical head's, and each other base head that's the
    // canonical's vertices with other UVs (LE3's turian), in canonical order; and which layout
    // each male base head uses. A base head that's another mesh (LE3's asari) has none: its UVs
    // blended through a map would cross its seams.
    private static (List<Vector2[]> Layouts, List<(string Key, int Layout)> Keys) MaleLayouts(string species, SexBase sex,
        BaseMesh canonical, List<Variant> variants)
    {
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
                Console.WriteLine($"  {variant.Mesh.Key}: another mesh, no male texture layout.");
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
        return (layouts, keys);
    }

    // Each texel center of a size x size map in the mesh's UV layout: the triangle of `triangles`
    // (vertex index triples) covering it (its index there; -1 for none) and its weights there.
    private static (int[] Owner, Vector3[] Bary) RasterizeUvs(BaseMesh mesh, int[] triangles, int size)
    {
        int[] owner = Enumerable.Repeat(-1, size * size).ToArray();
        Vector3[] bary = new Vector3[size * size];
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

    // The mesh's eyeballs (its second section, split left and right by UE Y) as spheres fit by
    // least squares (each is a cap, not a whole sphere, so its vertices' middle sits off center).
    // None without a second section.
    private static (Vector3 Center, float Radius)[] Eyeballs(BaseMesh mesh)
    {
        if (mesh.SectionTriangles.Length < 2)
            return [];
        int[] vertices = mesh.SectionTriangles[1].Distinct().ToArray();
        return vertices.GroupBy(v => mesh.Positions[v].Y >= 0f)
            .Select(side => FitSphere(side.Select(v => mesh.Positions[v]).ToArray()))
            .ToArray();
    }

    // |p|^2 = 2 c . p + k over the points, solved by its normal equations (relative to the
    // points' middle, for precision); radius^2 = k + |c|^2.
    private static (Vector3 Center, float Radius) FitSphere(Vector3[] points)
    {
        Vector3 middle = points.Aggregate(Vector3.Zero, (sum, p) => sum + p) / points.Length;
        double[,] a = new double[4, 4];
        double[] b = new double[4];
        foreach (Vector3 point in points)
        {
            Vector3 p = point - middle;
            double[] row = [2.0 * p.X, 2.0 * p.Y, 2.0 * p.Z, 1.0];
            double rhs = p.LengthSquared();
            for (int i = 0; i < 4; i++)
            {
                b[i] += row[i] * rhs;
                for (int j = 0; j < 4; j++)
                    a[i, j] += row[i] * row[j];
            }
        }
        // Gaussian elimination with partial pivoting.
        for (int col = 0; col < 4; col++)
        {
            int pivot = Enumerable.Range(col, 4 - col).MaxBy(r => Math.Abs(a[r, col]));
            for (int j = 0; j < 4; j++)
                (a[col, j], a[pivot, j]) = (a[pivot, j], a[col, j]);
            (b[col], b[pivot]) = (b[pivot], b[col]);
            for (int r = col + 1; r < 4; r++)
            {
                double f = a[r, col] / a[col, col];
                for (int j = col; j < 4; j++)
                    a[r, j] -= f * a[col, j];
                b[r] -= f * b[col];
            }
        }
        double[] x = new double[4];
        for (int r = 3; r >= 0; r--)
        {
            double sum = b[r];
            for (int j = r + 1; j < 4; j++)
                sum -= a[r, j] * x[j];
            x[r] = sum / a[r, r];
        }
        Vector3 center = new Vector3((float)x[0], (float)x[1], (float)x[2]);
        float radius = (float)Math.Sqrt(x[3] + center.LengthSquared());
        return (center + middle, radius);
    }

    // Per triangle of the mesh's first section, whether it's on a UV island (triangles joined by
    // shared vertices, or by vertices at the same UV: a hard edge splits vertices, not islands)
    // that holds one of the points.
    private static bool[] InsideTriangles(BaseMesh mesh, Vector2[] points, string whose)
    {
        int[] triangles = mesh.SectionTriangles[0];
        int count = triangles.Length / 3;
        bool[] inside = new bool[count];
        if (points.Length == 0)
            return inside;

        // Union-find over vertices, welded by UV.
        int[] parent = Enumerable.Range(0, mesh.Uvs.Length).ToArray();
        int Find(int x)
        {
            while (parent[x] != x)
                x = parent[x] = parent[parent[x]];
            return x;
        }
        void Join(int x, int y) => parent[Find(x)] = Find(y);
        Dictionary<Vector2, int> atUv = new Dictionary<Vector2, int>();
        foreach (int v in triangles.Distinct())
        {
            if (atUv.TryGetValue(mesh.Uvs[v], out int other))
                Join(v, other);
            else
                atUv[mesh.Uvs[v]] = v;
        }
        for (int t = 0; t < count; t++)
        {
            Join(triangles[t * 3], triangles[t * 3 + 1]);
            Join(triangles[t * 3], triangles[t * 3 + 2]);
        }

        foreach (Vector2 point in points)
        {
            // Every island under the point: mirrored halves share their UVs.
            HashSet<int> islands = new HashSet<int>();
            for (int t = 0; t < count; t++)
            {
                Vector2 a = mesh.Uvs[triangles[t * 3]], b = mesh.Uvs[triangles[t * 3 + 1]], c = mesh.Uvs[triangles[t * 3 + 2]];
                float area = Cross(b - a, c - a);
                if (MathF.Abs(area) < 1e-12f)
                    continue;
                float wa = Cross(b - point, c - point) / area, wb = Cross(c - point, a - point) / area;
                if (wa >= 0f && wb >= 0f && wa + wb <= 1f)
                    islands.Add(Find(triangles[t * 3]));
            }
            if (islands.Count == 0)
                throw new InvalidDataException($"{mesh.Key}: no triangle at UV ({point.X}, {point.Y}) for an inside island");
            int found = 0;
            for (int t = 0; t < count; t++)
            {
                if (islands.Contains(Find(triangles[t * 3])))
                {
                    inside[t] = true;
                    found++;
                }
            }
            Console.WriteLine($"  {whose} inside: {islands.Count} island(s) at ({point.X}, {point.Y}), {found} triangles.");
        }
        return inside;
    }

    private static readonly Dictionary<string, float> NoWeights = new Dictionary<string, float>();

    // Her cheek spur carried onto his crest horn (chosen 2026-12-05: the horn is a
    // plate of about the spur's shape). Each is framed alike, along its own curved centerline: a
    // point keeps its fraction of the centerline's arc length, and its offset across it (in the
    // local frame there: the tangent, across along UE Y, and the third way) in local thicknesses.
    // A single straight axis let points of the curved spur drift outside his horn, where the
    // nearest point fell on its edge ridge (lengthwise streaks). Both sides fold onto +Y:
    // mirrored halves share their UVs.
    private sealed class SpurFrame
    {
        // His horn's triangles (both sides) and their bounds, for Nearest.
        public int[] Horn;
        public (Vector3[] Center, float[] Radius) HornBounds;
        private bool[] _herSpur;
        private Vector3[] _curve;
        private float _reach;
        private Centerline _hers;
        private Centerline _his;

        public static SpurFrame Build(SexBase sex, BaseMesh canonical, int[] skin)
        {
            if (sex.SpurFemale.Length == 0 || sex.SpurMale.Length == 0 || sex.SpurCurve.Length < 2)
                return null;
            SpurFrame frame = new SpurFrame { _curve = sex.SpurCurve, _reach = sex.SpurReach };
            frame._herSpur = InsideTriangles(sex.Mesh, sex.SpurFemale, "her spur");
            bool[] horn = InsideTriangles(canonical, sex.SpurMale, "his horn");
            frame.Horn = Enumerable.Range(0, skin.Length / 3).Where(t => horn[t])
                .SelectMany(t => new[] { skin[t * 3], skin[t * 3 + 1], skin[t * 3 + 2] }).ToArray();
            frame.HornBounds = TriangleBounds(canonical, frame.Horn);

            // Her spur's vertices (folded onto +Y), and his horn's on +Y.
            int[] her = sex.Mesh.SectionTriangles[0];
            List<Vector3> spur = new List<Vector3>();
            HashSet<int> seen = new HashSet<int>();
            for (int t = 0; t < her.Length / 3; t++)
            {
                if (!frame._herSpur[t])
                    continue;
                for (int k = 0; k < 3; k++)
                {
                    int v = her[t * 3 + k];
                    Vector3 folded = Fold(sex.Mesh.Positions[v]);
                    if (seen.Add(v) && frame.OnSpur(folded))
                        spur.Add(folded);
                }
            }
            Vector3 toward = sex.SpurCurve[^1] - sex.SpurCurve[0];
            List<Vector3> hornPoints = frame.Horn.Distinct().Select(v => canonical.Positions[v]).Where(p => p.Y > 0f).ToList();
            if (spur.Count < 3 || hornPoints.Count < 3)
                throw new InvalidDataException($"spur: {spur.Count} of her spur's vertices, {hornPoints.Count} of his horn's");
            frame._hers = Centerline.Of(spur, toward);
            frame._his = Centerline.Of(hornPoints, toward);
            Console.WriteLine($"  her spur: {spur.Count} vertices, {frame._hers.Length:0.#} long, {frame._hers.MeanThickness.X:0.##} by {frame._hers.MeanThickness.Y:0.##} thick, "
                + $"bent {frame._hers.Bend:0} degrees; his horn {frame._his.Length:0.#} long, {frame._his.MeanThickness.X:0.##} by {frame._his.MeanThickness.Y:0.##} thick, "
                + $"bent {frame._his.Bend:0} degrees (UE units).");
            return frame;
        }

        // Her own point (unaligned) and normal on triangle t, carried onto his horn, when it's on
        // her spur past its root.
        public bool Carry(int t, Vector3 own, Vector3 normal, out Vector3 onHorn, out Vector3 hornNormal)
        {
            onHorn = hornNormal = Vector3.Zero;
            if (!_herSpur[t])
                return false;
            if (!OnSpur(Fold(own)))
                return false;
            CarryAt(own, normal, out onHorn, out hornNormal);
            return true;
        }

        // Her own point (unaligned, any side) and normal carried onto his horn, wherever it is
        // (the spur piece's root vertices sit right at the root).
        public void CarryAt(Vector3 own, Vector3 normal, out Vector3 onHorn, out Vector3 hornNormal)
        {
            Vector3 point = Fold(own);
            Vector3 n = own.Y < 0f ? new Vector3(normal.X, -normal.Y, normal.Z) : normal;
            (float s, Vector3 at, Vector3 tangent, Vector3 side, Vector3 third, Vector2 thickness) = _hers.Locate(point);
            Vector3 offset = point - at;
            float across = Vector3.Dot(offset, side) / thickness.X;
            float up = Vector3.Dot(offset, third) / thickness.Y;
            (Vector3 hisAt, Vector3 hisTangent, Vector3 hisSide, Vector3 hisThird, Vector2 hisThickness) = _his.At(s);
            onHorn = hisAt + across * hisThickness.X * hisSide + up * hisThickness.Y * hisThird;
            hornNormal = Vector3.Dot(n, tangent) * hisTangent + Vector3.Dot(n, side) * hisSide + Vector3.Dot(n, third) * hisThird;
        }

        // Whether her own point on triangle t is on her spur past its root.
        public bool OnHerSpur(int t, Vector3 own) => _herSpur[t] && OnSpur(Fold(own));

        // Her spur's root and tip (the curve's ends) on the +Y side, in UE space.
        public Vector3 Root => _curve[0];
        public Vector3 Tip => _curve[^1];

        private static Vector3 Fold(Vector3 p) => new Vector3(p.X, MathF.Abs(p.Y), p.Z);

        // Within reach of the centerline and past its root (the plate before it is her cheek's,
        // which finds his cheek plate on its own).
        private bool OnSpur(Vector3 folded)
        {
            if (Vector3.Dot(folded - _curve[0], _curve[^1] - _curve[0]) < 0f)
                return false;
            float best = float.MaxValue;
            for (int i = 0; i + 1 < _curve.Length; i++)
            {
                Vector3 a = _curve[i], b = _curve[i + 1];
                float s = Math.Clamp(Vector3.Dot(folded - a, b - a) / Vector3.Dot(b - a, b - a), 0f, 1f);
                best = Math.Min(best, Vector3.Distance(folded, a + (b - a) * s));
            }
            return best <= _reach;
        }
    }

    // A point set's curved centerline: the points binned along their principal axis (pointing
    // `toward`), each bin's mean a polyline vertex (smoothed, the ends extended to the extremes),
    // with each bin's thickness both ways across it (the root mean square offset from its middle
    // along UE Y, and the third way): a crest horn is a wide, thin plate.
    private sealed class Centerline
    {
        private Vector3[] _points;
        private float[] _arc;
        private Vector2[] _thickness;

        public float Length => _arc[^1];
        public Vector2 MeanThickness => _thickness.Aggregate(Vector2.Zero, (sum, t) => sum + t) / _thickness.Length;
        // The angle between the first and last segments (degrees).
        public float Bend => MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(_points[1] - _points[0]),
            Vector3.Normalize(_points[^1] - _points[^2])), -1f, 1f)) * 180f / MathF.PI;

        public static Centerline Of(List<Vector3> points, Vector3 toward)
        {
            Vector3 middle = points.Aggregate(Vector3.Zero, (sum, p) => sum + p) / points.Count;
            // The covariance's leading eigenvector, by power iteration.
            float xx = 0f, xy = 0f, xz = 0f, yy = 0f, yz = 0f, zz = 0f;
            foreach (Vector3 p in points)
            {
                Vector3 d = p - middle;
                xx += d.X * d.X;
                xy += d.X * d.Y;
                xz += d.X * d.Z;
                yy += d.Y * d.Y;
                yz += d.Y * d.Z;
                zz += d.Z * d.Z;
            }
            Vector3 axis = Vector3.Normalize(toward);
            for (int i = 0; i < 100; i++)
            {
                axis = Vector3.Normalize(new Vector3(xx * axis.X + xy * axis.Y + xz * axis.Z,
                    xy * axis.X + yy * axis.Y + yz * axis.Z, xz * axis.X + yz * axis.Y + zz * axis.Z));
            }
            if (Vector3.Dot(axis, toward) < 0f)
                axis = -axis;

            float[] along = points.Select(p => Vector3.Dot(p - middle, axis)).ToArray();
            float low = along.Min(), high = along.Max();
            int bins = Math.Clamp(points.Count / 10, 3, 10);
            float width = (high - low) / bins;
            Vector3 binSide = Vector3.Normalize(Vector3.UnitY - Vector3.Dot(Vector3.UnitY, axis) * axis);
            Vector3 binThird = Vector3.Cross(axis, binSide);
            List<Vector3> centers = new List<Vector3>();
            List<Vector2> thickness = new List<Vector2>();
            for (int k = 0; k < bins; k++)
            {
                int[] inBin = Enumerable.Range(0, points.Count)
                    .Where(i => along[i] >= low + k * width && (along[i] < low + (k + 1) * width || k == bins - 1)).ToArray();
                if (inBin.Length == 0)
                    continue;
                Vector3 center = inBin.Aggregate(Vector3.Zero, (sum, i) => sum + points[i]) / inBin.Length;
                Vector2 squares = Vector2.Zero;
                foreach (int i in inBin)
                {
                    Vector3 d = points[i] - center;
                    Vector2 across = new Vector2(Vector3.Dot(d, binSide), Vector3.Dot(d, binThird));
                    squares += across * across;
                }
                centers.Add(center);
                thickness.Add(Vector2.SquareRoot(squares / inBin.Length));
            }
            // Smoothed (ends kept), then extended half a bin past each end so it spans the points.
            Vector3[] smooth = centers.Select((c, i) => i == 0 || i == centers.Count - 1 ? c
                : 0.25f * centers[i - 1] + 0.5f * c + 0.25f * centers[i + 1]).ToArray();
            Vector2[] thick = thickness.Select((t, i) => i == 0 || i == thickness.Count - 1 ? t
                : 0.25f * thickness[i - 1] + 0.5f * t + 0.25f * thickness[i + 1]).ToArray();
            Vector3 first = smooth[0] - Vector3.Normalize(smooth[1] - smooth[0]) * (0.5f * width);
            Vector3 last = smooth[^1] + Vector3.Normalize(smooth[^1] - smooth[^2]) * (0.5f * width);
            Centerline line = new Centerline
            {
                _points = [first, .. smooth, last],
                _thickness = [thick[0], .. thick, thick[^1]],
            };
            Vector2 floor = 0.1f * new Vector2(line._thickness.Max(t => t.X), line._thickness.Max(t => t.Y));
            line._thickness = line._thickness.Select(t => Vector2.Max(t, floor)).ToArray();
            line._arc = new float[line._points.Length];
            for (int i = 1; i < line._points.Length; i++)
                line._arc[i] = line._arc[i - 1] + Vector3.Distance(line._points[i], line._points[i - 1]);
            return line;
        }

        // The nearest point of the centerline to p: its arc-length fraction, the point, the local
        // frame there, and the thickness.
        public (float S, Vector3 At, Vector3 Tangent, Vector3 Side, Vector3 Third, Vector2 Thickness) Locate(Vector3 p)
        {
            float best = float.MaxValue, bestArc = 0f;
            for (int i = 0; i + 1 < _points.Length; i++)
            {
                Vector3 a = _points[i], b = _points[i + 1];
                float u = Math.Clamp(Vector3.Dot(p - a, b - a) / Vector3.Dot(b - a, b - a), 0f, 1f);
                float d = Vector3.Distance(p, a + (b - a) * u);
                if (d < best)
                {
                    best = d;
                    bestArc = _arc[i] + u * (_arc[i + 1] - _arc[i]);
                }
            }
            float s = bestArc / Length;
            (Vector3 at, Vector3 tangent, Vector3 side, Vector3 third, Vector2 thickness) = At(s);
            return (s, at, tangent, side, third, thickness);
        }

        // The point at arc-length fraction s (0 root, 1 tip), its local frame, and the thickness.
        public (Vector3 At, Vector3 Tangent, Vector3 Side, Vector3 Third, Vector2 Thickness) At(float s)
        {
            float arc = Math.Clamp(s, 0f, 1f) * Length;
            int i = 0;
            while (i + 2 < _points.Length && _arc[i + 1] < arc)
                i++;
            float u = (arc - _arc[i]) / MathF.Max(_arc[i + 1] - _arc[i], 1e-6f);
            Vector3 at = Vector3.Lerp(_points[i], _points[i + 1], u);
            Vector3 tangent = Vector3.Normalize(_points[i + 1] - _points[i]);
            Vector3 side = Vector3.Normalize(Vector3.UnitY - Vector3.Dot(Vector3.UnitY, tangent) * tangent);
            Vector3 third = Vector3.Cross(tangent, side);
            Vector2 thickness = Vector2.Lerp(_thickness[i], _thickness[i + 1], u);
            return (at, tangent, side, third, thickness);
        }
    }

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
