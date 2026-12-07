using System.Numerics;
using System.Text.Json;
using LegendaryExplorerCore.Packages;

namespace LexExport;

// A species' other-sex base heads (plan: alien-face-sliders.md, chunk 3), listed in its faces
// entry's "sexes": LE3's female turian is Nyreen's head, a plain mesh with no BioMorphFace. The
// male head is fitted onto hers (FaceSexFit.cs) and written to her fit file (FaceSexFile.cs),
// computed on each player's machine like every faces file; nothing of it ships. This file reads
// the entries and holds the helpers the fit shares.
public static partial class FacesCommand
{
    private sealed class SexBase
    {
        public string Sex;
        public string Head;
        public BaseMesh Mesh;
        // The fit's file name, beside the faces file (FaceSexFile.cs; null: none).
        public string Fit;
        // A UV point inside each mouth-interior island (gums, tongue, inner plates), his in the
        // canonical layout and hers in her own: neither takes part in the fit.
        public Vector2[] InsideMale = [];
        public Vector2[] InsideFemale = [];
        // Her cheek spur: a UV point in each of her islands it's part of (her own layout), and its
        // centerline root to tip (UE space) and reach (UE units). It takes no part in the fit
        // (SpurFrame): his crest has nothing of its shape near it.
        public Vector2[] SpurFemale = [];
        public Vector3[] SpurCurve = [];
        public float SpurReach;
        // Her painted lid line's width per side (+Y, -Y), per 4 degrees from up around his fitted
        // eye's axis, measured on her own head texture (her albedo darker than 0.09 walking out
        // from her visible eye opening, smoothed over 24 degrees) and kept in the manifest in mm,
        // UE units here (SocketFloor).
        public float[][] LidLine = [new float[90], new float[90]];
    }

    // The entry's "sexes": [{ "sex", "head", "package", "mesh", "fit"?,
    // "inside"?: { "male": [[u, v], ...], "female": [[u, v], ...] },
    // "spur"?: { "female": [[u, v], ...], "curve": [[x, y, z] glTF meters, ...], "reach": <meters> },
    // "lid_line"?: [[mm x 90], [mm x 90]] }].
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
                Fit = sex.TryGetProperty("fit", out JsonElement fit) ? fit.GetString() : null,
                InsideMale = UvPoints(sex, "inside", "male"),
                InsideFemale = UvPoints(sex, "inside", "female"),
                SpurFemale = UvPoints(sex, "spur", "female"),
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

    // A sex entry's UV points of a kind ("inside", "spur") and side ([] without them).
    private static Vector2[] UvPoints(JsonElement sex, string kind, string side)
    {
        if (!sex.TryGetProperty(kind, out JsonElement inside) || !inside.TryGetProperty(side, out JsonElement points))
            return [];
        return points.EnumerateArray()
            .Select(p => new Vector2(p[0].GetSingle(), p[1].GetSingle()))
            .ToArray();
    }

    private static float Cross(Vector2 u, Vector2 v) => u.X * v.Y - u.Y * v.X;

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

    // Her cheek spur past its root (her triangles on its UV islands, within reach of its
    // centerline; both sides fold onto +Y, since mirrored halves share their UVs): it takes no
    // part in the fit, so the approved shape stays.
    private sealed class SpurFrame
    {
        private bool[] _herSpur;
        private Vector3[] _curve;
        private float _reach;

        public static SpurFrame Build(SexBase sex)
        {
            if (sex.SpurFemale.Length == 0 || sex.SpurCurve.Length < 2)
                return null;
            return new SpurFrame
            {
                _curve = sex.SpurCurve,
                _reach = sex.SpurReach,
                _herSpur = InsideTriangles(sex.Mesh, sex.SpurFemale, "her spur"),
            };
        }

        // Whether her own point on triangle t is on her spur past its root.
        public bool OnHerSpur(int t, Vector3 own) => _herSpur[t] && OnSpur(new Vector3(own.X, MathF.Abs(own.Y), own.Z));

        // Within reach of the centerline and past its root.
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
