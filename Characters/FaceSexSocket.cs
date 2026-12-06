using System.Numerics;

namespace LexExport;

// Her eye sockets on the fitted head (handoff-female-turian-from-male.md, "The plate opening around
// the eyes" and "The socket floor"; prototypes in Tools/SpurPrototypes/eye_rim, ringmap3.py and
// floor_sheet.py, which these follow step for step):
//
//   - RimToHers: the plate opening around each eye made Nyreen's (round), the lid openings left as
//     they are. Seen down his eye's axis, his skin's rings by hops from the lid margin: ring 2 is
//     pinned onto her rim's outline, ring 3 SocketPin3 outside it (the bevel), ring 2 tucked under
//     the lower lid lifted just past the lids instead; everything else out to hop SocketOuterHop or
//     SocketOuterR is filled in harmonically in the plane across the axis, then every moved vertex
//     goes to her nearest surface point. Her rim's outline per azimuth is the smaller of her crease
//     ellipse (RANSAC over her crease crossings: real below and outside the eye) and her ring 3
//     (under the brow, where she has no crease), smoothed.
//   - SocketFloor: the lids and the socket floor (his lid island out to ring 3) drawn with Nyreen's
//     own socket skin. Her lid-and-floor island is warped onto ours down the axis (per azimuth
//     about each opening's own center, radius piecewise linear: her visible eye opening onto ours,
//     her painted lid line's outer edge onto ours, her island's edge onto our ring 3; depth kept),
//     and each of our vertices takes her UV where it sits on that warped island, in 2D.
//
// Each eye runs folded onto +Y (Folded); UE units throughout (the prototypes' meters x 100).
public static partial class FacesCommand
{
    // Skin this near an eyeball's sphere is the lid margin (hop 0).
    private const float SocketMargin = 0.15f;
    // Ring 3 pinned this far outside her rim (the bevel); ring 2 under the lower lid lifted this far
    // past the lids' band.
    private const float SocketPin3 = 0.25f;
    private const float SocketLift = 0.15f;
    // The fill's outer boundary: rings from this hop, or this far from the axis, stay.
    private const int SocketOuterHop = 6;
    private const float SocketOuterR = 3f;
    // In play only in front of this plane (along the axis from the eyeball's center).
    private const float SocketFront = -0.6f;
    // Her outline's moving average (degrees), and how near the eye her rings are read.
    private const int SocketSmooth = 30;
    private const float SocketNear = 4.5f;
    // Her triangles a moved vertex may land on: centers this near the eyeball's center.
    private const float SocketSnapNear = 6f;
    private const int SocketJacobi = 3000;
    // Her crease edges: normals more than this apart (degrees); crossings looked for past the
    // eyeball's reach plus SocketCreaseGap, out to SocketCreaseMax, only in front of SocketCreaseFront.
    private const float SocketCreaseAngle = 35f;
    private const float SocketCreaseGap = 0.2f;
    private const float SocketCreaseMax = 3f;
    private const float SocketCreaseFront = -0.5f;
    // The ellipse's RANSAC: inlier tolerance, rounds, its axes' bounds, and the seed (repeatable).
    private const double EllipseTolerance = 0.12;
    private const int EllipseRounds = 4000;
    private const double EllipseMaxAxis = 3.5, EllipseMinAxis = 0.4;
    private const int EllipseSeed = 1;

    // The floor: his lid island near the eye, out to this ring (the rim's outer edge after SocketPin3).
    private const int FloorOut = 3;
    private const float FloorNear = 3.5f;
    // The image down the axis that finds each visible eye opening: pixels a side and half its width.
    private const int FloorPixels = 600;
    private const float FloorHalf = 3f;
    // Her lid line's least width, its share of our band at most, and her outer knot inside her
    // island's edge (1 mm left our whole upper floor on her line's soft edge).
    private const float FloorLineMin = 0.05f;
    private const float FloorLineMax = 0.5f;
    private const float FloorInset = 0.03f;
    // Walks across the surfaces: step, and how far.
    private const float FloorStep = 0.01f;

    // Every vertex's weld id: vertices at the same place (UV seams) share one.
    private static int[] WeldIds(Vector3[] positions)
    {
        Dictionary<(long, long, long), int> ids = new Dictionary<(long, long, long), int>();
        int[] result = new int[positions.Length];
        for (int v = 0; v < positions.Length; v++)
        {
            Vector3 p = positions[v];
            (long, long, long) key = ((long)MathF.Round(p.X * 1e4f), (long)MathF.Round(p.Y * 1e4f), (long)MathF.Round(p.Z * 1e4f));
            if (!ids.TryGetValue(key, out int id))
                ids[key] = id = ids.Count;
            result[v] = id;
        }
        return result;
    }

    // Every section's triangles that touch no eyeball vertex.
    private static int[] SkinOnly(BaseMesh mesh, HashSet<int> eyes) =>
        mesh.SectionTriangles.SelectMany(t => t).Chunk(3).Where(t => !t.Any(eyes.Contains)).SelectMany(t => t).ToArray();

    // Per vertex, its hops from the lid margin (welded skin within SocketMargin of the eyeball's
    // sphere, on the +Y side) over the welded skin; -1 off the skin or out of reach.
    private static int[] HopRings(Vector3[] positions, int[] skin, int[] weld, Vector3 center, float radius)
    {
        Dictionary<int, HashSet<int>> neighbors = new Dictionary<int, HashSet<int>>();
        for (int t = 0; t < skin.Length; t += 3)
        {
            for (int k = 0; k < 3; k++)
            {
                int u = weld[skin[t + k]], w = weld[skin[t + (k + 1) % 3]];
                if (!neighbors.TryGetValue(u, out HashSet<int> a))
                    neighbors[u] = a = new HashSet<int>();
                if (!neighbors.TryGetValue(w, out HashSet<int> b))
                    neighbors[w] = b = new HashSet<int>();
                a.Add(w);
                b.Add(u);
            }
        }
        int[] used = skin.Distinct().ToArray();
        Dictionary<int, int> hop = new Dictionary<int, int>();
        List<int> frontier = new List<int>();
        foreach (int v in used)
        {
            if (MathF.Abs(Vector3.Distance(positions[v], center) - radius) < SocketMargin && MathF.Sign(positions[v].Y) == MathF.Sign(center.Y)
                && hop.TryAdd(weld[v], 0))
                frontier.Add(weld[v]);
        }
        while (frontier.Count > 0)
        {
            List<int> next = new List<int>();
            foreach (int u in frontier)
            {
                foreach (int w in neighbors.GetValueOrDefault(u, []))
                {
                    if (hop.TryAdd(w, hop[u] + 1))
                        next.Add(w);
                }
            }
            frontier = next;
        }
        int[] result = Enumerable.Repeat(-1, positions.Length).ToArray();
        foreach (int v in used)
            result[v] = hop.GetValueOrDefault(weld[v], -1);
        return result;
    }

    // The +Y eye's frame (folded positions): the eyeball's sphere, its axis the mean direction of the
    // skin within OutlineRim of the sphere, up toward the head's top, out to the folded side.
    private static EyeFrame EyeFrameOf(Vector3[] positions, IEnumerable<int> skinVertices, IEnumerable<int> eyes)
    {
        (Vector3 center, float radius) = FitSphere(eyes.Where(v => positions[v].Y > 0f).Select(v => positions[v]).ToArray());
        Vector3 sum = Vector3.Zero;
        foreach (int v in skinVertices)
        {
            Vector3 d = positions[v] - center;
            if (positions[v].Y > 0f && d.Length() - radius < OutlineRim)
                sum += Vector3.Normalize(d);
        }
        Vector3 axis = Vector3.Normalize(sum);
        Vector3 up = Vector3.Normalize(Vector3.UnitZ - axis.Z * axis);
        Vector3 outward = Vector3.Cross(axis, up);
        if (outward.Y < 0f)
            outward = -outward;
        return new EyeFrame(center, radius, axis, up, outward);
    }

    // Across the axis: x out, y up, and along it h.
    private static (float X, float Y, float H) Across(EyeFrame frame, Vector3 p)
    {
        Vector3 rel = p - frame.Center;
        return (Vector3.Dot(rel, frame.Out), Vector3.Dot(rel, frame.Up), Vector3.Dot(rel, frame.Axis));
    }

    // Azimuth (0 up, a quarter turn out) and radius across the axis.
    private static (float Phi, float R) Polar(EyeFrame frame, Vector3 p)
    {
        (float x, float y, _) = Across(frame, p);
        return (MathF.Atan2(x, y), MathF.Sqrt(x * x + y * y));
    }

    // A ring's radius around the axis: linear between its vertices by azimuth, wrapping around.
    private sealed class PolarCurve
    {
        private readonly double[] _phi;
        private readonly double[] _r;

        public PolarCurve(IReadOnlyList<float> phi, IReadOnlyList<float> r)
        {
            int[] order = Enumerable.Range(0, phi.Count).OrderBy(i => phi[i]).ToArray();
            int n = order.Length;
            _phi = new double[3 * n];
            _r = new double[3 * n];
            for (int k = 0; k < 3; k++)
            {
                for (int i = 0; i < n; i++)
                {
                    _phi[k * n + i] = phi[order[i]] + (k - 1) * 2.0 * Math.PI;
                    _r[k * n + i] = r[order[i]];
                }
            }
        }

        public float At(float query)
        {
            if (query <= _phi[0])
                return (float)_r[0];
            if (query >= _phi[^1])
                return (float)_r[^1];
            int hi = Array.BinarySearch(_phi, (double)query);
            if (hi >= 0)
                return (float)_r[hi];
            hi = ~hi;
            int lo = hi - 1;
            double t = (query - _phi[lo]) / (_phi[hi] - _phi[lo]);
            return (float)(_r[lo] + t * (_r[hi] - _r[lo]));
        }
    }

    // Values at even azimuth steps (from up), linear between them, wrapping around.
    private static float AtEven(float[] values, float phi)
    {
        double k = (phi / (2.0 * Math.PI) * values.Length % values.Length + values.Length) % values.Length;
        int i = (int)k;
        double f = k - i;
        return (float)(values[i] * (1.0 - f) + values[(i + 1) % values.Length] * f);
    }

    // A moving average over n samples, wrapping around (the prototype's window: n / 2 back,
    // n / 2 - 1 ahead for an even n).
    private static float[] CircularSmooth(float[] values, int n)
    {
        n = Math.Max(n, 1);
        int ahead = (n - 1) / 2, back = n - 1 - ahead;
        int count = values.Length;
        float[] result = new float[count];
        for (int i = 0; i < count; i++)
        {
            double sum = 0.0;
            for (int j = i - back; j <= i + ahead; j++)
                sum += values[(j % count + count) % count];
            result[i] = (float)(sum / n);
        }
        return result;
    }

    // ---------------------------------------------------------------
    // THE RIM
    // ---------------------------------------------------------------

    // Both eyes' plate openings made hers (above). Returns which vertices moved.
    private static bool[] RimToHers(Vector3[] positions, BaseMesh his, int[] hisEyes, BaseMesh her)
    {
        HashSet<int> hisEyeSet = hisEyes.ToHashSet();
        int[] hisSkin = SkinOnly(his, hisEyeSet);
        HashSet<int> herSkinSet = her.SectionTriangles[0].ToHashSet();
        HashSet<int> herEyeSet = her.SectionTriangles[1].Where(v => !herSkinSet.Contains(v)).ToHashSet();
        int[] herSkin = SkinOnly(her, herEyeSet);
        bool[] moved = new bool[positions.Length];
        foreach (float side in new[] { 1f, -1f })
        {
            Vector3[] q = Folded(positions, side);
            Vector3[] herFolded = Folded(her.Positions, side);
            bool[] once = RimOneEye(q, hisSkin, hisEyeSet, herFolded, herSkin, herEyeSet, side);
            for (int v = 0; v < positions.Length; v++)
            {
                if (!once[v])
                    continue;
                positions[v] = new Vector3(q[v].X, q[v].Y * side, q[v].Z);
                moved[v] = true;
            }
        }
        return moved;
    }

    // The +Y eye (folded) in place; returns which vertices moved.
    private static bool[] RimOneEye(Vector3[] pos, int[] skin, HashSet<int> eyes, Vector3[] her, int[] herSkin, HashSet<int> herEyes, float side)
    {
        int n = pos.Length;
        EyeFrame frame = EyeFrameOf(pos, skin.Distinct(), eyes);
        float[] rim = HerRimOutline(frame, her, herSkin, herEyes);
        int[] weld = WeldIds(pos);
        int[] hops = HopRings(pos, skin, weld, frame.Center, frame.Radius);

        // Welded: one representative each (the last, as the prototype's), its hop, polar place, depth.
        int nw = weld.Max() + 1;
        int[] rep = new int[nw];
        int[] whop = Enumerable.Repeat(-1, nw).ToArray();
        for (int v = 0; v < n; v++)
        {
            rep[weld[v]] = v;
            whop[weld[v]] = hops[v];
        }
        float[] wphi = new float[nw], wr = new float[nw], wh = new float[nw];
        Vector2[] wxy = new Vector2[nw];
        for (int w = 0; w < nw; w++)
        {
            (float x, float y, float h) = Across(frame, pos[rep[w]]);
            wxy[w] = new Vector2(x, y);
            wh[w] = h;
            wphi[w] = MathF.Atan2(x, y);
            wr[w] = MathF.Sqrt(x * x + y * y);
        }
        HashSet<(int, int)> pairSet = new HashSet<(int, int)>();
        for (int t = 0; t < skin.Length; t += 3)
        {
            for (int k = 0; k < 3; k++)
            {
                int u = weld[skin[t + k]], w = weld[skin[t + (k + 1) % 3]];
                if (u != w)
                    pairSet.Add((Math.Min(u, w), Math.Max(u, w)));
            }
        }

        // The lids' band: ring 1's outline.
        int[] ring1 = Enumerable.Range(0, nw).Where(w => whop[w] == 1).ToArray();
        PolarCurve r1 = new PolarCurve(ring1.Select(w => wphi[w]).ToArray(), ring1.Select(w => wr[w]).ToArray());
        Vector2 Direction(float phi) => new Vector2(MathF.Sin(phi), MathF.Cos(phi));

        bool[] inPlay = new bool[nw], pinned = new bool[nw];
        Vector2[] next = (Vector2[])wxy.Clone();
        int lifted = 0;
        for (int w = 0; w < nw; w++)
        {
            inPlay[w] = whop[w] >= 2 && whop[w] < SocketOuterHop && wr[w] < SocketOuterR && wh[w] > SocketFront;
            if (!inPlay[w])
                continue;
            if (whop[w] == 2 && wr[w] < r1.At(wphi[w]) + 0.1f)
            {
                // Under the lower lid (seen down the axis): just past the lids' band, not out to her
                // rim (out there they'd turn the lid's own triangles over).
                next[w] = Direction(wphi[w]) * (r1.At(wphi[w]) + SocketLift);
                pinned[w] = true;
                lifted++;
            }
            else if (whop[w] == 2)
            {
                next[w] = Direction(wphi[w]) * AtEven(rim, wphi[w]);
                pinned[w] = true;
            }
            else if (whop[w] == 3)
            {
                next[w] = Direction(wphi[w]) * (AtEven(rim, wphi[w]) + SocketPin3);
                pinned[w] = true;
            }
        }

        // The rest in play: Jacobi on the uniform Laplacian, each to its neighbors' mean.
        int[] free = Enumerable.Range(0, nw).Where(w => inPlay[w] && !pinned[w]).ToArray();
        List<int>[] neighbors = Enumerable.Range(0, nw).Select(_ => new List<int>()).ToArray();
        foreach ((int a, int b) in pairSet)
        {
            neighbors[a].Add(b);
            neighbors[b].Add(a);
        }
        Vector2[] mean = new Vector2[free.Length];
        for (int iteration = 0; iteration < SocketJacobi; iteration++)
        {
            for (int i = 0; i < free.Length; i++)
            {
                Vector2 sum = Vector2.Zero;
                foreach (int u in neighbors[free[i]])
                    sum += next[u];
                mean[i] = sum / Math.Max(neighbors[free[i]].Count, 1);
            }
            for (int i = 0; i < free.Length; i++)
                next[free[i]] = mean[i];
        }

        // Each moved vertex onto her nearest surface point.
        int[] herNear = herSkin.Chunk(3)
            .Where(t => Vector3.Distance((her[t[0]] + her[t[1]] + her[t[2]]) / 3f, frame.Center) < SocketSnapNear)
            .SelectMany(t => t).ToArray();
        (Vector3[] Center, float[] Radius) bounds = Bounds(her, herNear);
        int[] movers = Enumerable.Range(0, nw).Where(w => inPlay[w] && Vector2.Distance(next[w], wxy[w]) > 1e-3f).ToArray();
        Vector3[] delta = new Vector3[nw];
        float worst = 0f;
        foreach (int w in movers)
        {
            Vector3 at = frame.Center + wh[w] * frame.Axis + next[w].X * frame.Out + next[w].Y * frame.Up;
            (Vector3 onHer, _, _, _, _) = NearestOn(at, her, herNear, bounds, float.MaxValue);
            delta[w] = onHer - pos[rep[w]];
            worst = MathF.Max(worst, delta[w].Length());
        }
        Vector3[] was = (Vector3[])pos.Clone();
        bool[] moved = new bool[n];
        HashSet<int> moverSet = movers.ToHashSet();
        for (int v = 0; v < n; v++)
        {
            if (!moverSet.Contains(weld[v]))
                continue;
            pos[v] += delta[weld[v]];
            moved[v] = true;
        }
        // Folds: skin triangles turned more than 90 degrees.
        int flipped = skin.Chunk(3).Count(t => Vector3.Dot(
            Vector3.Cross(was[t[1]] - was[t[0]], was[t[2]] - was[t[0]]),
            Vector3.Cross(pos[t[1]] - pos[t[0]], pos[t[2]] - pos[t[0]])) < 0f);
        Console.WriteLine($"    eye rim ({(side > 0f ? "+Y" : "-Y")}): {movers.Length} welded vertices onto her rim ({lifted} lifted under the lid), "
            + $"moved up to {worst * 10f:0.0} mm; {flipped} triangles turned over.");
        return moved;
    }

    // Her rim's outline around his eye's axis, per degree from up: the smaller of her crease ellipse
    // and her ring 3, smoothed (both folded onto +Y).
    private static float[] HerRimOutline(EyeFrame frame, Vector3[] her, int[] herSkin, HashSet<int> herEyes)
    {
        (Vector3 center, float radius) = FitSphere(herEyes.Where(v => her[v].Y > 0f).Select(v => her[v]).ToArray());
        int[] hops = HopRings(her, herSkin, WeldIds(her), center, radius);
        List<float> phi = new List<float>(), r = new List<float>();
        for (int v = 0; v < her.Length; v++)
        {
            if (hops[v] != 3 || Vector3.Distance(her[v], frame.Center) >= SocketNear)
                continue;
            (float p, float rr) = Polar(frame, her[v]);
            phi.Add(p);
            r.Add(rr);
        }
        PolarCurve ring3 = new PolarCurve(phi, r);
        float[] azimuths = Enumerable.Range(0, 360).Select(d => d * MathF.PI / 180f).ToArray();
        float[] ring = CircularSmooth(azimuths.Select(ring3.At).ToArray(), SocketSmooth);
        double[] ellipse = HerCreaseEllipse(frame, her, herSkin, herEyes, azimuths);
        float[] smaller = azimuths.Select((a, i) => MathF.Min((float)EllipseRadius(ellipse, a), ring[i])).ToArray();
        return CircularSmooth(smaller, SocketSmooth);
    }

    // Her rim as one ellipse across his eye's axis (cx, cy, a, b, rotation): RANSAC over where rays
    // from the axis cross her crease edges, past her eyeball's reach.
    private static double[] HerCreaseEllipse(EyeFrame frame, Vector3[] her, int[] herSkin, HashSet<int> herEyes, float[] azimuths)
    {
        // Crease edges (welded): two triangles whose normals differ by more than SocketCreaseAngle.
        int[] weld = WeldIds(her);
        Dictionary<(int, int), (int A, int B, List<int> Triangles)> edges = new Dictionary<(int, int), (int, int, List<int>)>();
        Vector3[] normals = FaceNormals(her, herSkin);
        for (int t = 0; t < herSkin.Length / 3; t++)
        {
            for (int k = 0; k < 3; k++)
            {
                int a = herSkin[t * 3 + k], b = herSkin[t * 3 + (k + 1) % 3];
                (int, int) key = (Math.Min(weld[a], weld[b]), Math.Max(weld[a], weld[b]));
                if (!edges.TryGetValue(key, out (int A, int B, List<int> Triangles) edge))
                    edges[key] = edge = (a, b, new List<int>());
                edge.Triangles.Add(t);
            }
        }
        float cosine = MathF.Cos(SocketCreaseAngle * MathF.PI / 180f);
        List<(Vector2 A, Vector2 B)> creases = new List<(Vector2, Vector2)>();
        foreach ((int a, int b, List<int> triangles) in edges.Values)
        {
            if (triangles.Count != 2 || Vector3.Dot(normals[triangles[0]], normals[triangles[1]]) >= cosine)
                continue;
            (float ax, float ay, float ah) = Across(frame, her[a]);
            (float bx, float by, float bh) = Across(frame, her[b]);
            if (ah > SocketCreaseFront && bh > SocketCreaseFront)
                creases.Add((new Vector2(ax, ay), new Vector2(bx, by)));
        }

        // Her eyeball's reach per azimuth (within 15 degrees), seen down the axis.
        (float Phi, float R)[] ball = herEyes.Where(v => MathF.Sign(her[v].Y) == MathF.Sign(frame.Center.Y))
            .Select(v => Polar(frame, her[v])).ToArray();
        List<(double X, double Y, int Azimuth)> points = new List<(double, double, int)>();
        for (int i = 0; i < azimuths.Length; i++)
        {
            float th = azimuths[i];
            float reach = frame.Radius;
            bool any = false;
            foreach ((float p, float rr) in ball)
            {
                float off = MathF.Abs(MathF.Atan2(MathF.Sin(p - th), MathF.Cos(p - th)));
                if (off < 15f * MathF.PI / 180f)
                {
                    reach = any ? MathF.Max(reach, rr) : rr;
                    any = true;
                }
            }
            float rMin = reach + SocketCreaseGap;
            Vector2 d = new Vector2(MathF.Sin(th), MathF.Cos(th));
            foreach ((Vector2 a, Vector2 b) in creases)
            {
                Vector2 e = b - a;
                double den = -e.X * d.Y + e.Y * d.X;
                if (Math.Abs(den) <= 1e-10)
                    continue;
                double s = (a.X * d.Y - a.Y * d.X) / den;
                double t = (e.X * -a.Y + e.Y * a.X) / den;
                if (s >= 0.0 && s <= 1.0 && t > rMin && t < SocketCreaseMax)
                    points.Add((t * d.X, t * d.Y, i));
            }
        }

        // RANSAC: the ellipse through five crossings that the most azimuths have a crossing on.
        Random random = new Random(EllipseSeed);
        double[] best = null;
        int bestCount = -1;
        double[] Radii(double[] ellipse) => azimuths.Select(a => EllipseRadius(ellipse, a)).ToArray();
        for (int round = 0; round < EllipseRounds; round++)
        {
            int[] pick = new int[5];
            for (int k = 0; k < 5; k++)
            {
                int c;
                do
                    c = random.Next(points.Count);
                while (pick.Take(k).Contains(c));
                pick[k] = c;
            }
            double[] ellipse = FitConic(pick.Select(k => points[k]).ToArray());
            if (ellipse == null || Math.Max(ellipse[2], ellipse[3]) > EllipseMaxAxis || Math.Min(ellipse[2], ellipse[3]) < EllipseMinAxis)
                continue;
            double[] radii = Radii(ellipse);
            HashSet<int> inliers = new HashSet<int>();
            foreach ((double x, double y, int azimuth) in points)
            {
                if (Math.Abs(Math.Sqrt(x * x + y * y) - radii[azimuth]) < EllipseTolerance)
                    inliers.Add(azimuth);
            }
            if (inliers.Count > bestCount)
            {
                best = ellipse;
                bestCount = inliers.Count;
            }
        }
        if (best == null)
            throw new InvalidDataException("her eye rim: no ellipse fits her crease crossings");
        // Refit on the inliers.
        double[] bestRadii = Radii(best);
        double[] refit = FitConic(points.Where(p => Math.Abs(Math.Sqrt(p.X * p.X + p.Y * p.Y) - bestRadii[p.Azimuth]) < EllipseTolerance).ToArray());
        if (refit != null)
            best = refit;
        Console.WriteLine($"    her eye rim ellipse: center {best[0] * 10:0.0}, {best[1] * 10:0.0} mm, axes {best[2] * 10:0.0} x {best[3] * 10:0.0}, "
            + $"{best[4] * 180 / Math.PI:0} degrees; {bestCount} of {azimuths.Length} azimuths on it.");
        return best;
    }

    // The least-squares conic A x^2 + B xy + C y^2 + D x + E y = 1 through the points, as an ellipse
    // (cx, cy, a, b, rotation), or null when it isn't one.
    private static double[] FitConic((double X, double Y, int Azimuth)[] points)
    {
        double[,] m = new double[5, 5];
        double[] rhs = new double[5];
        foreach ((double x, double y, _) in points)
        {
            double[] row = [x * x, x * y, y * y, x, y];
            for (int i = 0; i < 5; i++)
            {
                rhs[i] += row[i];
                for (int j = 0; j < 5; j++)
                    m[i, j] += row[i] * row[j];
            }
        }
        double[] s = SolveDense(m, rhs);
        if (s == null)
            return null;
        (double a, double b, double c, double d, double e) = (s[0], s[1], s[2], s[3], s[4]);
        double den = b * b - 4.0 * a * c;
        if (den >= 0.0)
            return null;
        double cx = (2.0 * c * d - b * e) / den;
        double cy = (2.0 * a * e - b * d) / den;
        double rotation = 0.5 * Math.Atan2(b, a - c);
        double cos = Math.Cos(rotation), sin = Math.Sin(rotation);
        double ap = a * cos * cos + b * cos * sin + c * sin * sin;
        double cp = a * sin * sin - b * cos * sin + c * cos * cos;
        double fp = -1.0 + a * cx * cx + b * cx * cy + c * cy * cy + d * cx + e * cy;
        if (ap * fp >= 0.0 || cp * fp >= 0.0)
            return null;
        return [cx, cy, Math.Sqrt(-fp / ap), Math.Sqrt(-fp / cp), rotation];
    }

    // How far along a ray from the axis (azimuth from up) it meets the ellipse (the far root).
    private static double EllipseRadius(double[] ellipse, double azimuth)
    {
        (double cx, double cy, double a, double b, double rotation) = (ellipse[0], ellipse[1], ellipse[2], ellipse[3], ellipse[4]);
        double cos = Math.Cos(rotation), sin = Math.Sin(rotation);
        double dx = Math.Sin(azimuth), dy = Math.Cos(azimuth);
        // Into the ellipse's own axes: R = [[c, s], [-s, c]].
        double ox = cos * -cx + sin * -cy, oy = -sin * -cx + cos * -cy;
        double ex = cos * dx + sin * dy, ey = -sin * dx + cos * dy;
        double qa = ex * ex / (a * a) + ey * ey / (b * b);
        double qb = 2.0 * (ox * ex / (a * a) + oy * ey / (b * b));
        double qc = ox * ox / (a * a) + oy * oy / (b * b) - 1.0;
        double disc = Math.Max(qb * qb - 4.0 * qa * qc, 0.0);
        return (-qb + Math.Sqrt(disc)) / (2.0 * qa);
    }

    // A small dense system by Gaussian elimination with partial pivoting (null when singular).
    private static double[] SolveDense(double[,] matrix, double[] rhs)
    {
        int n = rhs.Length;
        double[,] a = (double[,])matrix.Clone();
        double[] b = (double[])rhs.Clone();
        for (int col = 0; col < n; col++)
        {
            int pivot = Enumerable.Range(col, n - col).MaxBy(r => Math.Abs(a[r, col]));
            if (Math.Abs(a[pivot, col]) < 1e-300)
                return null;
            for (int j = 0; j < n; j++)
                (a[col, j], a[pivot, j]) = (a[pivot, j], a[col, j]);
            (b[col], b[pivot]) = (b[pivot], b[col]);
            for (int r = col + 1; r < n; r++)
            {
                double f = a[r, col] / a[col, col];
                for (int j = col; j < n; j++)
                    a[r, j] -= f * a[col, j];
                b[r] -= f * b[col];
            }
        }
        double[] x = new double[n];
        for (int r = n - 1; r >= 0; r--)
        {
            double sum = b[r];
            for (int j = r + 1; j < n; j++)
                sum -= a[r, j] * x[j];
            x[r] = sum / a[r, r];
        }
        return x;
    }

    // ---------------------------------------------------------------
    // THE FLOOR
    // ---------------------------------------------------------------

    // Her socket skin on the lids and floor: per vertex her head texture's UV and a flag (0 off the
    // floor, 1 on it, 2 on its outer edge, ring FloorOut). A triangle is the floor's when all three
    // of its vertices are and one isn't on the edge. before: the fitted head before RimToHers;
    // after: after it. lineWidths: per side (+Y, -Y) her painted lid line's width per 4 degrees.
    private static (Vector2[] Uvs, byte[] Flags) SocketFloor(Vector3[] before, Vector3[] after, BaseMesh his, int[] hisEyes, BaseMesh her,
        float[][] lineWidths)
    {
        int n = before.Length;
        HashSet<int> eyeSet = hisEyes.ToHashSet();
        int[] all = his.SectionTriangles.SelectMany(t => t).ToArray();
        int[] skin = SkinOnly(his, eyeSet);
        int[] island = Islands(skin, n);
        HashSet<int> herSkinSet = her.SectionTriangles[0].ToHashSet();
        HashSet<int> herEyes = her.SectionTriangles[1].Where(v => !herSkinSet.Contains(v)).ToHashSet();
        int[] herAll = her.SectionTriangles.SelectMany(t => t).ToArray();
        int[] herSkin = SkinOnly(her, herEyes);
        int[] herIsland = Islands(herSkin, her.Positions.Length);
        Vector2[] uvs = new Vector2[n];
        byte[] flags = new byte[n];
        float[] lineAzimuths = Enumerable.Range(0, 90).Select(i => i * 4f * MathF.PI / 180f).ToArray();

        for (int s = 0; s < 2; s++)
        {
            float side = s == 0 ? 1f : -1f;
            Vector3[] b = Folded(before, side), a = Folded(after, side), h = Folded(her.Positions, side);
            EyeFrame frame = EyeFrameOf(b, skin.Distinct(), hisEyes);
            int[] hops = HopRings(b, skin, WeldIds(b), frame.Center, frame.Radius);

            // Ours: the lid island near the eye (the islands holding the lid margin).
            bool[] near = Enumerable.Range(0, n).Select(v => Vector3.Distance(b[v], frame.Center) < FloorNear && !eyeSet.Contains(v) && hops[v] >= 0).ToArray();
            HashSet<int> lidIslands = Enumerable.Range(0, n).Where(v => near[v] && hops[v] == 0).Select(v => island[v]).ToHashSet();
            bool[] lid = Enumerable.Range(0, n).Select(v => near[v] && lidIslands.Contains(island[v])).ToArray();
            int[] idx = Enumerable.Range(0, n).Where(v => lid[v] && hops[v] <= FloorOut).ToArray();
            int[] floorTriangles = skin.Chunk(3).Where(t => t.All(v => lid[v] && hops[v] <= FloorOut) && t.Any(v => hops[v] < FloorOut))
                .SelectMany(t => t).ToArray();

            // Hers, the same, around her own eyeball.
            (Vector3 hc, float hr) = FitSphere(herEyes.Where(v => h[v].Y > 0f).Select(v => h[v]).ToArray());
            int[] herHops = HopRings(h, herSkin, WeldIds(h), hc, hr);
            bool[] herNear = Enumerable.Range(0, h.Length).Select(v => Vector3.Distance(h[v], hc) < FloorNear && !herEyes.Contains(v) && herHops[v] >= 0).ToArray();
            HashSet<int> herLidIslands = Enumerable.Range(0, h.Length).Where(v => herNear[v] && herHops[v] == 0).Select(v => herIsland[v]).ToHashSet();
            bool[] herLid = Enumerable.Range(0, h.Length).Select(v => herNear[v] && herLidIslands.Contains(herIsland[v])).ToArray();
            int[] herTri = herSkin.Chunk(3).Where(t => t.All(v => herLid[v])).SelectMany(t => t).ToArray();

            // Each visible eye opening (where the eyeball stops showing down the axis), and its center.
            float[] ours = EyeEdge(a, all, eyeSet, frame, lineAzimuths);
            float[] hers = EyeEdge(h, herAll, herEyes, frame, lineAzimuths);
            Vector2 co = OutlineCentroid(lineAzimuths, ours), ch = OutlineCentroid(lineAzimuths, hers);
            (float Phi, float R) Rebase(float phi, float r, Vector2 c)
            {
                float x = MathF.Sin(phi) * r - c.X, y = MathF.Cos(phi) * r - c.Y;
                return (MathF.Atan2(x, y), MathF.Sqrt(x * x + y * y));
            }
            PolarCurve Curve(IEnumerable<(float Phi, float R)> points)
            {
                (float Phi, float R)[] list = points.ToArray();
                return new PolarCurve(list.Select(p => p.Phi).ToArray(), list.Select(p => p.R).ToArray());
            }
            PolarCurve oR0 = Curve(lineAzimuths.Select((az, i) => Rebase(az, ours[i], co)));
            PolarCurve hR0 = Curve(lineAzimuths.Select((az, i) => Rebase(az, hers[i], ch)));
            (float Phi, float R)[] ourPolar = a.Select(p => Polar(frame, p)).Select(p => Rebase(p.Phi, p.R, co)).ToArray();
            (float Phi, float R)[] herPolar = h.Select(p => Polar(frame, p)).Select(p => Rebase(p.Phi, p.R, ch)).ToArray();
            (float X, float Y, float H)[] ourAcross = a.Select(p => Across(frame, p)).ToArray();
            (float X, float Y, float H)[] herAcross = h.Select(p => Across(frame, p)).ToArray();

            // Her painted lid line's outer edge: her opening plus the line's width (from the manifest).
            float[] line = lineWidths[s];
            float HerLine(float phi) => hR0.At(phi) + MathF.Max(AtEven(line, phi), FloorLineMin);

            // The outer knots, exact: walking out across each surface, the last radius still on it.
            float[] ourEdge = ExitRadii(ourAcross, floorTriangles, co, lineAzimuths, az => oR0.At(az) + 0.05f);
            float[] herEdge = ExitRadii(herAcross, herTri, ch, lineAzimuths, HerLine);
            float OurOuter(float phi) => AtEven(ourEdge, phi);
            float HerOuter(float phi) => AtEven(herEdge, phi) - FloorInset;

            // Her island warped onto ours: her opening onto ours, her line's outer edge onto ours plus
            // the line's own width (scaled by the openings' ratio, at most FloorLineMax of our band),
            // her island's (inset) edge onto our ring FloorOut; depth kept.
            (float X, float Y, float H)[] warped = (ValueTuple<float, float, float>[])herAcross.Clone();
            foreach (int v in herTri.Distinct())
            {
                (float phi, float rr) = herPolar[v];
                float hr0 = hR0.At(phi), hr1 = HerOuter(phi), or0 = oR0.At(phi), or1 = OurOuter(phi);
                float hrl = MathF.Min(HerLine(phi), hr0 + 0.8f * (hr1 - hr0));
                float orl = MathF.Min(or0 + (hrl - hr0) * or0 / MathF.Max(hr0, 0.01f), or0 + FloorLineMax * (or1 - or0));
                float newR;
                if (rr <= hr0)
                    newR = rr * or0 / MathF.Max(hr0, 0.01f);
                else if (rr <= hrl)
                    newR = or0 + Math.Clamp((rr - hr0) / MathF.Max(hrl - hr0, 0.001f), 0f, 1f) * (orl - or0);
                else
                {
                    float tOut = MathF.Max((rr - hrl) / MathF.Max(hr1 - hrl, 0.01f), 0f);
                    newR = tOut <= 1f ? orl + tOut * (or1 - orl) : rr + (or1 - hr1);
                }
                warped[v] = (co.X + MathF.Sin(phi) * newR, co.Y + MathF.Cos(phi) * newR, herAcross[v].H);
            }

            // Each of our floor's vertices: her UV where it sits on the warped island, down the axis.
            int off = 0;
            foreach (int v in idx)
            {
                (int k, Vector3 weights, float miss) = LookupDown(warped, herTri, ourAcross[v].X, ourAcross[v].Y);
                if (miss > 0f)
                {
                    // Off the warped island (the steep wall under the brow is nearly edge-on down
                    // the axis): back along its azimuth from our outer knot until it lands on it.
                    off++;
                    (float phi, float rr) = ourPolar[v];
                    for (int step = 0; step < 30; step++)
                    {
                        float back = MathF.Min(rr, OurOuter(phi)) - step * FloorStep;
                        (int k2, Vector3 w2, float m2) = LookupDown(warped, herTri, co.X + MathF.Sin(phi) * back, co.Y + MathF.Cos(phi) * back);
                        if (m2 == 0f)
                        {
                            (k, weights) = (k2, w2);
                            break;
                        }
                    }
                }
                uvs[v] = her.Uvs[herTri[k * 3]] * weights.X + her.Uvs[herTri[k * 3 + 1]] * weights.Y + her.Uvs[herTri[k * 3 + 2]] * weights.Z;
                flags[v] = (byte)(hops[v] == FloorOut ? 2 : 1);
            }
            Console.WriteLine($"    socket floor ({(side > 0f ? "+Y" : "-Y")}): {idx.Length} vertices, {floorTriangles.Length / 3} triangles; "
                + $"opening centers ours {co.X * 10f:0.0}, {co.Y * 10f:0.0} mm, hers {ch.X * 10f:0.0}, {ch.Y * 10f:0.0}; {off} pulled back onto her island.");
        }

        // Each floor vertex's seam twins (other islands' copies at its position) take its flag and
        // UV: LE3's re-unwrapped turian lists the same vertices split at other seams, and through
        // the variant map some of its floor vertices land on a twin outside the lid island, which
        // left 54 of the 280 floor triangles to his skin. With the twins flagged, every layout gets
        // the same 282 (one more per eye: a skin triangle at the corner whose corners all lie on it).
        int[] weld = WeldIds(his.Positions);
        Dictionary<int, int> flaggedAt = new Dictionary<int, int>();
        for (int v = 0; v < n; v++)
        {
            if (flags[v] > 0)
                flaggedAt.TryAdd(weld[v], v);
        }
        int twins = 0;
        for (int v = 0; v < n; v++)
        {
            if (flags[v] == 0 && flaggedAt.TryGetValue(weld[v], out int twin))
            {
                flags[v] = flags[twin];
                uvs[v] = uvs[twin];
                twins++;
            }
        }
        Console.WriteLine($"    socket floor: {twins} seam twins flagged.");
        return (uvs, flags);
    }

    // UV islands: the triangles' connected components over shared vertex indices (the mesh splits
    // vertices at seams). Per vertex, its island's id.
    private static int[] Islands(int[] triangles, int count)
    {
        int[] parent = Enumerable.Range(0, count).ToArray();
        int Find(int i)
        {
            while (parent[i] != i)
            {
                parent[i] = parent[parent[i]];
                i = parent[i];
            }
            return i;
        }
        for (int t = 0; t < triangles.Length; t += 3)
        {
            for (int k = 0; k < 2; k++)
            {
                int u = Find(triangles[t + k]), w = Find(triangles[t + k + 1]);
                if (u != w)
                    parent[u] = w;
            }
        }
        return Enumerable.Range(0, count).Select(Find).ToArray();
    }

    // Per azimuth, how far the eyeball shows down the axis: a depth image of the triangles near the
    // eye (front-most wins), then walking out from the axis, just past the last eyeball pixel.
    private static float[] EyeEdge(Vector3[] positions, int[] triangles, HashSet<int> eyes, EyeFrame frame, float[] azimuths)
    {
        int px = FloorPixels;
        float scale = px / (2f * FloorHalf);
        double[] depth = Enumerable.Repeat(double.NegativeInfinity, px * px).ToArray();
        bool[] eye = new bool[px * px];
        for (int t = 0; t < triangles.Length; t += 3)
        {
            int[] tri = [triangles[t], triangles[t + 1], triangles[t + 2]];
            if (Vector3.Distance((positions[tri[0]] + positions[tri[1]] + positions[tri[2]]) / 3f, frame.Center) >= 6f)
                continue;
            double[] xs = new double[3], ys = new double[3], hs = new double[3];
            for (int k = 0; k < 3; k++)
            {
                (float x, float y, float h) = Across(frame, positions[tri[k]]);
                xs[k] = (x / FloorHalf + 1.0) / 2.0 * px;
                ys[k] = (1.0 - (y / FloorHalf + 1.0) / 2.0) * px;
                hs[k] = h;
            }
            int x0 = Math.Max((int)Math.Floor(xs.Min()), 0), x1 = Math.Min((int)Math.Ceiling(xs.Max()), px - 1);
            int y0 = Math.Max((int)Math.Floor(ys.Min()), 0), y1 = Math.Min((int)Math.Ceiling(ys.Max()), px - 1);
            double den = (ys[1] - ys[2]) * (xs[0] - xs[2]) + (xs[2] - xs[1]) * (ys[0] - ys[2]);
            if (x0 > x1 || y0 > y1 || Math.Abs(den) < 1e-9)
                continue;
            bool isEye = tri.All(eyes.Contains);
            for (int gy = y0; gy <= y1; gy++)
            {
                for (int gx = x0; gx <= x1; gx++)
                {
                    double l1 = ((ys[1] - ys[2]) * (gx - xs[2]) + (xs[2] - xs[1]) * (gy - ys[2])) / den;
                    double l2 = ((ys[2] - ys[0]) * (gx - xs[2]) + (xs[0] - xs[2]) * (gy - ys[2])) / den;
                    double l3 = 1.0 - l1 - l2;
                    if (l1 < -1e-6 || l2 < -1e-6 || l3 < -1e-6)
                        continue;
                    double h = l1 * hs[0] + l2 * hs[1] + l3 * hs[2];
                    if (h <= depth[gy * px + gx])
                        continue;
                    depth[gy * px + gx] = h;
                    eye[gy * px + gx] = isEye;
                }
            }
        }
        // 0.1 mm steps out to 25 mm.
        int steps = 250;
        float[] result = new float[azimuths.Length];
        for (int i = 0; i < azimuths.Length; i++)
        {
            int last = -1;
            for (int k = 0; k < steps; k++)
            {
                float r = k * FloorStep;
                int xi = Math.Clamp((int)Math.Round(px / 2.0 + MathF.Sin(azimuths[i]) * r * scale), 0, px - 1);
                int yi = Math.Clamp((int)Math.Round(px / 2.0 - MathF.Cos(azimuths[i]) * r * scale), 0, px - 1);
                if (eye[yi * px + xi])
                    last = k;
            }
            result[i] = Math.Min(last + 1, steps - 1) * FloorStep;
        }
        return result;
    }

    // An outline's area centroid across the axis (its points by azimuth, in order).
    private static Vector2 OutlineCentroid(float[] azimuths, float[] radii)
    {
        int n = azimuths.Length;
        double area = 0.0, cx = 0.0, cy = 0.0;
        for (int i = 0; i < n; i++)
        {
            int j = (i + 1) % n;
            double x = Math.Sin(azimuths[i]) * radii[i], y = Math.Cos(azimuths[i]) * radii[i];
            double x2 = Math.Sin(azimuths[j]) * radii[j], y2 = Math.Cos(azimuths[j]) * radii[j];
            double cross = x * y2 - x2 * y;
            area += cross;
            cx += (x + x2) * cross;
            cy += (y + y2) * cross;
        }
        area /= 2.0;
        return new Vector2((float)(cx / (6.0 * area)), (float)(cy / (6.0 * area)));
    }

    // Down the axis on these triangles (positions across the axis and depth): the front-most one
    // under (x, y), its weights, and 0; past their edge, the nearest one by center, its weights
    // clamped, and how far off.
    private static (int Triangle, Vector3 Weights, float Miss) LookupDown((float X, float Y, float H)[] at, int[] triangles, float x, float y)
    {
        int best = -1;
        Vector3 bestWeights = Vector3.Zero;
        double bestDepth = double.NegativeInfinity;
        int nearest = -1;
        double nearestDistance = double.MaxValue;
        Vector3 nearestWeights = Vector3.Zero;
        for (int t = 0; t < triangles.Length / 3; t++)
        {
            (float ax, float ay, float ah) = at[triangles[t * 3]];
            (float bx, float by, float bh) = at[triangles[t * 3 + 1]];
            (float cx, float cy, float chh) = at[triangles[t * 3 + 2]];
            double den = (double)(by - cy) * (ax - cx) + (double)(cx - bx) * (ay - cy);
            bool ok = Math.Abs(den) > 1e-10;
            double l1 = ok ? ((by - cy) * (double)(x - cx) + (cx - bx) * (double)(y - cy)) / den : 0.0;
            double l2 = ok ? ((cy - ay) * (double)(x - cx) + (ax - cx) * (double)(y - cy)) / den : 0.0;
            double l3 = 1.0 - l1 - l2;
            if (ok && l1 >= -1e-9 && l2 >= -1e-9 && l3 >= -1e-9)
            {
                double depth = l1 * ah + l2 * bh + l3 * chh;
                if (depth > bestDepth)
                {
                    bestDepth = depth;
                    best = t;
                    bestWeights = new Vector3((float)l1, (float)l2, (float)l3);
                }
            }
            double d = Math.Sqrt(Math.Pow((ax + bx + cx) / 3.0 - x, 2) + Math.Pow((ay + by + cy) / 3.0 - y, 2));
            if (d < nearestDistance)
            {
                nearestDistance = d;
                nearest = t;
                Vector3 w = Vector3.Max(new Vector3((float)l1, (float)l2, (float)l3), Vector3.Zero);
                nearestWeights = w / MathF.Max(w.X + w.Y + w.Z, 1e-12f);
            }
        }
        return best >= 0 ? (best, bestWeights, 0f) : (nearest, nearestWeights, (float)nearestDistance);
    }

    // Per azimuth about c, walking out from from(azimuth): the last radius still on the triangles.
    private static float[] ExitRadii((float X, float Y, float H)[] at, int[] triangles, Vector2 c, float[] azimuths, Func<float, float> from)
    {
        float[] result = new float[azimuths.Length];
        Parallel.For(0, azimuths.Length, ParallelLimits.Options, i =>
        {
            float az = azimuths[i];
            float start = from(az);
            float last = start;
            bool seen = false;
            for (int k = 0; k < 300; k++)
            {
                float r = start + k * FloorStep;
                float miss = LookupDown(at, triangles, c.X + MathF.Sin(az) * r, c.Y + MathF.Cos(az) * r).Miss;
                if (miss == 0f)
                {
                    last = r;
                    seen = true;
                }
                else if (seen && r - last > 0.05f)
                    break;
            }
            result[i] = last;
        });
        return result;
    }
}
