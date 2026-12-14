using System.IO.Enumeration;
using System.Numerics;
using System.Text.Json.Nodes;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using SharpGLTF.Geometry;
using SharpGLTF.Geometry.VertexTypes;
using SharpGLTF.Materials;
using SharpGLTF.Scenes;

namespace LexExport;

using COLLISION_VERTEX = VertexBuilder<VertexPosition, VertexEmpty, VertexEmpty>;

// Elevator cars: InterpActors that ME1's matinees move between stops, carrying doors, a console,
// stages, and lights in their Attached list. Unlike looping movers (LevelMovers.cs), a car's
// matinees are played by Kismet when someone rides, so every SeqAct_Interp bound to it counts.
// A moved InterpActor is a car when it carries a door or a console; the rest (the shaft segments
// ME1 loops past a car while the next area streams in) stay where they stand.
//
// Each car is written as Cars/<package>_<actor>, a node at the actor's placed location and
// rotation (its pivot) holding, in that frame:
//   <actor>, and each attached static mesh (BioInert panels) by its actor name: drawn meshes,
//                        never merged, so they move with the car
//   CarCollision/Hull_<n>, Trimesh_Car_<package>_<actor>: the collision of the car and its
//                        attached meshes, never clipped to the collision bounds (it moves)
// and "me_car" extras: "stops" (the pivot at stop A, where ME1 parks it, and at stop B; glTF
// meters), "midpoint" (where ME1 holds a car while the next area streams in, between its two
// matinee legs), "me1_seconds" (each leg's matinee length, A to the midpoint and on to B),
// "placeables" (its attached skeletal placeables: doors and the inside console, by their
// Placeables/ node names), "lights" (its attached lights, by their Lights/ node names), and
// "stages" (its BioStages, where ME1 stands riders: name, car-local position, and yaw).
// Every car's stops come from ME1's own matinee keys (IMF_World), never placed by hand.
public partial class LevelBuilder
{
    // A car being written: its node, frame, and what its actors add to it.
    private sealed class CarBuild
    {
        public string Name;
        public NodeBuilder Node;
        public Matrix4x4 Initial;                    // the pivot's world frame (Unreal), no scale
        public Matrix4x4 FromWorld;                  // its inverse
        public JsonObject Extras;
        public JsonArray Placeables = new JsonArray();
        public JsonArray Lights = new JsonArray();
        public JsonArray Stages = new JsonArray();
        public MeshBuilder<VertexPosition, VertexEmpty, VertexEmpty> Trimesh;
        public int Triangles;
        public int Hulls;
        public string[] AttachedNames = [];
    }

    // The package's cars, by the car's UIndex and by each attached actor's UIndex.
    private Dictionary<int, CarBuild> _cars = new();
    private Dictionary<int, CarBuild> _carOf = new();
    private NodeBuilder _carsNode;
    private int _carCount;

    // One matinee's move track bound to a car: its keys in world space (Unreal units).
    // Turns: its rotation keys differ (ME1's elevators keep one heading).
    public sealed record CarTrack(string Matinee, string Group, string Frame, float Length, List<(float Time, Vector3 At)> Keys, List<Vector3> Euler, bool Turns);

    // Every InterpActor some matinee moves, by actor UIndex, with each move track's keys.
    private Dictionary<int, List<CarTrack>> FindCarTracks(IMEPackage pcc)
    {
        Dictionary<int, List<CarTrack>> tracks = new Dictionary<int, List<CarTrack>>();
        Kismet kismet = KismetOf(pcc);
        foreach (ExportEntry matinee in pcc.Exports.Where(e => e.ClassName == "SeqAct_Interp"))
        {
            List<(ExportEntry Op, string Link, HashSet<int> Objects)> bindings = kismet.Bindings.Where(b => b.Op == matinee).ToList();
            ExportEntry data = bindings.Where(b => b.Link == "Data").SelectMany(b => b.Objects)
                .Select(i => pcc.TryGetUExport(i, out ExportEntry e) ? e : null)
                .FirstOrDefault(e => e?.ClassName == "InterpData");
            if (data == null)
                continue;
            PropertyCollection dataProps = data.GetProperties();
            float length = dataProps.GetProp<FloatProperty>("InterpLength")?.Value ?? 0f;

            foreach (ObjectProperty groupRef in dataProps.GetProp<ArrayProperty<ObjectProperty>>("InterpGroups") ?? Enumerable.Empty<ObjectProperty>())
            {
                if (!pcc.TryGetUExport(groupRef.Value, out ExportEntry group))
                    continue;
                PropertyCollection groupProps = group.GetProperties();
                string name = groupProps.GetProp<NameProperty>("GroupName")?.Value.Instanced;
                ExportEntry move = (groupProps.GetProp<ArrayProperty<ObjectProperty>>("InterpTracks") ?? Enumerable.Empty<ObjectProperty>())
                    .Select(t => pcc.TryGetUExport(t.Value, out ExportEntry e) ? e : null)
                    .FirstOrDefault(e => e?.ClassName == "InterpTrackMove");
                if (move == null)
                    continue;
                PropertyCollection track = move.GetProperties();
                string frame = MoveFrame(track);
                List<CurveKey> positions = Curve(track.GetProp<StructProperty>("PosTrack"));
                List<CurveKey> rotations = Curve(track.GetProp<StructProperty>("EulerTrack"));
                // As rotations, not angles: ME1 keys a car's heading as (-180, 0, -180) to (180, 0, 180).
                bool turns = rotations.Any(k => !SameRotation(Rotator(k.Value), Rotator(rotations[0].Value)));
                foreach (int actorIndex in bindings.Where(b => string.Equals(b.Link, name, StringComparison.OrdinalIgnoreCase)).SelectMany(b => b.Objects))
                {
                    if (!pcc.TryGetUExport(actorIndex, out ExportEntry actor) || actor.ClassName != "InterpActor")
                        continue;
                    PropertyCollection actorProps = actor.GetProperties();
                    Matrix4x4 initial = UnrealTransform.WithoutScale(UnrealTransform.ActorToWorld(actorProps));
                    initial.Translation = actorProps.GetProp<StructProperty>("Location") is StructProperty location
                        ? UnrealTransform.Vector(location) : Vector3.Zero;
                    List<(float Time, Vector3 At)> keys = positions
                        .Select(k => (k.Time, frame == "IMF_World" ? k.Value : Vector3.Transform(k.Value, initial)))
                        .ToList();
                    if (!tracks.TryGetValue(actorIndex, out List<CarTrack> list))
                        tracks[actorIndex] = list = new List<CarTrack>();
                    list.Add(new CarTrack(matinee.ObjectName.Instanced, name, frame, length, keys, rotations.Select(k => k.Value).ToList(), turns));
                }
            }
        }
        return tracks;
    }

    // Finds the package's cars (FindCarTracks) and starts each one's node: its stops, midpoint,
    // and legs from ME1's matinee keys. Its actors fill in the rest as they're read.
    // only: a borrow's actor patterns; only the cars they name are read.
    private void FindCars(IMEPackage pcc, string packageName, string[] only)
    {
        _cars = new Dictionary<int, CarBuild>();
        _carOf = new Dictionary<int, CarBuild>();
        foreach ((int actorIndex, List<CarTrack> tracks) in FindCarTracks(pcc))
        {
            ExportEntry actor = pcc.GetUExport(actorIndex);
            PropertyCollection props = actor.GetProperties();
            List<ExportEntry> attached = (props.GetProp<ArrayProperty<ObjectProperty>>("Attached") ?? Enumerable.Empty<ObjectProperty>())
                .Select(o => pcc.TryGetUExport(o.Value, out ExportEntry e) ? e : null)
                .Where(e => e != null && e.ClassName != "BioSunActor")
                .ToList();
            if (!attached.Any(e => e.ClassName is "BioDoor" or "BioUseable"))
                continue;
            if (only != null && !only.Any(p => FileSystemName.MatchesSimpleExpression(BorrowActor(p), actor.ObjectName.Instanced, ignoreCase: true)))
                continue;

            Matrix4x4 initial = UnrealTransform.WithoutScale(UnrealTransform.ActorToWorld(props));
            Vector3 placed = props.GetProp<StructProperty>("Location") is StructProperty location
                ? UnrealTransform.Vector(location) : Vector3.Zero;
            initial.Translation = placed;

            // The legs: tracks that travel. Their ends are the stops and the midpoint.
            List<CarTrack> legs = tracks.Where(t => t.Keys.Count >= 2
                && Vector3.Distance(t.Keys[0].At, t.Keys[^1].At) > 100f).ToList();
            List<Vector3> ends = new List<Vector3>();
            foreach (CarTrack leg in legs)
            {
                foreach (Vector3 end in new[] { leg.Keys[0].At, leg.Keys[^1].At })
                {
                    if (!ends.Any(e => Vector3.Distance(e, end) < 10f))
                        ends.Add(end);
                }
            }
            if (ends.Count < 2)
            {
                Console.Error.WriteLine($"  warning: car {actor.ObjectName.Instanced} has no matinee leg; left as a static mesh");
                continue;
            }
            // Stop A is where ME1 parks it; stop B the end farthest from A.
            Vector3 stopA = ends.OrderBy(e => Vector3.Distance(e, placed)).First();
            Vector3 stopB = ends.OrderByDescending(e => Vector3.Distance(e, stopA)).First();
            Vector3? midpoint = ends.Where(e => Vector3.Distance(e, stopA) > 10f && Vector3.Distance(e, stopB) > 10f)
                .Select(e => (Vector3?)e).FirstOrDefault();
            float LegSeconds(Vector3 from, Vector3 to) => legs.FirstOrDefault(t =>
                (Vector3.Distance(t.Keys[0].At, from) < 10f && Vector3.Distance(t.Keys[^1].At, to) < 10f)
                || (Vector3.Distance(t.Keys[0].At, to) < 10f && Vector3.Distance(t.Keys[^1].At, from) < 10f))?.Length ?? 0f;
            JsonArray seconds = midpoint is Vector3 middle
                ? new JsonArray(Round(LegSeconds(stopA, middle)), Round(LegSeconds(middle, stopB)))
                : new JsonArray(Round(LegSeconds(stopA, stopB)));

            string name = $"{packageName}_{actor.ObjectName.Instanced}";
            _carsNode ??= _root.CreateNode("Cars");
            CarBuild car = new CarBuild
            {
                Name = name,
                Node = _carsNode.CreateNode(name),
                Initial = initial,
                FromWorld = Inverse(initial),
                AttachedNames = attached.Select(e => e.ObjectName.Instanced).ToArray(),
            };
            car.Node.LocalMatrix = UnrealTransform.ToGltf(initial);
            car.Trimesh = new MeshBuilder<VertexPosition, VertexEmpty, VertexEmpty>($"Trimesh_Car_{name}");
            car.Extras = new JsonObject
            {
                ["stops"] = new JsonArray(Json(UnrealSpace.Position(stopA)), Json(UnrealSpace.Position(stopB))),
                ["me1_seconds"] = seconds,
            };
            if (midpoint is Vector3 mid)
                car.Extras["midpoint"] = Json(UnrealSpace.Position(mid));
            _cars[actorIndex] = car;
            _carOf[actorIndex] = car;
            foreach (ExportEntry e in attached)
                _carOf[e.UIndex] = car;
            _carCount++;
            Console.WriteLine($"  car {actor.ObjectName.Instanced}: stop A {Gltf(stopA)}, stop B {Gltf(stopB)}"
                + (midpoint is Vector3 m ? $", midpoint {Gltf(m)}" : "")
                + $", ME1's legs {string.Join(" + ", seconds.Select(x => x.GetValue<float>().ToString("0.##")))} s;"
                + $" attached {string.Join(", ", car.AttachedNames)}");
            // ME1 turns some cars along the way (the EulerTrack); ours only slide.
            foreach (CarTrack leg in legs.Where(t => t.Turns))
                Console.Error.WriteLine($"  warning: car {actor.ObjectName.Instanced} turns in {leg.Matinee}; exported without the turn");
        }
    }

    // A car's own collision, in its frame (CarCollision/), from one of its meshes.
    private void AddCarCollision(CarBuild car, MeshGeometry geometry, Matrix4x4 world, bool castsShadow)
    {
        Matrix4x4 local = world * car.FromWorld;
        if (geometry.Hulls != null)
        {
            foreach (Vector3[] hull in geometry.Hulls)
            {
                MeshBuilder<VertexPosition, VertexEmpty, VertexEmpty> mesh = new MeshBuilder<VertexPosition, VertexEmpty, VertexEmpty>($"Hull_{_hullCount}");
                PrimitiveBuilder<MaterialBuilder, VertexPosition, VertexEmpty, VertexEmpty> primitive = mesh.UsePrimitive(_collisionMaterial);
                COLLISION_VERTEX[] points = hull.Select(p => new COLLISION_VERTEX(UnrealSpace.Position(Vector3.Transform(p, local)))).ToArray();
                for (int i = 1; i + 1 < points.Length; i++)
                    primitive.AddTriangle(points[0], points[i], points[i + 1]);
                NodeBuilder node = CarCollisionNode(car).CreateNode(mesh.Name);
                if (!castsShadow)
                    node.Extras = new JsonObject { ["blocks_light"] = false };
                _scene.AddRigidMesh(mesh, node);
                _hullCount++;
                car.Hulls++;
            }
            return;
        }
        if (geometry.CollisionTriangles == null)
            return;
        bool flip = geometry.FlipWinding ^ (world.GetDeterminant() < 0);
        COLLISION_VERTEX[] transformed = geometry.Positions.Select(p => new COLLISION_VERTEX(UnrealSpace.Position(Vector3.Transform(p, local)))).ToArray();
        PrimitiveBuilder<MaterialBuilder, VertexPosition, VertexEmpty, VertexEmpty> trimesh = car.Trimesh.UsePrimitive(_collisionMaterial);
        foreach ((int a, int b, int c) in geometry.CollisionTriangles)
        {
            if (flip)
                trimesh.AddTriangle(transformed[a], transformed[c], transformed[b]);
            else
                trimesh.AddTriangle(transformed[a], transformed[b], transformed[c]);
            car.Triangles++;
        }
    }

    private static NodeBuilder CarCollisionNode(CarBuild car) =>
        car.Node.VisualChildren.FirstOrDefault(n => n.Name == "CarCollision") ?? car.Node.CreateNode("CarCollision");

    // An attached BioStage (where ME1 stands a rider), in the car's frame.
    private static void AddCarStage(CarBuild car, ExportEntry actor, PropertyCollection props)
    {
        Matrix4x4 local = UnrealTransform.ActorToWorld(props) * car.FromWorld;
        Vector3 forward = UnrealSpace.Direction(new Vector3(local.M11, local.M12, local.M13));
        car.Stages.Add(new JsonObject
        {
            ["name"] = actor.ObjectName.Instanced,
            ["position"] = Json(UnrealSpace.Position(local.Translation)),
            // Yaw about glTF +Y, from +Z toward +X (Godot's rotation.y of a node facing forward).
            ["yaw"] = Round(MathF.Atan2(forward.X, forward.Z)),
        });
    }

    // Ends the package's cars: their collision and extras.
    private void FinishCars()
    {
        foreach (CarBuild car in _cars.Values)
        {
            if (car.Triangles > 0)
                _scene.AddRigidMesh(car.Trimesh, CarCollisionNode(car).CreateNode(car.Trimesh.Name));
            car.Extras["placeables"] = car.Placeables;
            car.Extras["lights"] = car.Lights;
            car.Extras["stages"] = car.Stages;
            car.Node.Extras = new JsonObject { ["me_car"] = car.Extras };
            Console.WriteLine($"  car {car.Name}: {car.Hulls} hulls, {car.Triangles} collision triangles, "
                + $"{car.Placeables.Count} placeables, {car.Lights.Count} lights, {car.Stages.Count} stages");
        }
        _cars = new Dictionary<int, CarBuild>();
        _carOf = new Dictionary<int, CarBuild>();
    }

    private static bool SameRotation(Matrix4x4 a, Matrix4x4 b) =>
        MathF.Abs(a.M11 - b.M11) + MathF.Abs(a.M12 - b.M12) + MathF.Abs(a.M13 - b.M13)
        + MathF.Abs(a.M21 - b.M21) + MathF.Abs(a.M22 - b.M22) + MathF.Abs(a.M23 - b.M23)
        + MathF.Abs(a.M31 - b.M31) + MathF.Abs(a.M32 - b.M32) + MathF.Abs(a.M33 - b.M33) < 0.01f;

    // "cars <pcc>": every InterpActor a matinee moves, its Attached actors, and each track's keys
    // in glTF space (meters), for reading a package's elevators.
    public static int DescribeCars(string package)
    {
        using IMEPackage pcc = MEPackageHandler.OpenMEPackage(Program.ResolvePackage(package));
        LevelBuilder builder = new LevelBuilder(1024, Path.GetTempPath());
        Dictionary<int, List<CarTrack>> tracks = builder.FindCarTracks(pcc);
        foreach ((int actorIndex, List<CarTrack> list) in tracks.OrderBy(t => t.Key))
        {
            ExportEntry actor = pcc.GetUExport(actorIndex);
            PropertyCollection props = actor.GetProperties();
            Vector3 placed = props.GetProp<StructProperty>("Location") is StructProperty location ? UnrealTransform.Vector(location) : Vector3.Zero;
            string mesh = props.GetProp<ObjectProperty>("StaticMeshComponent") is ObjectProperty meshProp
                && pcc.TryGetUExport(meshProp.Value, out ExportEntry component)
                && component.GetProperties().GetProp<ObjectProperty>("StaticMesh") is ObjectProperty staticMesh
                ? pcc.GetEntry(staticMesh.Value)?.InstancedFullPath : "?";
            string[] attached = (props.GetProp<ArrayProperty<ObjectProperty>>("Attached") ?? Enumerable.Empty<ObjectProperty>())
                .Select(o => pcc.GetEntry(o.Value)?.ObjectName.Instanced ?? "?").ToArray();
            Console.WriteLine($"== {actor.ObjectName.Instanced} ({mesh}) placed {Gltf(placed)}");
            Console.WriteLine($"   attached: {string.Join(", ", attached)}");
            foreach (CarTrack track in list)
                Console.WriteLine($"   {track.Matinee} [{track.Group}] {track.Frame} {track.Length:0.##} s: "
                    + string.Join(" -> ", track.Keys.Select(k => $"{k.Time:0.##}s {Gltf(k.At)}"))
                    + (track.Turns ? $"; turns (roll, pitch, yaw) {string.Join(" -> ", track.Euler.Select(e => $"({e.X:0.#}, {e.Y:0.#}, {e.Z:0.#})"))}" : ""));
        }

        // The package's shaft and elevator meshes where they stand (glTF box), to choose a
        // map's borrows: every static mesh actor whose mesh name has "elev" or "shaft" in it.
        foreach (ExportEntry actor in pcc.Exports.Where(e => e.ClassName is "StaticMeshActor" or "InterpActor"))
        {
            PropertyCollection props = actor.GetProperties();
            if (props.GetProp<ObjectProperty>("StaticMeshComponent") is not ObjectProperty meshProp
                || !pcc.TryGetUExport(meshProp.Value, out ExportEntry component)
                || component.GetProperties().GetProp<ObjectProperty>("StaticMesh") is not ObjectProperty staticMesh
                || !pcc.TryGetUExport(staticMesh.Value, out ExportEntry meshExport))
                continue;
            string name = meshExport.ObjectName.Instanced;
            if (!name.Contains("elev", StringComparison.OrdinalIgnoreCase) && !name.Contains("shaft", StringComparison.OrdinalIgnoreCase))
                continue;
            Matrix4x4 world = UnrealTransform.ComponentToActor(component.GetProperties()) * UnrealTransform.ActorToWorld(props);
            BoxSphereBounds bounds = ObjectBinary.From<StaticMesh>(meshExport).Bounds.TransformBy(world);
            Console.WriteLine($"   shaft {actor.ObjectName.Instanced} ({name}): {Gltf(bounds.Origin - bounds.BoxExtent)} .. {Gltf(bounds.Origin + bounds.BoxExtent)}");
        }
        return 0;
    }

    // An Unreal position as glTF meters, for logs.
    private static string Gltf(Vector3 unreal) => $"({unreal.X * 0.01f:0.00}, {unreal.Z * 0.01f:0.00}, {unreal.Y * 0.01f:0.00})";
}
