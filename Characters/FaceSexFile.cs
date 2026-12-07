using System.Numerics;
using System.Text;

namespace LexExport;

// Another sex drawn as the male head fitted to her shape (.claude/rules/characters.md, "Other sexes"): what
// the game needs to draw her on any male skin's own head mesh, so every skin keeps its own
// albedo, normal, and specular maps in its own layout. Her shape is the fit (FaceSexFit.cs); her
// mandible plate and its spur, which no male head has, are Nyreen's own, in her texture; her lids
// and socket floor wear Nyreen's socket skin; and her eyes keep Nyreen's eye texture through UVs
// on his eyeballs.
//
// The file (little-endian, glTF space: meters, Y up; strings a u16 byte count and UTF-8):
//   "MEZS", u32 version (2), string species, string sex, string her base head key
//   u32 vertex count V (the faces file's canonical head)
//   V x float3 offset          her drawn position less the canonical base, almond eyes in
//   V x float3 almond unit     the almond eyes' move (the offset holds it once)
//   V x float2 eye UV          on his eyeballs, the point of her eye texture each shows
//                              (0, 0 off the eyeballs)
//   V x float2 floor UV        on his lids and socket floor, the point of her own head
//                              texture each shows (0, 0 off the floor; FaceSexSocket.cs)
//   V x u8 floor flag          0 off the floor, 1 on it, 2 on its outer edge: a triangle is
//                              the floor's (her head material) when all three of its vertices
//                              are and one isn't on the edge
//   u32 bone count B, B x (string bone, float3 local rest position)   her face bones
//   Her mandible plate (Nyreen's own cheek plate and spur, her own space = the fitted head's,
//   drawn with her own head material on every skin; his plate is pressed under it):
//     u32 bone count J, J x string bone           the bones its skinning names
//     u32 vertex count P, P x float3 position, P x float3 normal,
//     P x (4 x u8 bone, 4 x u8 weight / 255), P x float2 UV (her own head's layout)
//     u32 triangle count T, T x 3 x u32 vertex    (UE winding, as the faces file's)
//     P x 4 x (u32 canonical vertex, f32 weight)  the pressed vertices each follows: the male
//                                                 sliders' change there moves it
//
// Her own geometry against the male's, computed on each player's machine like every faces file;
// nothing of it ships.
public static partial class FacesCommand
{
    private const string SexMagic = "MEZS";
    private const uint SexVersion = 2;

    private static void WriteSexFile(string species, SexBase sex, BaseMesh canonical, SexFit fit, string outPath)
    {
        BaseMesh her = sex.Mesh;
        int n = canonical.Positions.Length;

        Vector2[] eyeUvs = EyeUvs(canonical, her, fit);
        HerPlate plate = fit.Plate;
        string[] plateBones = plate.Vertices.SelectMany(v => her.Influences[v].Select(x => her.BoneNames[x.Bone]))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        Dictionary<string, int> plateBone = plateBones.Select((b, i) => (b, i)).ToDictionary(x => x.b, x => x.i, StringComparer.OrdinalIgnoreCase);
        Console.WriteLine($"  {sex.Sex} mandible plate: skinned to {string.Join(", ", plateBones)}.");

        OutputFiles.Write(outPath, temporary =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(temporary))!);
            using FileStream stream = File.Create(temporary);
            using BinaryWriter writer = new BinaryWriter(stream);
            writer.Write(Encoding.ASCII.GetBytes(SexMagic));
            writer.Write(SexVersion);
            WriteString(writer, species);
            WriteString(writer, sex.Sex);
            WriteString(writer, her.Key);

            writer.Write((uint)n);
            for (int v = 0; v < n; v++)
                WriteVector(writer, UnrealSpace.Position(fit.Fitted[v] - canonical.Positions[v]));
            for (int v = 0; v < n; v++)
                WriteVector(writer, UnrealSpace.Position(fit.Fitted[v] - fit.BeforeAlmond[v]));
            foreach (Vector2 uv in eyeUvs)
            {
                writer.Write(uv.X);
                writer.Write(uv.Y);
            }
            foreach (Vector2 uv in fit.FloorUvs)
            {
                writer.Write(uv.X);
                writer.Write(uv.Y);
            }
            writer.Write(fit.FloorFlags);

            writer.Write((uint)fit.BoneLocal.Count);
            foreach ((int bone, Vector3 local) in fit.BoneLocal.OrderBy(kv => kv.Key))
            {
                WriteString(writer, canonical.BoneNames[bone]);
                WriteVector(writer, UnrealSpace.Position(local));
            }

            writer.Write((uint)plateBones.Length);
            foreach (string bone in plateBones)
                WriteString(writer, bone);
            writer.Write((uint)plate.Vertices.Length);
            foreach (int v in plate.Vertices)
                WriteVector(writer, UnrealSpace.Position(her.Positions[v]));
            foreach (int v in plate.Vertices)
                WriteVector(writer, UnrealSpace.Direction(her.Normals[v]));
            foreach (int v in plate.Vertices)
            {
                (int Bone, float Weight)[] influences = her.Influences[v];
                for (int k = 0; k < 4; k++)
                    writer.Write((byte)(k < influences.Length ? plateBone[her.BoneNames[influences[k].Bone]] : 0));
                for (int k = 0; k < 4; k++)
                    writer.Write((byte)(k < influences.Length ? (int)MathF.Round(influences[k].Weight * 255f) : 0));
            }
            foreach (int v in plate.Vertices)
            {
                writer.Write(her.Uvs[v].X);
                writer.Write(her.Uvs[v].Y);
            }
            writer.Write((uint)(plate.Triangles.Length / 3));
            foreach (int vertex in plate.Triangles)
                writer.Write((uint)vertex);
            for (int i = 0; i < plate.Vertices.Length; i++)
            {
                for (int k = 0; k < PlateAnchors; k++)
                {
                    writer.Write((uint)plate.Anchors[i][k]);
                    writer.Write(plate.AnchorWeights[i][k]);
                }
            }
        });
        Console.WriteLine($"  {sex.Sex}: {fit.BoneLocal.Count} face bones, "
            + $"{new FileInfo(outPath).Length / 1024} KB -> {outPath}");
    }

    // Per canonical vertex, the UV of her eye texture its eyeball shows: by direction from the
    // eyeball's center in the eyeball's own gaze frame (GazeFrame: axis through its pole, the iris's
    // middle on both meshes), his fitted eye against hers, the point of her eyeball there. So her iris
    // sits where his eye looks; the lid opening's axis (EyeOutline's) put it 15° out and 23° up.
    // Off the eyeballs (0, 0).
    private static Vector2[] EyeUvs(BaseMesh canonical, BaseMesh her, SexFit fit)
    {
        Vector2[] result = new Vector2[canonical.Positions.Length];
        int[] herSkin = her.SectionTriangles[0];
        HashSet<int> herSkinSet = herSkin.ToHashSet();
        int[] herEyes = her.SectionTriangles[1].Distinct().Where(v => !herSkinSet.Contains(v)).ToArray();
        HashSet<int> herEyeSet = herEyes.ToHashSet();
        HashSet<int> hisEyeSet = fit.Eyes.ToHashSet();
        float worst = 0f;
        foreach (float side in new[] { 1f, -1f })
        {
            Vector3[] herFolded = Folded(her.Positions, side);
            int[] herBall = her.SectionTriangles[1].Chunk(3)
                .Where(t => t.All(v => herEyeSet.Contains(v) && herFolded[v].Y > 0f))
                .SelectMany(t => t).ToArray();
            Vector3[] hisFolded = Folded(fit.Fitted, side);
            int[] hisBall = canonical.SectionTriangles[1].Chunk(3)
                .Where(t => t.All(v => hisEyeSet.Contains(v) && hisFolded[v].Y > 0f))
                .SelectMany(t => t).ToArray();
            EyeFrame hisFrame = GazeFrame(hisFolded, hisBall);
            EyeFrame herFrame = GazeFrame(herFolded, herBall);
            (Vector3[] Center, float[] Radius) bounds = Bounds(herFolded, herBall);
            foreach (int v in fit.Eyes.Where(v => hisFolded[v].Y > 0f))
            {
                Vector3 d = Vector3.Normalize(hisFolded[v] - hisFrame.Center);
                Vector3 onHers = herFrame.Center + herFrame.Radius * (Vector3.Dot(d, hisFrame.Axis) * herFrame.Axis
                    + Vector3.Dot(d, hisFrame.Up) * herFrame.Up + Vector3.Dot(d, hisFrame.Out) * herFrame.Out);
                (_, int t, float wv, float ww, float distance) = NearestOn(onHers, herFolded, herBall, bounds, float.MaxValue);
                result[v] = her.Uvs[herBall[t * 3]] * (1f - wv - ww) + her.Uvs[herBall[t * 3 + 1]] * wv + her.Uvs[herBall[t * 3 + 2]] * ww;
                if (Vector3.Dot(d, hisFrame.Axis) > 0.5f)
                    worst = MathF.Max(worst, distance);
            }
        }
        Console.WriteLine($"  eye UVs: {fit.Eyes.Length} eyeball vertices onto her eye texture; the front within {worst * 10f:0.0} mm of her eyeball.");
        return result;
    }

    // An eyeball's frame by where it looks: center and radius from its vertices (a sphere), axis through
    // its pole (the vertex the most triangles share, welded by position: both games' eyeballs are a fan
    // around the iris's middle), up toward the head's top, out to the folded side (as EyeOutline's).
    private static EyeFrame GazeFrame(Vector3[] positions, int[] ball)
    {
        (Vector3 center, float radius) = FitSphere(ball.Distinct().Select(v => positions[v]).ToArray());
        Dictionary<(int, int, int), (int Count, Vector3 At)> uses = new Dictionary<(int, int, int), (int, Vector3)>();
        foreach (int v in ball)
        {
            Vector3 at = positions[v];
            (int, int, int) key = ((int)MathF.Round(at.X * 1000f), (int)MathF.Round(at.Y * 1000f), (int)MathF.Round(at.Z * 1000f));
            uses[key] = (uses.TryGetValue(key, out (int Count, Vector3 At) seen) ? seen.Count + 1 : 1, at);
        }
        Vector3 pole = uses.Values.MaxBy(u => u.Count).At;
        Vector3 axis = Vector3.Normalize(pole - center);
        Vector3 up = Vector3.Normalize(Vector3.UnitZ - axis.Z * axis);
        Vector3 outward = Vector3.Cross(axis, up);
        if (outward.Y < 0f)
            outward = -outward;
        return new EyeFrame(center, radius, axis, up, outward);
    }
}
