using System.Numerics;

namespace LexExport;

// Her whole mandible plate (Route B, chosen 2026-12-06; its prototype spur_route_b.py, and Route
// A's loft, the fallback, are in git history at b0de7a3, Tools/SpurPrototypes/): Nyreen's own
// cheek plate and spur, drawn
// with her own head texture on every skin, and his plate pressed under it so none of it shows.
//
//   - Her plate: the whole UV island reached from her triangles whose every vertex has at least
//     PlateSeedWeight on outerUpperLip_*, flooded over shared vertex indices (the mesh splits at
//     UV seams; a weight filter alone drops the spur, which is skinned to Head past its root).
//   - His plate pressed under hers: every head vertex with more than PlatePressWeight on
//     outerUpperLip_* moves, fully (partial moves left his prong sticking out), to the nearest of
//     her plate's dense surface samples, PlateInset inside along her face normal. Then up to
//     PlateBridgePasses passes push PlateBridgeStep deeper the pressed vertices of his triangles
//     whose centroid or edge midpoints still sit within PlateBridgeGap of her surface; then up to
//     PlateExactPasses passes over only his all-pressed triangles, by the exact closest point on
//     her plate, PlateExactStep along that triangle's normal, until PlateExactGap under (the
//     sampled loop left four triangles poking through at one spur root's notch). Triangles with
//     one or two pressed vertices legitimately cross out from under her plate's rim to his cheek.
//     Seam twins move together.
//   - Her plate follows the male sliders: each of her vertices takes the change of its
//     PlateAnchors nearest pressed vertices, weighted by inverse distance.
public static partial class FacesCommand
{
    private const float PlateSeedWeight = 0.5f;
    private const float PlatePressWeight = 0.05f;
    // UE units (the prototype's meters x 100).
    private const float PlateInset = 0.2f;
    private const int PlateBridgePasses = 6;
    private const float PlateBridgeStep = 0.1f;
    private const float PlateBridgeGap = 0.05f;
    private const float PlateBridgeNear = 1f;
    private const int PlateExactPasses = 12;
    private const float PlateExactStep = 0.05f;
    private const float PlateExactGap = 0.05f;
    // Samples per triangle edge (barycentric grid: 28 samples a triangle).
    private const int PlateSamplesPerEdge = 6;
    private const int PlateAnchors = 4;

    // Her plate: her own vertices (indices into her mesh), its triangles (indices into those, UE
    // winding), and, per vertex, the pressed canonical vertices it follows with their weights.
    private sealed class HerPlate
    {
        public int[] Vertices;
        public int[] Triangles;
        public int[][] Anchors;
        public float[][] AnchorWeights;
    }

    // Per vertex, its weight on outerUpperLip_* (either side).
    private static float[] MandibleWeights(BaseMesh mesh) =>
        mesh.Influences.Select(i => i.Where(x => mesh.BoneNames[x.Bone].StartsWith("outerUpperLip", StringComparison.OrdinalIgnoreCase))
            .Sum(x => x.Weight)).ToArray();

    // Her plate's island (above).
    private static HerPlate PlateOf(BaseMesh her)
    {
        int[] all = her.SectionTriangles.SelectMany(t => t).ToArray();
        float[] weight = MandibleWeights(her);
        bool[] inIsland = new bool[her.Positions.Length];
        for (int t = 0; t < all.Length; t += 3)
        {
            if (weight[all[t]] >= PlateSeedWeight && weight[all[t + 1]] >= PlateSeedWeight && weight[all[t + 2]] >= PlateSeedWeight)
                inIsland[all[t]] = inIsland[all[t + 1]] = inIsland[all[t + 2]] = true;
        }
        // Flood over triangles sharing a vertex index.
        for (bool grew = true; grew;)
        {
            grew = false;
            for (int t = 0; t < all.Length; t += 3)
            {
                if (!(inIsland[all[t]] || inIsland[all[t + 1]] || inIsland[all[t + 2]]))
                    continue;
                for (int k = 0; k < 3; k++)
                {
                    if (!inIsland[all[t + k]])
                        inIsland[all[t + k]] = grew = true;
                }
            }
        }
        List<int> vertices = new List<int>();
        Dictionary<int, int> index = new Dictionary<int, int>();
        List<int> triangles = new List<int>();
        for (int t = 0; t < all.Length; t += 3)
        {
            if (!(inIsland[all[t]] && inIsland[all[t + 1]] && inIsland[all[t + 2]]))
                continue;
            for (int k = 0; k < 3; k++)
            {
                if (!index.TryGetValue(all[t + k], out int i))
                {
                    index[all[t + k]] = i = vertices.Count;
                    vertices.Add(all[t + k]);
                }
                triangles.Add(i);
            }
        }
        return new HerPlate { Vertices = vertices.ToArray(), Triangles = triangles.ToArray() };
    }

    // His plate pressed under hers, in place on the fitted head (above); fills the plate's anchors.
    // Returns which vertices moved.
    private static bool[] PressUnderPlate(Vector3[] positions, BaseMesh his, BaseMesh her, HerPlate plate)
    {
        int n = positions.Length;
        Vector3[] at = plate.Vertices.Select(v => her.Positions[v]).ToArray();
        int[] tri = plate.Triangles;
        int count = tri.Length / 3;
        // Outward face normals: the winding's cross product, turned to agree with her vertex normals
        // (UE space is glTF's mirror, so the cross product's sign isn't glTF's).
        Vector3[] faceNormals = new Vector3[count];
        double agree = 0.0;
        for (int t = 0; t < count; t++)
        {
            faceNormals[t] = MeshCommand.SafeNormalize(Vector3.Cross(at[tri[t * 3 + 1]] - at[tri[t * 3]], at[tri[t * 3 + 2]] - at[tri[t * 3]]));
            for (int k = 0; k < 3; k++)
                agree += Vector3.Dot(faceNormals[t], her.Normals[plate.Vertices[tri[t * 3 + k]]]);
        }
        if (agree < 0.0)
            faceNormals = faceNormals.Select(x => -x).ToArray();

        // Her plate's surface, sampled densely.
        List<(Vector3 At, Vector3 Normal)> samples = new List<(Vector3, Vector3)>();
        for (int t = 0; t < count; t++)
        {
            Vector3 a = at[tri[t * 3]], b = at[tri[t * 3 + 1]], c = at[tri[t * 3 + 2]];
            for (int i = 0; i <= PlateSamplesPerEdge; i++)
            {
                for (int j = 0; j <= PlateSamplesPerEdge - i; j++)
                {
                    float u = (float)i / PlateSamplesPerEdge, w = (float)j / PlateSamplesPerEdge;
                    samples.Add((a * (1f - u - w) + b * u + c * w, faceNormals[t]));
                }
            }
        }
        (Vector3 At, Vector3 Normal) NearestSample(Vector3 p)
        {
            (Vector3 At, Vector3 Normal) best = samples[0];
            float bestDistance = float.MaxValue;
            foreach ((Vector3 At, Vector3 Normal) s in samples)
            {
                float d = Vector3.DistanceSquared(p, s.At);
                if (d < bestDistance)
                {
                    bestDistance = d;
                    best = s;
                }
            }
            return best;
        }
        // Signed distance above her nearest sample, and its normal.
        (float Distance, Vector3 Normal) Outside(Vector3 p)
        {
            (Vector3 s, Vector3 normal) = NearestSample(p);
            return (Vector3.Dot(p - s, normal), normal);
        }
        // Signed distance above her plate's closest triangle (exact), and its normal.
        (float Distance, Vector3 Normal) ExactOutside(Vector3 p)
        {
            float bestDistance = float.MaxValue;
            (float, Vector3) result = (0f, Vector3.UnitZ);
            for (int t = 0; t < count; t++)
            {
                (Vector3 on, _, _) = ClosestOnTriangle(p, at[tri[t * 3]], at[tri[t * 3 + 1]], at[tri[t * 3 + 2]]);
                float d = Vector3.DistanceSquared(p, on);
                if (d < bestDistance)
                {
                    bestDistance = d;
                    result = (Vector3.Dot(p - on, faceNormals[t]), faceNormals[t]);
                }
            }
            return result;
        }

        // Pressed: every vertex with mandible weight, moved whole with its seam twins.
        float[] weight = MandibleWeights(his);
        int[] weld = WeldIds(positions);
        List<int>[] twins = Enumerable.Range(0, weld.Max() + 1).Select(_ => new List<int>()).ToArray();
        for (int v = 0; v < n; v++)
            twins[weld[v]].Add(v);
        bool[] pressed = Enumerable.Range(0, n).Select(v => weight[v] > PlatePressWeight).ToArray();
        int[] movers = Enumerable.Range(0, n).Where(v => pressed[v]).ToArray();
        Vector3[] start = (Vector3[])positions.Clone();
        Parallel.For(0, movers.Length, ParallelLimits.Options, i =>
        {
            (Vector3 s, Vector3 normal) = NearestSample(start[movers[i]]);
            positions[movers[i]] = s - normal * PlateInset;
        });
        void Push(IEnumerable<int> vertices, Func<Vector3, (float Distance, Vector3 Normal)> outside, float step)
        {
            int[] list = vertices.Where(v => pressed[v]).Select(v => weld[v]).Distinct().ToArray();
            Vector3[] moves = new Vector3[list.Length];
            Parallel.For(0, list.Length, ParallelLimits.Options, i => moves[i] = -outside(positions[twins[list[i]][0]]).Normal * step);
            for (int i = 0; i < list.Length; i++)
            {
                foreach (int v in twins[list[i]])
                    positions[v] += moves[i];
            }
        }
        // The probes of a triangle: centroid and edge midpoints, and with corners its vertices too.
        Vector3[] Probes(int[] t, bool corners)
        {
            Vector3 a = positions[t[0]], b = positions[t[1]], c = positions[t[2]];
            return corners ? [(a + b + c) / 3f, (a + b) / 2f, (b + c) / 2f, (c + a) / 2f, a, b, c] : [(a + b + c) / 3f, (a + b) / 2f, (b + c) / 2f, (c + a) / 2f];
        }

        int[][] hisTris = his.SectionTriangles.SelectMany(t => t).Chunk(3).Where(t => t.Any(v => pressed[v])).ToArray();
        int bridged = 0;
        for (int pass = 0; pass < PlateBridgePasses; pass++)
        {
            bool[] bad = new bool[hisTris.Length];
            Parallel.For(0, hisTris.Length, ParallelLimits.Options, i =>
            {
                bad[i] = Probes(hisTris[i], false).Select(Outside).Any(o => MathF.Abs(o.Distance) < PlateBridgeNear && o.Distance > -PlateBridgeGap);
            });
            bridged = bad.Count(b => b);
            if (bridged == 0)
                break;
            Push(hisTris.Where((_, i) => bad[i]).SelectMany(t => t).Distinct(), Outside, PlateBridgeStep);
        }
        int[][] full = hisTris.Where(t => t.All(v => pressed[v])).ToArray();
        int grazing = 0;
        for (int pass = 0; pass < PlateExactPasses; pass++)
        {
            bool[] bad = new bool[full.Length];
            Parallel.For(0, full.Length, ParallelLimits.Options, i =>
            {
                bad[i] = Probes(full[i], true).Any(p => ExactOutside(p).Distance > -PlateExactGap);
            });
            grazing = bad.Count(b => b);
            if (grazing == 0)
                break;
            Push(full.Where((_, i) => bad[i]).SelectMany(t => t).Distinct(), ExactOutside, PlateExactStep);
        }

        // Her plate follows the nearest pressed vertices (welded: one of each place).
        int[] pressedPlaces = movers.Where(v => twins[weld[v]][0] == v).ToArray();
        plate.Anchors = new int[at.Length][];
        plate.AnchorWeights = new float[at.Length][];
        for (int i = 0; i < at.Length; i++)
        {
            Vector3 p = at[i];
            (int Vertex, float Distance)[] nearest = pressedPlaces.Select(v => (v, Vector3.Distance(p, positions[v])))
                .OrderBy(x => x.Item2).Take(PlateAnchors).ToArray();
            float[] w = nearest.Select(x => 1f / (x.Distance + 0.05f)).ToArray();
            float sum = w.Sum();
            plate.Anchors[i] = nearest.Select(x => x.Vertex).ToArray();
            plate.AnchorWeights[i] = w.Select(x => x / sum).ToArray();
        }
        float worst = movers.Max(v => Vector3.Distance(positions[v], start[v]));
        Console.WriteLine($"    her plate: {plate.Vertices.Length} vertices, {count} triangles; {movers.Length} of his vertices pressed under it "
            + $"(up to {worst * 10f:0.0} mm), {bridged} triangles bridging at the last pass and {grazing} all-pressed within "
            + $"{PlateExactGap * 10f:0.0} mm of her surface after the passes.");
        return pressed;
    }
}
