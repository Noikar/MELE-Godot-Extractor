using System.Numerics;

namespace LexExport;

// His skull pressed in under his crest prongs (2026-12-06).
// The fit pulls his long crest prongs (moved up to 12 cm) in onto her short crest, and their tips
// end inside the back of his skull, which moves about 2 cm: their cut ends showed through it.
// Lifting the thin prongs instead crossed their own two faces, so the skull gives way:
//   - Prongs: vertices the fit moved over CrestMoved, behind CrestBehind (rest X).
//   - The skull: skin triangles with no prong vertex. Its vertices on a triangle shared with a
//     prong (the prongs' roots) stay put, so the roots stay joined, and probes over a skull
//     triangle holding one don't count.
//   - Up to CrestPasses passes: each all-prong triangle's probes (its middle, edge midpoints, and
//     corners) within CrestReach of the skull and less than CrestGap above it push that skull
//     triangle's places CrestStep deeper along their normals; the depths drawn are smoothed
//     CrestSmooth times over the skull's neighbors, never below what was pushed, so the prongs lie
//     in a soft groove. Seam twins move together.
public static partial class FacesCommand
{
    // UE units (centimeters).
    private const float CrestMoved = 2.5f;
    private const float CrestBehind = -10f;
    private const float CrestGap = 0.1f;
    private const float CrestStep = 0.05f;
    private const float CrestReach = 0.8f;
    // Skull triangles whose middle is this near a probe are tested against it.
    private const float CrestNear = 2f;
    private const int CrestPasses = 40;
    private const int CrestSmooth = 5;

    // The skull pressed under the prongs, in place on the fitted head (above). Returns which
    // vertices moved.
    private static bool[] PressUnderCrest(Vector3[] positions, BaseMesh his)
    {
        int n = positions.Length;
        Vector3[] rest = his.Positions;
        int[] skin = his.SectionTriangles[0];
        int count = skin.Length / 3;
        int[] weld = WeldIds(positions);
        int places = weld.Max() + 1;
        List<int>[] twins = Enumerable.Range(0, places).Select(_ => new List<int>()).ToArray();
        for (int v = 0; v < n; v++)
            twins[weld[v]].Add(v);

        bool[] prong = Enumerable.Range(0, n).Select(v => rest[v].X < CrestBehind && Vector3.Distance(positions[v], rest[v]) > CrestMoved).ToArray();
        bool[] skullTriangle = new bool[count];
        bool[] fixedPlace = new bool[places];
        bool[] skullPlace = new bool[places];
        List<int> prongTriangles = new List<int>();
        for (int t = 0; t < count; t++)
        {
            int prongs = 0;
            for (int k = 0; k < 3; k++)
                prongs += prong[skin[t * 3 + k]] ? 1 : 0;
            if (prongs == 0)
            {
                skullTriangle[t] = true;
                for (int k = 0; k < 3; k++)
                    skullPlace[weld[skin[t * 3 + k]]] = true;
            }
            else if (prongs == 3)
                prongTriangles.Add(t);
            else
            {
                for (int k = 0; k < 3; k++)
                    fixedPlace[weld[skin[t * 3 + k]]] = true;
            }
        }
        for (int v = 0; v < n; v++)
        {
            if (prong[v])
                skullPlace[weld[v]] = false;
        }
        bool Movable(int place) => skullPlace[place] && !fixedPlace[place];
        int[] skullTriangles = Enumerable.Range(0, count).Where(t => skullTriangle[t]).ToArray();

        // The skin's winding agrees with his vertex normals one way or the other (UE space is
        // glTF's mirror): outward is the cross product times this sign.
        double agree = 0.0;
        for (int t = 0; t < count; t++)
        {
            Vector3 face = Vector3.Cross(rest[skin[t * 3 + 1]] - rest[skin[t * 3]], rest[skin[t * 3 + 2]] - rest[skin[t * 3]]);
            for (int k = 0; k < 3; k++)
                agree += Vector3.Dot(face, his.Normals[skin[t * 3 + k]]);
        }
        float outward = agree < 0.0 ? -1f : 1f;
        // Each place's outward normal on the fitted head (area weighted).
        Vector3[] normals = new Vector3[places];
        for (int t = 0; t < count; t++)
        {
            Vector3 face = outward * Vector3.Cross(positions[skin[t * 3 + 1]] - positions[skin[t * 3]], positions[skin[t * 3 + 2]] - positions[skin[t * 3]]);
            for (int k = 0; k < 3; k++)
                normals[weld[skin[t * 3 + k]]] += face;
        }
        for (int p = 0; p < places; p++)
            normals[p] = MeshCommand.SafeNormalize(normals[p]);
        // The skull's neighbors, place to place, for smoothing.
        HashSet<int>[] neighbors = Enumerable.Range(0, places).Select(_ => new HashSet<int>()).ToArray();
        foreach (int t in skullTriangles)
        {
            for (int k = 0; k < 3; k++)
            {
                int a = weld[skin[t * 3 + k]];
                for (int j = 0; j < 3; j++)
                {
                    int b = weld[skin[t * 3 + j]];
                    if (a != b && Movable(a) && Movable(b))
                        neighbors[a].Add(b);
                }
            }
        }

        Vector3[] start = (Vector3[])positions.Clone();
        float[] pushed = new float[places];
        float[] drawn = new float[places];
        int left = 0, passes = 0;
        for (int pass = 0; pass < CrestPasses; pass++)
        {
            passes = pass + 1;
            Vector3[] middles = skullTriangles.Select(t => (positions[skin[t * 3]] + positions[skin[t * 3 + 1]] + positions[skin[t * 3 + 2]]) / 3f).ToArray();
            Vector3[] faces = skullTriangles.Select(t => MeshCommand.SafeNormalize(outward
                * Vector3.Cross(positions[skin[t * 3 + 1]] - positions[skin[t * 3]], positions[skin[t * 3 + 2]] - positions[skin[t * 3]]))).ToArray();
            bool[] deeper = new bool[places];
            object gate = new object();
            Parallel.For(0, prongTriangles.Count, ParallelLimits.Options, i =>
            {
                int t = prongTriangles[i];
                Vector3 a = positions[skin[t * 3]], b = positions[skin[t * 3 + 1]], c = positions[skin[t * 3 + 2]];
                foreach (Vector3 probe in new[] { (a + b + c) / 3f, (a + b) / 2f, (b + c) / 2f, (c + a) / 2f, a, b, c })
                {
                    int best = -1;
                    float bestDistance = float.MaxValue;
                    Vector3 bestOn = Vector3.Zero;
                    for (int s = 0; s < skullTriangles.Length; s++)
                    {
                        if (Vector3.DistanceSquared(middles[s], probe) > CrestNear * CrestNear)
                            continue;
                        int st = skullTriangles[s];
                        (Vector3 on, _, _) = ClosestOnTriangle(probe, positions[skin[st * 3]], positions[skin[st * 3 + 1]], positions[skin[st * 3 + 2]]);
                        float d = Vector3.DistanceSquared(probe, on);
                        if (d < bestDistance)
                        {
                            bestDistance = d;
                            best = s;
                            bestOn = on;
                        }
                    }
                    if (best < 0 || bestDistance > CrestReach * CrestReach)
                        continue;
                    int hit = skullTriangles[best];
                    if (Enumerable.Range(0, 3).Any(k => fixedPlace[weld[skin[hit * 3 + k]]]))
                        continue;
                    if (Vector3.Dot(probe - bestOn, faces[best]) >= CrestGap)
                        continue;
                    lock (gate)
                    {
                        for (int k = 0; k < 3; k++)
                            deeper[weld[skin[hit * 3 + k]]] = true;
                    }
                }
            });
            left = 0;
            for (int p = 0; p < places; p++)
            {
                if (deeper[p] && Movable(p))
                {
                    pushed[p] += CrestStep;
                    left++;
                }
            }
            if (left == 0)
                break;
            Array.Copy(pushed, drawn, places);
            for (int round = 0; round < CrestSmooth; round++)
            {
                float[] next = new float[places];
                for (int p = 0; p < places; p++)
                {
                    if (!Movable(p))
                        continue;
                    float mean = neighbors[p].Count > 0 ? neighbors[p].Average(q => drawn[q]) : drawn[p];
                    next[p] = 0.5f * drawn[p] + 0.5f * mean;
                }
                drawn = next;
            }
            for (int p = 0; p < places; p++)
            {
                drawn[p] = MathF.Max(drawn[p], pushed[p]);
                foreach (int v in twins[p])
                    positions[v] = start[v] - normals[p] * drawn[p];
            }
        }

        bool[] moved = Enumerable.Range(0, n).Select(v => Vector3.DistanceSquared(positions[v], start[v]) > 1e-10f).ToArray();
        float worst = Enumerable.Range(0, n).Max(v => Vector3.Distance(positions[v], start[v]));
        Console.WriteLine($"    crest: {prong.Count(x => x)} prong vertices, {prongTriangles.Count} prong triangles; "
            + $"{moved.Count(x => x)} skull vertices pressed under them (up to {worst * 10f:0.0} mm) in {passes} passes, "
            + $"{left} places still pushed at the last.");
        return moved;
    }
}
