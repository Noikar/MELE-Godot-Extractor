using System.Diagnostics;
using System.Numerics;

namespace LexExport;

// The male canonical head fitted onto another sex's base head (the female turian, Nyreen), so she
// can be drawn as a male head of her shape and wear every male skin in its own layout
// (.claude/rules/characters.md, "Other sexes"). The faces command writes the result beside the faces file
// (FaceSexFile.cs).
//
// The method is embedded deformation (Sumner, Schmid and Pauly 2007):
//   - Nodes: farthest-point samples of his skin about FitNodeSpacing apart on one side, mirrored.
//     Each has an affine transform (A, t); a vertex blends its FitNodesPerVertex nearest nodes
//     with Sumner's weights (1 - d / d_next)^2, so x = sum w_j (A_j (v - g_j) + g_j + t_j).
//   - Stiffness: each node's transform of a neighbor's position matches the neighbor's own (nodes
//     that share a vertex are neighbors), plus a little smoothness of the affine parts.
//   - Start: the deformation that carries his face bones onto hers (bones he shares with her
//     that skin his head, as soft guides, FitGuideWeight), solved with stiffness alone. Moving
//     each bone's vertices with it (the old alignment's rule in reverse) flipped 271 triangles (brows,
//     lids, lips) that the stiffness then kept. The guides stay on, fading with the stiffness.
//   - Data, both ways: his skin vertices toward her nearest surface point, and her skin vertices
//     pulling the nearest point of his (FitReverse), only where the normals agree and within the
//     round's reach. The mouths' insides, the necks, and her cheek spurs take no part; his neck is
//     held where it starts (her hood hides all of her neck but a strip in front, which pulled his
//     whole neck into a spike under the chin).
//   - Rounds of falling stiffness and reach (FitSchedule), the nearest points found again each
//     time. After each round, a triangle folded over or squeezed under FitFoldArea of its rest
//     area turns off the pull on its vertices, and the round runs again.
//   - Then the displacement averaged with its mirror (her mesh isn't exactly symmetric) and each
//     eyeball moved whole where its lid ring puts it.
//   - Then her eye openings: his lids slid over his eyeballs to her outline (AlmondEyes). The
//     nodes are too far apart to carry an outline that small, and his round openings stayed.
//
// The unknowns separate by coordinate: each node has four per coordinate (a row of A and that
// coordinate of t), and every row's coefficients are the same for x, y and z, so one sparse
// normal matrix serves all three, solved by conjugate gradient.
//
//   - Her face bones: each bone that skins his head, where the deformation puts it (averaged with
//     its mirror), and those inside an eyeball moved with it (the eyes, and the lids that turn
//     about it), so every pivot sits where the fitted skin is.
public static partial class FacesCommand
{
    // UE units (centimeters) between nodes, and the nodes each vertex blends.
    private const float FitNodeSpacing = 1.2f;
    private const int FitNodesPerVertex = 4;
    // Stiffness and reach (UE units) per round; each round re-finds the nearest points this often.
    private static readonly (float Stiffness, float Reach)[] FitSchedule =
        [(100f, 10f), (30f, 8f), (10f, 6f), (3f, 4f), (1f, 3f), (0.3f, 2f)];
    private const int FitSolvesPerRound = 4;
    // Normals must agree this much (cosine) for a pull.
    private const float FitAgree = 0.3f;
    // Her vertices' pull on his surface, against his on hers.
    private const float FitReverse = 0.5f;
    // The affine parts' smoothness (0.01 in meters is 1 in UE units: it weighs a unitless
    // difference against lengths squared).
    private const double FitAffineSmooth = 1.0;
    // Keeps the solve definite where nothing pulls.
    private const double FitDamping = 1e-4;
    // A triangle under this share of its rest area (or flipped) is folded.
    private const float FitFoldArea = 0.15f;
    private const int FitFoldReruns = 3;
    // His skin within this of an eyeball's vertices is its lid ring (UE units; face_regions.json's
    // turian "eyeballs" "ring", 3 mm).
    private const float FitLidRing = 0.3f;

    // The eye outline: azimuths sampled around the eye's axis, the angle step (degrees), and how
    // far from the eyeball's center a ray may meet a lid (UE units). Rays start counting at
    // OutlineFrom x the radius: the socket's wall passes right behind the eyeball's cap.
    private const int OutlineAzimuths = 36;
    private const float OutlineStep = 0.5f;
    private const float OutlineReach = 2f;
    private const float OutlineFrom = 0.7f;
    // Skin this near the eyeball's surface is its rim, whose mean direction is the eye's axis.
    private const float OutlineRim = 0.3f;
    // How far toward her outline his lids go (1: all the way; almond
    // eyes, as Vetra's and Sid's in Andromeda), how far past the lid margin the move fades
    // out (degrees), and from where to where beyond the eyeball's surface it fades (UE units).
    private const float AlmondStrength = 1f;
    private const float AlmondBand = 35f;
    private const float AlmondNear = 0.6f;
    private const float AlmondFar = 1.2f;
    // Her outline widened toward the corners, by this share at the inner and outer corners and
    // none at the top and bottom (sin^2 of the azimuth): her own read still too round on his
    // face.
    private const float AlmondWiden = 0.2f;
    private static readonly string[] NeckBones = ["Chest2", "Neck", "Neck1"];

    // The bone guides' weight at stiffness 100 (they fade with it), and the start's stiffness.
    private const double FitGuideWeight = 50.0;
    private const float FitGuideStiffness = 10f;

    private const byte FlagInside = 1, FlagNeck = 2, FlagFolded = 4;

    // Bones that stay where they are on every head: the body's (the neck carries the head) and the
    // head's root.
    private static readonly string[] FitKeptBones = ["Head", "Chest2", "Neck", "Neck1"];

    // The fit: his vertices drawn as her (UE space, canonical order), the same before the almond
    // eyes, and her face bones' local rest positions (canonical bone index -> UE local).
    private sealed class SexFit
    {
        public Vector3[] Fitted;
        public Vector3[] BeforeAlmond;
        public Dictionary<int, Vector3> BoneLocal;
        public int[] Eyes;
        // Her socket skin on the lids and floor (SocketFloor): her head texture's UV per vertex, and
        // 0 off the floor, 1 on it, 2 on its outer edge.
        public Vector2[] FloorUvs;
        public byte[] FloorFlags;
        // Nyreen's mandible plate, worn over his pressed one (FaceSexPlate.cs).
        public HerPlate Plate;
    }

    // One least-squares row of the fit: a point's coordinate as a blend of node parameters.
    // Per node, four coefficients (on its A row's three entries and its t), plus a constant.
    private readonly struct FitRow(int[] nodes, double[] coefficients, Vector3 constant)
    {
        public readonly int[] Nodes = nodes;
        public readonly double[] Coefficients = coefficients;
        public readonly Vector3 Constant = constant;
    }

    private static SexFit FitSex(SexBase sex, BaseMesh canonical)
    {
        Stopwatch clock = Stopwatch.StartNew();
        BaseMesh his = canonical;
        BaseMesh her = sex.Mesh;
        Console.WriteLine($"  fitting {his.Key} onto {her.Key}:");
        Vector3[] rest = his.Positions;
        int n = rest.Length;
        int[] hisSkin = his.SectionTriangles[0];
        int[] herSkin = her.SectionTriangles[0];
        int[] skinVertices = hisSkin.Distinct().Order().ToArray();

        // What takes no part: the mouths' insides, the necks, her spurs.
        bool[] hisInside = InsideTriangles(his, sex.InsideMale, "his");
        bool[] herInside = InsideTriangles(her, sex.InsideFemale, "her");
        float[] hisNeck = NeckWeights(his);
        float[] herNeck = NeckWeights(her);
        SpurFrame spur = SpurFrame.Build(sex);
        byte[] flags = new byte[n];
        for (int t = 0; t < hisSkin.Length / 3; t++)
        {
            if (hisInside[t])
            {
                for (int k = 0; k < 3; k++)
                    flags[hisSkin[t * 3 + k]] |= FlagInside;
            }
        }
        for (int v = 0; v < n; v++)
        {
            if (hisNeck[v] > 0f)
                flags[v] |= FlagNeck;
        }
        bool[] herOut = new bool[her.Positions.Length];
        int[] herKeep = Enumerable.Range(0, herSkin.Length / 3).Where(t =>
        {
            int a = herSkin[t * 3], b = herSkin[t * 3 + 1], c = herSkin[t * 3 + 2];
            bool onSpur = spur != null && spur.OnHerSpur(t, (her.Positions[a] + her.Positions[b] + her.Positions[c]) / 3f);
            bool drop = herInside[t] || onSpur || herNeck[a] > 0f || herNeck[b] > 0f || herNeck[c] > 0f;
            for (int k = 0; k < 3; k++)
            {
                int v = herSkin[t * 3 + k];
                if (herInside[t] || herNeck[v] > 0f || (spur != null && spur.OnHerSpur(t, her.Positions[v])))
                    herOut[v] = true;
            }
            return !drop;
        }).ToArray();
        int[] herTargets = herKeep.SelectMany(t => new[] { herSkin[t * 3], herSkin[t * 3 + 1], herSkin[t * 3 + 2] }).ToArray();
        int[] herPulling = herSkin.Distinct().Where(v => !herOut[v]).Order().ToArray();
        Vector3[] herNormals = VertexNormals(her.Positions, herSkin);
        Vector3[] herTargetNormals = FaceNormals(her.Positions, herTargets);
        (Vector3[] Center, float[] Radius) herBounds = Bounds(her.Positions, herTargets);
        Console.WriteLine($"    {skinVertices.Count(v => flags[v] == 0)} of his {skinVertices.Length} skin vertices pull, "
            + $"{flags.Count(f => (f & FlagNeck) != 0)} neck vertices held; {herPulling.Length} of hers pull, "
            + $"{herTargets.Length / 3} of her {herSkin.Length / 3} triangles take his.");

        // Mirror pairs (UE Y is sideways).
        int[] mirror = new int[n];
        Parallel.For(0, n, ParallelLimits.Options, v =>
        {
            Vector3 mirrored = new Vector3(his.Positions[v].X, -his.Positions[v].Y, his.Positions[v].Z);
            int best = 0;
            float bestDistance = float.MaxValue;
            for (int u = 0; u < n; u++)
            {
                float d = Vector3.DistanceSquared(mirrored, his.Positions[u]);
                if (d < bestDistance)
                {
                    bestDistance = d;
                    best = u;
                }
            }
            mirror[v] = best;
        });

        // Nodes: farthest-point samples of one side of his skin, mirrored.
        int[] half = skinVertices.Where(v => rest[v].Y >= -0.01f).ToArray();
        List<int> chosen = new List<int> { half.MaxBy(v => rest[v].X) };
        float[] gap = half.Select(v => Vector3.Distance(rest[v], rest[chosen[0]])).ToArray();
        while (true)
        {
            int far = Enumerable.Range(0, half.Length).MaxBy(i => gap[i]);
            if (gap[far] <= FitNodeSpacing)
                break;
            chosen.Add(half[far]);
            for (int i = 0; i < half.Length; i++)
                gap[i] = MathF.Min(gap[i], Vector3.Distance(rest[half[i]], rest[half[far]]));
        }
        int[] nodeVertices = chosen.Concat(chosen.Select(v => mirror[v])).Distinct().Order().ToArray();
        Vector3[] g = nodeVertices.Select(v => rest[v]).ToArray();
        int m = g.Length;

        // Each vertex's row: its nodes, weights, and offsets from them.
        FitRow[] basis = new FitRow[n];
        Parallel.For(0, n, ParallelLimits.Options, v => basis[v] = FitBasis(rest[v], g));

        // The bone guides: each bone he shares with her that skins his head, where it is on his
        // skeleton, toward where it is on hers.
        Vector3[] hisBones = WorldPositions(his, his.BoneLocal);
        Vector3[] herBones = WorldPositions(her, her.BoneLocal);
        Dictionary<string, int> herIndex = BoneIndex(her);
        HashSet<int> skinning = his.Influences.SelectMany(i => i.Where(x => x.Weight > 0f).Select(x => x.Bone)).ToHashSet();
        (FitRow Row, Vector3 Target)[] guides = skinning
            .Where(b => herIndex.ContainsKey(his.BoneNames[b]))
            .Select(b => (FitBasis(hisBones[b], g), herBones[herIndex[his.BoneNames[b]]]))
            .ToArray();

        // Stiffness: neighbors are nodes that share a vertex.
        HashSet<(int, int)> pairs = new HashSet<(int, int)>();
        foreach (int[] nodes in basis.Select(r => r.Nodes))
        {
            foreach (int a in nodes)
            {
                foreach (int b in nodes)
                {
                    if (a < b)
                        pairs.Add((a, b));
                }
            }
        }
        FitSystem stiffness = new FitSystem(m);
        foreach ((int a, int b) in pairs)
        {
            foreach ((int from, int to) in new[] { (a, b), (b, a) })
            {
                // A_from (g_to - g_from) + t_from - t_to = g_to - g_from.
                Vector3 d = g[to] - g[from];
                stiffness.Add(new FitRow([from, to], [d.X, d.Y, d.Z, 1.0, 0.0, 0.0, 0.0, -1.0], Vector3.Zero), d, 1.0);
            }
            for (int q = 0; q < 3; q++)
            {
                double[] coefficients = new double[8];
                coefficients[q] = 1.0;
                coefficients[4 + q] = -1.0;
                stiffness.Add(new FitRow([a, b], coefficients, Vector3.Zero), Vector3.Zero, FitAffineSmooth * FitAffineSmooth);
            }
        }
        Console.WriteLine($"    {m} nodes, {pairs.Count} neighbor pairs, {guides.Length} bone guides.");

        // Every node the identity, then the start: the bone guides with stiffness alone (his neck
        // held as in every round).
        double[][] parameters = new double[3][];
        for (int c = 0; c < 3; c++)
        {
            parameters[c] = new double[4 * m];
            for (int j = 0; j < m; j++)
                parameters[c][4 * j + c] = 1.0;
        }
        void AddHeld(FitSystem system, double guideWeight)
        {
            foreach ((FitRow row, Vector3 target) in guides)
                system.Add(row, target, guideWeight);
            for (int v = 0; v < n; v++)
            {
                if (hisNeck[v] > 0f)
                    system.Add(basis[v], rest[v], hisNeck[v]);
            }
        }
        FitSystem first = new FitSystem(m);
        AddHeld(first, FitGuideWeight);
        first.AddScaled(stiffness, FitGuideStiffness * (double)skinVertices.Length / m);
        first.AddDiagonal(FitDamping);
        int cgIterations = first.Solve(parameters);
        Vector3[] start = FitPositions(basis, parameters);
        Console.WriteLine($"    start: bone guides off by {Percentiles(guides.Select(x => Vector3.Distance(FitPositions([x.Row], parameters)[0], x.Target)).ToArray())}.");

        int[] pullCount = new int[2];
        float[] forwardDistances = [];
        float[] reverseDistances = [];
        foreach ((float alpha, float reach) in FitSchedule)
        {
            double[][] before = parameters.Select(p => (double[])p.Clone()).ToArray();
            for (int rerun = 0; ; rerun++)
            {
                for (int solve = 0; solve < FitSolvesPerRound; solve++)
                {
                    Vector3[] x = FitPositions(basis, parameters);
                    Vector3[] hisNormals = VertexNormals(x, hisSkin);
                    FitSystem system = new FitSystem(m);

                    // His skin toward hers.
                    List<float> forward = new List<float>();
                    (bool Ok, Vector3 Target, float Distance)[] found = new (bool, Vector3, float)[skinVertices.Length];
                    Parallel.For(0, skinVertices.Length, ParallelLimits.Options, i =>
                    {
                        int v = skinVertices[i];
                        if (flags[v] != 0)
                            return;
                        (Vector3 at, int t, _, _, float distance) = NearestOn(x[v], her.Positions, herTargets, herBounds, reach);
                        found[i] = (t >= 0 && Vector3.Dot(hisNormals[v], herTargetNormals[t]) > FitAgree, at, distance);
                    });
                    int pulled = 0;
                    for (int i = 0; i < skinVertices.Length; i++)
                    {
                        if (!found[i].Ok)
                            continue;
                        system.Add(basis[skinVertices[i]], found[i].Target, 1.0);
                        forward.Add(found[i].Distance);
                        pulled++;
                    }

                    // Her skin pulling his.
                    int[] hisTargets = Enumerable.Range(0, hisSkin.Length / 3)
                        .Where(t => flags[hisSkin[t * 3]] == 0 && flags[hisSkin[t * 3 + 1]] == 0 && flags[hisSkin[t * 3 + 2]] == 0)
                        .SelectMany(t => new[] { hisSkin[t * 3], hisSkin[t * 3 + 1], hisSkin[t * 3 + 2] })
                        .ToArray();
                    Vector3[] hisTargetNormals = FaceNormals(x, hisTargets);
                    (Vector3[] Center, float[] Radius) hisBounds = Bounds(x, hisTargets);
                    List<float> reverse = new List<float>();
                    (bool Ok, int T, float V, float W, float Distance)[] back = new (bool, int, float, float, float)[herPulling.Length];
                    Parallel.For(0, herPulling.Length, ParallelLimits.Options, i =>
                    {
                        int h = herPulling[i];
                        (_, int t, float wv, float ww, float distance) = NearestOn(her.Positions[h], x, hisTargets, hisBounds, reach);
                        back[i] = (t >= 0 && Vector3.Dot(herNormals[h], hisTargetNormals[t]) > FitAgree, t, wv, ww, distance);
                    });
                    int reversed = 0;
                    for (int i = 0; i < herPulling.Length; i++)
                    {
                        if (!back[i].Ok)
                            continue;
                        int t = back[i].T;
                        FitRow row = Blend(
                            (basis[hisTargets[t * 3]], 1f - back[i].V - back[i].W),
                            (basis[hisTargets[t * 3 + 1]], back[i].V),
                            (basis[hisTargets[t * 3 + 2]], back[i].W));
                        system.Add(row, her.Positions[herPulling[i]], FitReverse);
                        reverse.Add(back[i].Distance);
                        reversed++;
                    }

                    // His neck held, and the bone guides fading with the stiffness.
                    AddHeld(system, FitGuideWeight * alpha / 100.0);

                    system.AddScaled(stiffness, alpha * (double)skinVertices.Length / m);
                    system.AddDiagonal(FitDamping);
                    cgIterations += system.Solve(parameters);
                    pullCount[0] = pulled;
                    pullCount[1] = reversed;
                    forwardDistances = forward.ToArray();
                    reverseDistances = reverse.ToArray();
                }

                // Folds: their vertices stop pulling, and the round runs again.
                Vector3[] shaped = FitPositions(basis, parameters);
                int newlyFolded = 0;
                int folded = 0;
                for (int t = 0; t < hisSkin.Length / 3; t++)
                {
                    int a = hisSkin[t * 3], b = hisSkin[t * 3 + 1], c = hisSkin[t * 3 + 2];
                    Vector3 was = Vector3.Cross(rest[b] - rest[a], rest[c] - rest[a]);
                    Vector3 now = Vector3.Cross(shaped[b] - shaped[a], shaped[c] - shaped[a]);
                    if (Vector3.Dot(was, now) >= 0f && now.Length() >= FitFoldArea * was.Length())
                        continue;
                    folded++;
                    foreach (int v in new[] { a, b, c })
                    {
                        if ((flags[v] & FlagFolded) == 0)
                        {
                            flags[v] |= FlagFolded;
                            newlyFolded++;
                        }
                    }
                }
                Console.WriteLine($"    stiffness {alpha}, reach {reach}: his pull {pullCount[0]}, "
                    + $"{Percentiles(forwardDistances)}; hers {pullCount[1]}, {Percentiles(reverseDistances)}; "
                    + $"{folded} triangles folded, {newlyFolded} vertices newly let go.");
                if (newlyFolded == 0 || rerun >= FitFoldReruns)
                    break;
                for (int c = 0; c < 3; c++)
                    parameters[c] = (double[])before[c].Clone();
            }
        }

        Vector3[] fitted = FitPositions(basis, parameters);
        // Symmetric: the displacement averaged with its mirror.
        Vector3[] symmetric = new Vector3[n];
        for (int v = 0; v < n; v++)
        {
            Vector3 own = fitted[v] - rest[v];
            Vector3 other = fitted[mirror[v]] - rest[mirror[v]];
            symmetric[v] = rest[v] + 0.5f * (own + new Vector3(other.X, -other.Y, other.Z));
        }
        // Each eyeball moved whole where its lid ring puts it, as the face sliders place them
        // (face_data.follow_lids): the ring's mean move plus its least-squares uniform scale about
        // its middle. Moved onto her eyeball's center instead, his sat 3.6 mm behind his lids with
        // a 3.9 mm gap around it: his lids, fitted to her larger eye's (9.0 mm radius against his
        // 8.1), opened wider and further forward.
        HashSet<int> skinSet = skinVertices.ToHashSet();
        int[] hisEyes = his.SectionTriangles[1].Distinct().Where(v => !skinSet.Contains(v)).ToArray();
        List<(Vector3 Center, float Radius, Vector3 Middle, Vector3 Move, float Scale)> eyeMoves =
            new List<(Vector3, float, Vector3, Vector3, float)>();
        foreach (bool left in new[] { true, false })
        {
            int[] ball = hisEyes.Where(v => rest[v].Y >= 0f == left).ToArray();
            int[] ring = skinVertices.Where(v => rest[v].Y >= 0f == left
                && ball.Any(b => Vector3.Distance(rest[v], rest[b]) < FitLidRing)).ToArray();
            Vector3 middle = ring.Aggregate(Vector3.Zero, (sum, v) => sum + rest[v]) / ring.Length;
            Vector3 move = ring.Aggregate(Vector3.Zero, (sum, v) => sum + symmetric[v] - rest[v]) / ring.Length;
            double spread = 0.0, stretch = 0.0;
            foreach (int v in ring)
            {
                Vector3 offset = rest[v] - middle;
                spread += Vector3.Dot(offset, offset);
                stretch += Vector3.Dot(offset, symmetric[v] - rest[v] - move);
            }
            float scale = (float)(stretch / spread);
            foreach (int v in ball)
                symmetric[v] = rest[v] + move + scale * (rest[v] - middle);
            (Vector3 eyeCenter, float eyeRadius) = FitSphere(ball.Select(v => rest[v]).ToArray());
            eyeMoves.Add((eyeCenter, eyeRadius, middle, move, scale));
            Console.WriteLine($"    eyeball ({(left ? "+Y" : "-Y")}): {ring.Length} lid vertices, moved {move.Length():0.00}, scaled by {1f + scale:0.000}.");
        }

        Vector3[] beforeAlmond = (Vector3[])symmetric.Clone();
        AlmondEyes(symmetric, hisSkin, hisEyes, her, skinVertices);
        // Then the plate opening around each eye made hers (FaceSexSocket.cs), on the almond lids
        // as it was chosen. What it moves leaves the almond unit, so the Eye shape slider
        // turns the lids alone and her rim stays put.
        Vector3[] beforeRim = (Vector3[])symmetric.Clone();
        bool[] rimMoved = RimToHers(symmetric, his, hisEyes, her);
        for (int v = 0; v < n; v++)
        {
            if (rimMoved[v])
                beforeAlmond[v] = symmetric[v];
        }
        (Vector2[] floorUvs, byte[] floorFlags) = SocketFloor(beforeRim, symmetric, his, hisEyes, her, sex.LidLine);
        // And his mandible plate pressed under Nyreen's whole plate, which she wears instead
        // (FaceSexPlate.cs).
        HerPlate plate = PlateOf(her);
        bool[] pressed = PressUnderPlate(symmetric, his, her, plate);
        // And his skull pressed under his crest prongs, which the fit pulled into it
        // (FaceSexCrest.cs).
        bool[] underCrest = PressUnderCrest(symmetric, his);
        for (int v = 0; v < n; v++)
        {
            if (pressed[v] || underCrest[v])
                beforeAlmond[v] = symmetric[v];
        }
        Dictionary<int, Vector3> boneLocal = FitBones(his, her, skinning, g, parameters, eyeMoves);

        // How close the two surfaces end up, and the folds left.
        (Vector3[] Center, float[] Radius) allHers = Bounds(her.Positions, herSkin);
        float[] toHer = skinVertices.Where(v => flags[v] == 0).AsParallel()
            .Select(v => NearestOn(symmetric[v], her.Positions, herSkin, allHers, float.MaxValue).Distance).ToArray();
        (Vector3[] Center, float[] Radius) allHis = Bounds(symmetric, hisSkin);
        float[] toHis = herPulling.AsParallel()
            .Select(h => NearestOn(her.Positions[h], symmetric, hisSkin, allHis, float.MaxValue).Distance).ToArray();
        int flipped = 0, squeezed = 0;
        for (int t = 0; t < hisSkin.Length / 3; t++)
        {
            int a = hisSkin[t * 3], b = hisSkin[t * 3 + 1], c = hisSkin[t * 3 + 2];
            Vector3 was = Vector3.Cross(rest[b] - rest[a], rest[c] - rest[a]);
            Vector3 now = Vector3.Cross(symmetric[b] - symmetric[a], symmetric[c] - symmetric[a]);
            if (Vector3.Dot(was, now) < 0f)
                flipped++;
            else if (now.Length() < FitFoldArea * was.Length())
                squeezed++;
        }
        Console.WriteLine($"    fitted: his to her {Percentiles(toHer)}; hers to his {Percentiles(toHis)}; "
            + $"{flipped} triangles flipped, {squeezed} under {FitFoldArea:P0} area; {cgIterations} CG iterations, {clock.Elapsed.TotalSeconds:0.0} s.");
        return new SexFit { Fitted = symmetric, BeforeAlmond = beforeAlmond, BoneLocal = boneLocal, Eyes = hisEyes,
            FloorUvs = floorUvs, FloorFlags = floorFlags, Plate = plate };
    }

    // Her face bones (FitSex's header): each of his bones that skins his head but the kept ones,
    // where the deformation puts it, averaged with its mirror's move; a bone inside an eyeball moves
    // as the eyeball did. Returned as local rest positions (rotations stay his: hers match).
    private static Dictionary<int, Vector3> FitBones(BaseMesh his, BaseMesh her, HashSet<int> skinning, Vector3[] g,
        double[][] parameters, List<(Vector3 Center, float Radius, Vector3 Middle, Vector3 Move, float Scale)> eyeMoves)
    {
        Matrix4x4[] world = WorldMatrices(his, his.BoneLocal);
        Vector3[] at = world.Select(m => m.Translation).ToArray();
        int[] bones = skinning.Where(b => !FitKeptBones.Contains(his.BoneNames[b], StringComparer.OrdinalIgnoreCase)).Order().ToArray();
        Dictionary<int, Vector3> moved = bones.ToDictionary(b => b, b => FitPositions([FitBasis(at[b], g)], parameters)[0] - at[b]);

        // Symmetric: each bone's move averaged with its mirror's (the bone nearest its mirrored
        // place, else itself).
        Dictionary<int, Vector3> move = new Dictionary<int, Vector3>();
        foreach (int b in bones)
        {
            Vector3 mirrored = new Vector3(at[b].X, -at[b].Y, at[b].Z);
            int twin = bones.MinBy(c => Vector3.Distance(at[c], mirrored));
            if (Vector3.Distance(at[twin], mirrored) > 0.1f)
                twin = b;
            Vector3 other = moved[twin];
            move[b] = 0.5f * (moved[b] + new Vector3(other.X, -other.Y, other.Z));
        }
        // Inside an eyeball: moved with it.
        int inEyes = 0;
        foreach (int b in bones)
        {
            foreach ((Vector3 center, float radius, Vector3 middle, Vector3 eyeMove, float scale) in eyeMoves)
            {
                if (Vector3.Distance(at[b], center) < radius)
                {
                    move[b] = eyeMove + scale * (at[b] - middle);
                    inEyes++;
                }
            }
        }

        // To local positions, parents first: the parent's rotation stays, its place may have moved.
        Vector3[] placed = at.Select((p, b) => move.TryGetValue(b, out Vector3 m) ? p + m : p).ToArray();
        Dictionary<int, Vector3> local = new Dictionary<int, Vector3>();
        foreach (int b in bones)
        {
            int parent = his.BoneParent[b];
            if (b == 0 || parent < 0)
                continue;
            Matrix4x4 rotation = world[parent];
            rotation.Translation = Vector3.Zero;
            Matrix4x4.Invert(rotation, out Matrix4x4 inverse);
            local[b] = Vector3.Transform(placed[b] - placed[parent], inverse);
        }

        // Against Nyreen's own rests (her bones of the same name).
        Vector3[] herAt = WorldPositions(her, her.BoneLocal);
        Dictionary<string, int> herIndex = BoneIndex(her);
        float[] off = bones.Where(b => herIndex.ContainsKey(his.BoneNames[b]))
            .Select(b => Vector3.Distance(placed[b], herAt[herIndex[his.BoneNames[b]]])).ToArray();
        int worst = bones.Where(b => herIndex.ContainsKey(his.BoneNames[b]))
            .MaxBy(b => Vector3.Distance(placed[b], herAt[herIndex[his.BoneNames[b]]]));
        Console.WriteLine($"    her bones: {bones.Length} ({inEyes} moved with an eyeball), moved {Percentiles(bones.Select(b => move[b].Length()).ToArray())}; "
            + $"from Nyreen's own {Percentiles(off)} (worst {his.BoneNames[worst]}).");
        return local;
    }

    // Each bone's mesh-space matrix (row vectors: a child's local, then its parent's).
    private static Matrix4x4[] WorldMatrices(BaseMesh mesh, Vector3[] locals)
    {
        Matrix4x4[] world = new Matrix4x4[locals.Length];
        for (int i = 0; i < locals.Length; i++)
        {
            Matrix4x4 local = Matrix4x4.CreateFromQuaternion(mesh.BoneRotation[i]) * Matrix4x4.CreateTranslation(locals[i]);
            world[i] = i == 0 ? local : local * world[mesh.BoneParent[i]];
        }
        return world;
    }

    // His lids slid over his eyeballs to her eye openings' outline (her two eyes averaged): each
    // skin vertex near an eye turns about the eyeball's center, keeping its distance, its angle
    // from the eye's axis moved by AlmondStrength x (her outline - his) at its azimuth, fading
    // out past his lid margin (AlmondBand) and away from the eyeball (AlmondNear to AlmondFar).
    // Angles are scale-free, so her larger eyeball doesn't matter. Each side runs folded onto +Y.
    private static void AlmondEyes(Vector3[] positions, int[] skin, int[] eyes, BaseMesh her, int[] skinVertices)
    {
        int[] herSkin = her.SectionTriangles[0];
        HashSet<int> herSkinSet = herSkin.ToHashSet();
        int[] herEyes = her.SectionTriangles[1].Distinct().Where(v => !herSkinSet.Contains(v)).ToArray();
        float[] target = new float[OutlineAzimuths];
        foreach (float side in new[] { 1f, -1f })
        {
            (float[] outline, _) = EyeOutline(Folded(her.Positions, side), herSkin, herEyes);
            for (int k = 0; k < target.Length; k++)
                target[k] += 0.5f * outline[k];
        }
        for (int k = 0; k < target.Length; k++)
        {
            float sine = MathF.Sin(k * 2f * MathF.PI / target.Length);
            target[k] *= 1f + AlmondWiden * sine * sine;
        }
        foreach (float side in new[] { 1f, -1f })
        {
            Vector3[] q = Folded(positions, side);
            (float[] his, EyeFrame frame) = EyeOutline(q, skin, eyes);
            float before = OutlineHeight(his);
            float moved = 0f;
            foreach (int v in skinVertices)
            {
                Vector3 d = q[v] - frame.Center;
                float distance = d.Length();
                if (q[v].Y <= 0f || distance >= frame.Radius + AlmondFar)
                    continue;
                Vector3 direction = d / distance;
                float beta = MathF.Acos(Math.Clamp(Vector3.Dot(direction, frame.Axis), -1f, 1f)) * 180f / MathF.PI;
                float theta = MathF.Atan2(Vector3.Dot(direction, frame.Out), Vector3.Dot(direction, frame.Up));
                float hisAlpha = AtAzimuth(his, theta), herAlpha = AtAzimuth(target, theta);
                float fade = (1f - SmoothStep((beta - hisAlpha) / AlmondBand))
                    * (1f - SmoothStep((distance - frame.Radius - AlmondNear) / (AlmondFar - AlmondNear)));
                float turned = (beta + AlmondStrength * (herAlpha - hisAlpha) * fade) * MathF.PI / 180f;
                Vector3 across = MathF.Cos(theta) * frame.Up + MathF.Sin(theta) * frame.Out;
                Vector3 at = frame.Center + distance * (MathF.Cos(turned) * frame.Axis + MathF.Sin(turned) * across);
                moved = MathF.Max(moved, Vector3.Distance(at, q[v]));
                positions[v] = new Vector3(at.X, at.Y * side, at.Z);
            }
            float[] now = EyeOutline(Folded(positions, side), skin, eyes).Outline;
            // The eyeball's cap: past its edge an opening would show the socket behind it.
            float cap = eyes.Where(v => q[v].Y > 0f)
                .Max(v => MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(q[v] - frame.Center), frame.Axis), -1f, 1f))) * 180f / MathF.PI;
            Console.WriteLine($"    eye opening ({(side > 0f ? "+Y" : "-Y")}): height {before:0} to {OutlineHeight(now):0} degrees (target {OutlineHeight(target):0}), "
                + $"width {OutlineWidth(his):0} to {OutlineWidth(now):0} (target {OutlineWidth(target):0}); widest {now.Max():0}, the eyeball's cap {cap:0}; lids moved up to {moved * 10f:0.0} mm.");
        }
    }

    private readonly record struct EyeFrame(Vector3 Center, float Radius, Vector3 Axis, Vector3 Up, Vector3 Out);

    // The +Y eye's outline: per azimuth around its axis (0 up, a quarter turn toward the outer
    // corner), the angle from the axis (degrees) at which a ray from the eyeball's center first
    // meets the skin: the lid margin.
    private static (float[] Outline, EyeFrame Frame) EyeOutline(Vector3[] positions, int[] skin, int[] eyes)
    {
        EyeFrame frame = EyeFrameOf(positions, skin.Distinct(), eyes);
        (Vector3 center, Vector3 axis, Vector3 up, Vector3 outward, float radius) = (frame.Center, frame.Axis, frame.Up, frame.Out, frame.Radius);

        List<(Vector3 A, Vector3 B, Vector3 C)> near = new List<(Vector3, Vector3, Vector3)>();
        for (int t = 0; t < skin.Length; t += 3)
        {
            Vector3 a = positions[skin[t]], b = positions[skin[t + 1]], c = positions[skin[t + 2]];
            if (Vector3.Distance((a + b + c) / 3f, center) < OutlineReach + 1f)
                near.Add((a, b, c));
        }
        float[] outline = new float[OutlineAzimuths];
        Parallel.For(0, OutlineAzimuths, ParallelLimits.Options, k =>
        {
            float theta = k * 2f * MathF.PI / OutlineAzimuths;
            Vector3 across = MathF.Cos(theta) * up + MathF.Sin(theta) * outward;
            outline[k] = 90f;
            for (float beta = 0f; beta < 90f; beta += OutlineStep)
            {
                float radians = beta * MathF.PI / 180f;
                Vector3 ray = MathF.Cos(radians) * axis + MathF.Sin(radians) * across;
                if (near.Any(x => RayHit(center, ray, x.A, x.B, x.C) is float hit && hit > OutlineFrom * radius && hit < OutlineReach))
                {
                    outline[k] = beta;
                    break;
                }
            }
        });
        return (outline, frame);
    }

    // Möller-Trumbore: how far along the ray it meets the triangle (null: not at all).
    private static float? RayHit(Vector3 origin, Vector3 ray, Vector3 a, Vector3 b, Vector3 c)
    {
        Vector3 e1 = b - a, e2 = c - a;
        Vector3 p = Vector3.Cross(ray, e2);
        float det = Vector3.Dot(e1, p);
        if (MathF.Abs(det) < 1e-10f)
            return null;
        float inverse = 1f / det;
        Vector3 s = origin - a;
        float u = Vector3.Dot(s, p) * inverse;
        if (u < 0f || u > 1f)
            return null;
        Vector3 q = Vector3.Cross(s, e1);
        float v = Vector3.Dot(ray, q) * inverse;
        if (v < 0f || u + v > 1f)
            return null;
        float t = Vector3.Dot(e2, q) * inverse;
        return t > 0f ? t : null;
    }

    // An outline's value at an azimuth (radians), linear between samples, wrapping around.
    private static float AtAzimuth(float[] outline, float theta)
    {
        float k = (theta / (2f * MathF.PI) * outline.Length % outline.Length + outline.Length) % outline.Length;
        int i = (int)k;
        float f = k - i;
        return outline[i] * (1f - f) + outline[(i + 1) % outline.Length] * f;
    }

    // Up plus down: how tall the opening is (degrees).
    private static float OutlineHeight(float[] outline) => outline[0] + outline[outline.Length / 2];

    // Outer corner plus inner.
    private static float OutlineWidth(float[] outline) => outline[outline.Length / 4] + outline[3 * outline.Length / 4];

    private static float SmoothStep(float x)
    {
        x = Math.Clamp(x, 0f, 1f);
        return x * x * (3f - 2f * x);
    }

    // Positions with UE Y times side (-1 folds the other eye onto +Y).
    private static Vector3[] Folded(Vector3[] positions, float side) =>
        positions.Select(p => new Vector3(p.X, p.Y * side, p.Z)).ToArray();

    // A point's row: its nodes (the FitNodesPerVertex nearest) with Sumner's weights, and its
    // offsets from them.
    private static FitRow FitBasis(Vector3 p, Vector3[] g)
    {
        (int Node, float Distance)[] nearest = Enumerable.Range(0, g.Length)
            .Select(j => (j, Vector3.Distance(p, g[j])))
            .OrderBy(x => x.Item2)
            .Take(FitNodesPerVertex + 1)
            .ToArray();
        float reach = MathF.Max(nearest[^1].Distance, 1e-6f);
        float[] w = nearest.Take(FitNodesPerVertex).Select(x => MathF.Pow(1f - x.Distance / reach, 2f)).ToArray();
        float sum = w.Sum();
        int[] nodes = nearest.Take(FitNodesPerVertex).Select(x => x.Node).ToArray();
        double[] coefficients = new double[nodes.Length * 4];
        Vector3 constant = Vector3.Zero;
        for (int k = 0; k < nodes.Length; k++)
        {
            float weight = sum > 0f ? w[k] / sum : k == 0 ? 1f : 0f;
            Vector3 rel = p - g[nodes[k]];
            coefficients[k * 4] = weight * rel.X;
            coefficients[k * 4 + 1] = weight * rel.Y;
            coefficients[k * 4 + 2] = weight * rel.Z;
            coefficients[k * 4 + 3] = weight;
            constant += weight * g[nodes[k]];
        }
        return new FitRow(nodes, coefficients, constant);
    }

    // Per vertex, its weight on the neck's bones.
    private static float[] NeckWeights(BaseMesh mesh)
    {
        HashSet<int> neck = Enumerable.Range(0, mesh.BoneNames.Length)
            .Where(b => NeckBones.Contains(mesh.BoneNames[b], StringComparer.OrdinalIgnoreCase))
            .ToHashSet();
        return mesh.Influences.Select(i => i.Where(x => neck.Contains(x.Bone)).Sum(x => x.Weight)).ToArray();
    }

    // Every vertex's coordinates from the node parameters.
    private static Vector3[] FitPositions(FitRow[] basis, double[][] parameters)
    {
        Vector3[] result = new Vector3[basis.Length];
        for (int v = 0; v < basis.Length; v++)
        {
            FitRow row = basis[v];
            double[] sum = [row.Constant.X, row.Constant.Y, row.Constant.Z];
            for (int k = 0; k < row.Nodes.Length; k++)
            {
                for (int i = 0; i < 4; i++)
                {
                    for (int c = 0; c < 3; c++)
                        sum[c] += row.Coefficients[k * 4 + i] * parameters[c][4 * row.Nodes[k] + i];
                }
            }
            result[v] = new Vector3((float)sum[0], (float)sum[1], (float)sum[2]);
        }
        return result;
    }

    // Rows blended by weights (a surface point between vertices), node entries merged.
    private static FitRow Blend(params (FitRow Row, float Weight)[] parts)
    {
        Dictionary<int, double[]> merged = new Dictionary<int, double[]>();
        Vector3 constant = Vector3.Zero;
        foreach ((FitRow row, float weight) in parts)
        {
            constant += row.Constant * weight;
            for (int k = 0; k < row.Nodes.Length; k++)
            {
                if (!merged.TryGetValue(row.Nodes[k], out double[] entry))
                    merged[row.Nodes[k]] = entry = new double[4];
                for (int i = 0; i < 4; i++)
                    entry[i] += row.Coefficients[k * 4 + i] * weight;
            }
        }
        return new FitRow(merged.Keys.ToArray(), merged.Values.SelectMany(e => e).ToArray(), constant);
    }

    // Area-weighted vertex normals over these triangles (zero for vertices they don't use).
    private static Vector3[] VertexNormals(Vector3[] positions, int[] triangles)
    {
        Vector3[] normals = new Vector3[positions.Length];
        for (int t = 0; t < triangles.Length; t += 3)
        {
            int a = triangles[t], b = triangles[t + 1], c = triangles[t + 2];
            Vector3 cross = Vector3.Cross(positions[b] - positions[a], positions[c] - positions[a]);
            normals[a] += cross;
            normals[b] += cross;
            normals[c] += cross;
        }
        return normals.Select(MeshCommand.SafeNormalize).ToArray();
    }

    private static Vector3[] FaceNormals(Vector3[] positions, int[] triangles)
    {
        Vector3[] normals = new Vector3[triangles.Length / 3];
        for (int t = 0; t < normals.Length; t++)
        {
            Vector3 a = positions[triangles[t * 3]], b = positions[triangles[t * 3 + 1]], c = positions[triangles[t * 3 + 2]];
            normals[t] = MeshCommand.SafeNormalize(Vector3.Cross(b - a, c - a));
        }
        return normals;
    }

    private static (Vector3[] Center, float[] Radius) Bounds(Vector3[] positions, int[] triangles) =>
        TriangleBounds(new BaseMesh { Positions = positions }, triangles);

    // The point of these triangles nearest p within reach: where, which triangle (-1 for none),
    // its weights on the triangle's second and third vertices, and how far.
    private static (Vector3 At, int Triangle, float V, float W, float Distance) NearestOn(Vector3 p, Vector3[] positions,
        int[] triangles, (Vector3[] Center, float[] Radius) bounds, float reach)
    {
        (Vector3 At, int Triangle, float V, float W, float Distance) best = (Vector3.Zero, -1, 0f, 0f, reach);
        for (int t = 0; t < triangles.Length / 3; t++)
        {
            if (Vector3.Distance(p, bounds.Center[t]) - bounds.Radius[t] > best.Distance)
                continue;
            (Vector3 at, float v, float w) = ClosestOnTriangle(p, positions[triangles[t * 3]], positions[triangles[t * 3 + 1]], positions[triangles[t * 3 + 2]]);
            float distance = Vector3.Distance(p, at);
            if (distance < best.Distance || best.Triangle < 0 && distance <= best.Distance)
                best = (at, t, v, w, distance);
        }
        return best;
    }

    private static string Percentiles(float[] distances)
    {
        if (distances.Length == 0)
            return "none";
        float[] sorted = distances.Order().ToArray();
        return $"median {sorted[sorted.Length / 2] * 10f:0.0} mm, 95% {sorted[(int)(sorted.Length * 0.95)] * 10f:0.0}, worst {sorted[^1] * 10f:0.0}";
    }

    // The normal equations of the fit, as 4 x 4 blocks between nodes (the same matrix for every
    // coordinate) and a right-hand side per coordinate.
    private sealed class FitSystem(int nodes)
    {
        private readonly int _nodes = nodes;
        private readonly Dictionary<long, double[]> _blocks = new Dictionary<long, double[]>();
        private readonly double[][] _rhs = [new double[nodes * 4], new double[nodes * 4], new double[nodes * 4]];

        // Row . p = target - constant, per coordinate, at this weight.
        public void Add(FitRow row, Vector3 target, double weight)
        {
            Vector3 r = target - row.Constant;
            double[] goal = [r.X, r.Y, r.Z];
            for (int ka = 0; ka < row.Nodes.Length; ka++)
            {
                for (int kb = 0; kb < row.Nodes.Length; kb++)
                {
                    double[] block = Block(row.Nodes[ka], row.Nodes[kb]);
                    for (int i = 0; i < 4; i++)
                    {
                        double ci = weight * row.Coefficients[ka * 4 + i];
                        if (ci == 0.0)
                            continue;
                        for (int j = 0; j < 4; j++)
                            block[i * 4 + j] += ci * row.Coefficients[kb * 4 + j];
                    }
                }
                for (int i = 0; i < 4; i++)
                {
                    for (int c = 0; c < 3; c++)
                        _rhs[c][row.Nodes[ka] * 4 + i] += weight * row.Coefficients[ka * 4 + i] * goal[c];
                }
            }
        }

        public void AddScaled(FitSystem other, double scale)
        {
            foreach ((long key, double[] block) in other._blocks)
            {
                double[] mine = Block((int)(key / _nodes), (int)(key % _nodes));
                for (int i = 0; i < 16; i++)
                    mine[i] += scale * block[i];
            }
            for (int c = 0; c < 3; c++)
            {
                for (int i = 0; i < _rhs[c].Length; i++)
                    _rhs[c][i] += scale * other._rhs[c][i];
            }
        }

        public void AddDiagonal(double value)
        {
            for (int j = 0; j < _nodes; j++)
            {
                double[] block = Block(j, j);
                for (int i = 0; i < 4; i++)
                    block[i * 5] += value;
            }
        }

        private double[] Block(int a, int b)
        {
            long key = (long)a * _nodes + b;
            if (!_blocks.TryGetValue(key, out double[] block))
                _blocks[key] = block = new double[16];
            return block;
        }

        // Solves in place from the given start (each coordinate on its own thread) by conjugate
        // gradient, preconditioned by each node's diagonal block's inverse. Returns the most
        // iterations a coordinate took.
        public int Solve(double[][] x)
        {
            int size = _nodes * 4;
            // Scalar CSR rows.
            List<(int Column, double Value)>[] rows = Enumerable.Range(0, size).Select(_ => new List<(int, double)>()).ToArray();
            foreach ((long key, double[] block) in _blocks)
            {
                int a = (int)(key / _nodes), b = (int)(key % _nodes);
                for (int i = 0; i < 4; i++)
                {
                    for (int j = 0; j < 4; j++)
                    {
                        if (block[i * 4 + j] != 0.0)
                            rows[a * 4 + i].Add((b * 4 + j, block[i * 4 + j]));
                    }
                }
            }
            int[] start = new int[size + 1];
            for (int i = 0; i < size; i++)
                start[i + 1] = start[i] + rows[i].Count;
            int[] columns = rows.SelectMany(r => r.Select(e => e.Column)).ToArray();
            double[] values = rows.SelectMany(r => r.Select(e => e.Value)).ToArray();
            double[][] inverse = Enumerable.Range(0, _nodes).Select(j => Invert4(Block(j, j))).ToArray();

            void Multiply(double[] v, double[] result)
            {
                for (int i = 0; i < size; i++)
                {
                    double sum = 0.0;
                    for (int e = start[i]; e < start[i + 1]; e++)
                        sum += values[e] * v[columns[e]];
                    result[i] = sum;
                }
            }
            void Precondition(double[] r, double[] z)
            {
                for (int j = 0; j < _nodes; j++)
                {
                    double[] inv = inverse[j];
                    for (int i = 0; i < 4; i++)
                    {
                        double sum = 0.0;
                        for (int k = 0; k < 4; k++)
                            sum += inv[i * 4 + k] * r[j * 4 + k];
                        z[j * 4 + i] = sum;
                    }
                }
            }
            static double Dot(double[] a, double[] b)
            {
                double sum = 0.0;
                for (int i = 0; i < a.Length; i++)
                    sum += a[i] * b[i];
                return sum;
            }

            int[] iterations = new int[3];
            Parallel.For(0, 3, c =>
            {
                double[] b = _rhs[c], xc = x[c];
                double[] r = new double[size], z = new double[size], p = new double[size], ap = new double[size];
                Multiply(xc, ap);
                for (int i = 0; i < size; i++)
                    r[i] = b[i] - ap[i];
                Precondition(r, z);
                Array.Copy(z, p, size);
                double rz = Dot(r, z);
                double goal = 1e-20 * Math.Max(Dot(b, b), 1e-30);
                int k = 0;
                for (; k < 20 * size && Dot(r, r) > goal; k++)
                {
                    Multiply(p, ap);
                    double step = rz / Dot(p, ap);
                    for (int i = 0; i < size; i++)
                    {
                        xc[i] += step * p[i];
                        r[i] -= step * ap[i];
                    }
                    Precondition(r, z);
                    double next = Dot(r, z);
                    double beta = next / rz;
                    rz = next;
                    for (int i = 0; i < size; i++)
                        p[i] = z[i] + beta * p[i];
                }
                iterations[c] = k;
            });
            return iterations.Max();
        }

        // A 4 x 4 matrix's inverse (row-major), by Gauss-Jordan with partial pivoting.
        private static double[] Invert4(double[] matrix)
        {
            double[] a = (double[])matrix.Clone();
            double[] inv = new double[16];
            for (int i = 0; i < 4; i++)
                inv[i * 5] = 1.0;
            for (int col = 0; col < 4; col++)
            {
                int pivot = Enumerable.Range(col, 4 - col).MaxBy(r => Math.Abs(a[r * 4 + col]));
                for (int j = 0; j < 4; j++)
                {
                    (a[col * 4 + j], a[pivot * 4 + j]) = (a[pivot * 4 + j], a[col * 4 + j]);
                    (inv[col * 4 + j], inv[pivot * 4 + j]) = (inv[pivot * 4 + j], inv[col * 4 + j]);
                }
                double d = a[col * 4 + col];
                for (int j = 0; j < 4; j++)
                {
                    a[col * 4 + j] /= d;
                    inv[col * 4 + j] /= d;
                }
                for (int r = 0; r < 4; r++)
                {
                    if (r == col)
                        continue;
                    double f = a[r * 4 + col];
                    for (int j = 0; j < 4; j++)
                    {
                        a[r * 4 + j] -= f * a[col * 4 + j];
                        inv[r * 4 + j] -= f * inv[col * 4 + j];
                    }
                }
            }
            return inv;
        }
    }
}
