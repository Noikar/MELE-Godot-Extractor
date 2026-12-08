using System.Globalization;
using System.Linq.Expressions;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Text.RegularExpressions;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.BinaryConverters.Shaders;
using SharpGLTF.Memory;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace LexExport;

// Bakes a character material's look straight from its compiled base-pass pixel shader: the
// shader is run on the CPU once per texel, over the material's own textures and parameters,
// so tint masks, skin tones, face paint, and detail layers come out exactly as Mass Effect
// combines them, with no per-material recipe. It reads two outputs:
//   o0: the color. The no-lightmap base pass adds diffuse × AmbientColorAndSkyFactor to any
//       emissive, so running it with that ambient at 1 and at 0 splits the two.
//   o2: the view-space normal's XY. With an identity tangent frame and view matrix that is
//       the shader's final tangent-space normal (detail normals and all), in Unreal's
//       DirectX convention like the normal textures themselves.
// A texel the shader discards is cut out (alpha 0).
//
// The specular comes from the base pass Unreal 3 drew a light environment's dominant light with
// (FDirectionalLightLightMapPolicy): Diffuse · N·L + SpecularColor · pow(R·L, SpecularPower),
// times the light's color, where R is the camera vector reflected about the normal. With the
// light along the texel's own normal (N·L = 1) and the camera at three angles to it, R·L takes
// the camera's cosine, so three runs solve for the color and the power, whatever math or
// textures the material computes them from. The specular map holds the color in RGB (sRGB,
// divided by SpecularScale when it passes 1) and the power in alpha as log2(power) / 8.
public static partial class ShaderBaker
{
    // Map through BaseMaterial are what the albedo was baked from: the material's shader map,
    // its no-lightmap base pass, the texture in each shader slot, the bake's size, and the base
    // Material (TextureCache.TranslateTints translates that same shader for the game's own bake).
    public record Result(MemoryImage Albedo, MemoryImage? Normal, MemoryImage? Emissive, MemoryImage? Specular,
        float SpecularScale, bool Cutout, string Note, MaterialShaderMap Map = null, string Asm = null,
        IReadOnlyDictionary<int, ExportEntry> Slots = null, int Width = 0, int Height = 0, ExportEntry BaseMaterial = null,
        float DepthPassClip = 0f, float EmissiveStrength = 1f);

    // A lit translucent material with UE3's lit translucency depth pass (ME's hair, in all three
    // games): its opacity (o0.a) rides in the albedo's alpha, and the depth pass writes depth
    // where that passes OpacityMaskClipValue. 0 for every other material, whose albedo stays
    // opaque but for discards.
    public static float DepthPassClipOf(ExportEntry baseMaterial)
    {
        PropertyCollection props = baseMaterial?.GetProperties();
        if (props?.GetProp<EnumProperty>("BlendMode")?.Value.Instanced != "BLEND_Translucent"
            || props.GetProp<BoolProperty>("bUseLitTranslucencyDepthPass")?.Value != true)
            return 0f;
        return props.GetProp<FloatProperty>("OpacityMaskClipValue")?.Value ?? 0.3333f;
    }

    // The vertex factory a mesh draws with: skinned for characters (the default), local for
    // static meshes (props). Its no-lightmap base pass is baked; any no-lightmap variant will do.
    public const string SkinnedVertexFactory = "FGPUSkinVertexFactory";
    private const string ShaderType = "TBasePassPixelShaderFNoLightMapPolicyNoSkyLight";
    // The dominant light's base pass, which holds the material's specular.
    private const string LightShaderType = "TBasePassPixelShaderFDirectionalLightLightMapPolicyNoSkyLight";
    // The camera's cosine to the normal in the run that measures the power: close to 1, so
    // powers up to 256 still leave a readable highlight (0.99^256 is about 0.08).
    private const float PowerCosine = 0.99f;
    private const float MaxPower = 256f;
    // Below this, a material has no highlight worth a map.
    private const float MinSpecular = 0.004f;
    private const int MaxSpecularSize = 1024;
    // A camera-facing glint in a base pass (the eyes' fake lens highlight: pow(lens · H, 300) on
    // ME1's and ME2's turians, 500 on every krogan, H halfway between the camera and the normal)
    // lit the whole lens white with the camera straight down the normal. A base pass that reads
    // the camera also runs from cameras tilted 30° and 45° to either side (H 15° and 22.5° off,
    // where the glint is gone), the darker side of each tilt kept, and each texel is capped at
    // a little over the straight-on value those two predict (CapToViews). Gentle view-dependent
    // shading falls off as sin² of the tilt (ME3's (N·V)² on a turian's eye: 2·f(30°) − f(45°) =
    // f(0) exactly), so it keeps its straight-on value; a glint drops out.
    private static readonly Vector3[] TiltedCameras =
    [
        new Vector3(0.5f, 0f, MathF.Sqrt(0.75f)),
        new Vector3(-0.5f, 0f, MathF.Sqrt(0.75f)),
        new Vector3(MathF.Sqrt(0.5f), 0f, MathF.Sqrt(0.5f)),
        new Vector3(-MathF.Sqrt(0.5f), 0f, MathF.Sqrt(0.5f)),
    ];
    private const float ViewCapScale = 1.1f, ViewCapOffset = 0.004f;

    public static Result Bake(IMEPackage pcc, ExportEntry material, Dictionary<string, ExportEntry> textures,
        Dictionary<string, Vector3> colors, Dictionary<string, float> scalars, int maxSize, out string failure,
        string vertexFactory = SkinnedVertexFactory)
    {
        failure = null;
        ExportEntry baseMaterial = BaseMaterial(pcc, material);
        if (baseMaterial == null)
        {
            failure = "no base material";
            return null;
        }
        Guid id = ObjectBinary.From<Material>(baseMaterial).SM3MaterialResource.ID;
        MaterialShaderMap map = null;
        ShaderCache cache = null;
        // The default textures by slot, as entries of defaultsPackage: an instance with static
        // switches keeps its own list for its own permutation (ShaderAnalysis.ShaderMapOf).
        int[] defaults = null;
        IMEPackage defaultsPackage = null;
        foreach (ShaderCache candidate in Caches(pcc, baseMaterial, vertexFactory))
        {
            // The instance's own static permutation when the cache has it (a placeable's
            // Emissive switch), else any map of the base material drawn with this vertex factory.
            map = ShaderAnalysis.ShaderMapOf(candidate, material, baseMaterial, out defaults, out defaultsPackage, out _);
            if (map == null || !map.MeshShaderMaps.Any(s => s.VertexFactoryType.Instanced == vertexFactory))
            {
                map = candidate.MaterialShaderMaps.Values.FirstOrDefault(m => m.StaticParameters.BaseMaterialId == id
                    && m.MeshShaderMaps.Any(s => s.VertexFactoryType.Instanced == vertexFactory));
                defaults = ObjectBinary.From<Material>(baseMaterial).SM3MaterialResource.UniformExpressionTextures;
                defaultsPackage = baseMaterial.FileRef;
            }
            if (map != null)
            {
                cache = candidate;
                break;
            }
        }
        if (map == null)
        {
            failure = $"no {vertexFactory} shader for {baseMaterial.ObjectName.Instanced}";
            return null;
        }
        List<KeyValuePair<NameReference, ShaderReference>> shaders = map.MeshShaderMaps.Where(s => s.VertexFactoryType.Instanced == vertexFactory).SelectMany(s => s.Shaders.Select(kv => kv)).ToList();  // through Select: LEX's UMap.CopyTo is broken
        ShaderReference reference = shaders.FirstOrDefault(s => s.Key.Instanced == ShaderType).Value
            ?? shaders.FirstOrDefault(s => s.Key.Instanced.StartsWith("TBasePassPixelShaderFNoLightMapPolicy")).Value;
        if (reference == null || !cache.Shaders.TryGetValue(reference.Id, out Shader shader))
        {
            failure = "no no-lightmap base pass";
            return null;
        }
        string asm = ShaderAnalysis.Disassemble(shader.ShaderByteCode);
        if (asm == null)
        {
            failure = "no disassembly";
            return null;
        }

        Program program;
        try
        {
            program = new Program(asm);
        }
        catch (NotSupportedException ex)
        {
            failure = ex.Message;
            return null;
        }

        // The specular's shader, when the material was cooked for light environments.
        ShaderReference lightReference = shaders.FirstOrDefault(s => s.Key.Instanced == LightShaderType).Value;
        Program lightProgram = null;
        string specularNote = "";
        if (lightReference == null || !cache.Shaders.TryGetValue(lightReference.Id, out Shader lightShader))
            specularNote = ", no specular shader";
        else if (ShaderAnalysis.Disassemble(lightShader.ShaderByteCode) is not string lightAsm)
            specularNote = ", specular not disassembled";
        else
        {
            try
            {
                lightProgram = new Program(lightAsm);
            }
            catch (NotSupportedException ex)
            {
                specularNote = $", specular not baked ({ex.Message})";
            }
        }

        // Textures by shader slot: an instance parameter, else the base material's default.
        Dictionary<int, ExportEntry> slotTextures = new Dictionary<int, ExportEntry>();
        // The specular shader may sample maps the base pass doesn't (a specular power map).
        foreach (int slot in program.TextureSlots.Union(lightProgram?.TextureSlots ?? []))
        {
            MaterialUniformExpressionTexture expression = slot < (map.Uniform2DTextureExpressions?.Length ?? 0) ? map.Uniform2DTextureExpressions[slot] : null;
            ExportEntry texture = null;
            if (expression is MaterialUniformExpressionTextureParameter parameter)
                textures.TryGetValue(parameter.ParameterName.Instanced, out texture);
            if (texture == null && expression != null && expression.TextureIndex < defaults.Length)
                texture = Resolve(defaultsPackage, defaults[expression.TextureIndex]);
            slotTextures[slot] = texture?.ClassName == "Texture2D" ? texture : null;
        }

        double[] Parameter(string name) =>
            colors.TryGetValue(name, out Vector3 c) ? [c.X, c.Y, c.Z, 1]
            : scalars.TryGetValue(name, out float f) ? [f]
            : null;
        double[] Uniform(MaterialUniformExpression[] expressions, int slot)
        {
            MaterialUniformExpression expression = slot < (expressions?.Length ?? 0) ? expressions[slot] : null;
            bool varies = false;
            return (expression != null ? ShaderAnalysis.Evaluate(expression, Parameter, ref varies) : null) ?? [0, 0, 0, 0];
        }
        float[] constants = program.Constants(
            slot => Uniform(map.UniformPixelVectorExpressions, slot),
            slot => Uniform(map.UniformPixelScalarExpressions, slot));
        float[] lightConstants = lightProgram?.Constants(
            slot => Uniform(map.UniformPixelVectorExpressions, slot),
            slot => Uniform(map.UniformPixelScalarExpressions, slot));
        // Lit by the light alone: no ambient.
        if (lightProgram != null && lightProgram.AmbientRegister >= 0)
            Array.Clear(lightConstants, lightProgram.AmbientRegister * 4, 4);

        // The same shader over the same textures and constants bakes the same images, so models
        // sharing a material (eyes, scalps, outfits) bake it once per run.
        string key = string.Join("|", reference.Id.ToString(), lightProgram != null ? lightReference.Id.ToString() : "-",
            maxSize.ToString(CultureInfo.InvariantCulture),
            string.Join(",", constants.Select(c => BitConverter.SingleToUInt32Bits(c).ToString("x8"))),
            string.Join(",", slotTextures.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={(kv.Value != null ? TextureKey(kv.Value) : null)}")));
        lock (Baked)
        {
            if (Baked.TryGetValue(key, out Result reused))
                return reused with { Note = reused.Note + ", reused" };
        }

        // Each texture decodes on its own thread; they're independent.
        Dictionary<int, Texels> slots = new Dictionary<int, Texels>();
        foreach ((int slot, ExportEntry texture) in slotTextures)
            slots[slot] = null;
        Parallel.ForEach(slotTextures.Where(kv => kv.Value != null).ToArray(), ParallelLimits.Options, kv =>
        {
            Texels texels = Texels.Load(kv.Value);
            lock (slots)
                slots[kv.Key] = texels;
        });

        // Bake at the size of the largest texture it samples, within the cap.
        Texels[] loaded = slots.Values.Where(t => t != null).ToArray();
        if (loaded.Length == 0)
        {
            failure = "no textures";
            return null;
        }
        int width = loaded.Max(t => t.Width), height = loaded.Max(t => t.Height);
        while (width > maxSize || height > maxSize)
        {
            width /= 2;
            height /= 2;
        }

        Rgba32[] albedo = new Rgba32[width * height];
        Rgba32[] normal = new Rgba32[width * height];
        Rgba32[] emissive = new Rgba32[width * height];
        bool cutout = false, hasNormal = program.Writes(2), hasEmissive = false;
        // The brightest glow channel per row (rows bake on one thread each), and each row's texels
        // brighter than 1 (linear), which the 8-bit emissive map can't hold: ME's lights glow
        // brighter than white (a quarian's eyes about 8, a geth's lights 4), so a glow over 1 is
        // stored divided by its peak, with the peak as glTF's emissive strength.
        float[] glowPeaks = new float[height];
        List<(int Index, Vector3 Glow)>[] brightTexels = new List<(int Index, Vector3 Glow)>[height];
        float depthPassClip = DepthPassClipOf(baseMaterial);
        CompiledShader compiled = new CompiledShader(program, constants, slots);
        CompiledShader lightCompiled = lightProgram != null ? new CompiledShader(lightProgram, lightConstants, slots, lit: true) : null;
        // One texel's results into the maps.
        void Store(int x, int y, bool discarded, Vector4 emit, Vector4 lit, Vector4 viewNormal)
        {
            Vector3 diffuse = lit.AsVector3() - emit.AsVector3();
            int i = y * width + x;
            float opacity = discarded ? 0f : depthPassClip > 0f ? Math.Clamp(lit.W, 0f, 1f) : 1f;
            albedo[i] = new Rgba32(MaterialBaker.Srgb(diffuse.X), MaterialBaker.Srgb(diffuse.Y), MaterialBaker.Srgb(diffuse.Z), opacity);
            if (discarded)
                cutout = true;
            Vector3 glow = Vector3.Max(emit.AsVector3(), Vector3.Zero);
            if (glow.X + glow.Y + glow.Z > 0.01f)
                hasEmissive = true;
            float brightest = MathF.Max(glow.X, MathF.Max(glow.Y, glow.Z));
            glowPeaks[y] = MathF.Max(glowPeaks[y], brightest);
            if (brightest > 1f)
                (brightTexels[y] ??= new List<(int Index, Vector3 Glow)>()).Add((i, glow));
            emissive[i] = new Rgba32(MaterialBaker.Srgb(glow.X), MaterialBaker.Srgb(glow.Y), MaterialBaker.Srgb(glow.Z), 1f);
            if (hasNormal)
            {
                // o2.xy is the normal packed to 0..1; rebuild Z and flip green from
                // DirectX's convention to glTF's.
                float nx = viewNormal.X * 2f - 1f, ny = viewNormal.Y * 2f - 1f;
                float nz = MathF.Sqrt(MathF.Max(0f, 1f - nx * nx - ny * ny));
                normal[i] = new Rgba32(nx * 0.5f + 0.5f, 0.5f - ny * 0.5f, nz * 0.5f + 0.5f, 1f);
            }
        }

        // Only shaders that read the camera run from the tilted cameras too (CapToViews).
        bool viewDependent = compiled.CameraRegisters.Length > 0;
        if (compiled.Wide != null)
        {
            Parallel.For(0, height, ParallelLimits.Options, () => new WideMachine(compiled), (y, _, machine) =>
            {
                // The lit color is the last run's (ambient 1), the emissive the first's.
                int lit = machine.Runs - 1;
                Span<float> u = stackalloc float[Lanes];
                // The tilted cameras' darker emissive and lit color per tilt, by lane.
                Span<Vector4> nearEmit = stackalloc Vector4[Lanes], nearLit = stackalloc Vector4[Lanes];
                Span<Vector4> farEmit = stackalloc Vector4[Lanes], farLit = stackalloc Vector4[Lanes];
                for (int x0 = 0; x0 < width; x0 += Lanes)
                {
                    // Lanes past the edge repeat its last texel and are dropped.
                    for (int lane = 0; lane < Lanes; lane++)
                        u[lane] = (Math.Min(x0 + lane, width - 1) + 0.5f) / width;
                    machine.SetUv(Vector256.Create<float>(u), Vector256.Create((y + 0.5f) / height));
                    if (viewDependent)
                    {
                        for (int tilt = 0; tilt < TiltedCameras.Length; tilt++)
                        {
                            machine.SetCamera(TiltedCameras[tilt]);
                            machine.Run();
                            for (int lane = 0; lane < Lanes; lane++)
                            {
                                FoldTilted(tilt, machine.Color(0, lane), ref nearEmit[lane], ref farEmit[lane]);
                                FoldTilted(tilt, machine.Color(lit, lane), ref nearLit[lane], ref farLit[lane]);
                            }
                        }
                        machine.SetCamera(Vector3.UnitZ);
                    }
                    machine.Run();
                    for (int lane = 0; lane < Lanes && x0 + lane < width; lane++)
                    {
                        Vector4 emit = machine.Color(0, lane), litColor = machine.Color(lit, lane);
                        if (viewDependent)
                        {
                            emit = CapToViews(emit, nearEmit[lane], farEmit[lane]);
                            litColor = CapToViews(litColor, nearLit[lane], farLit[lane]);
                        }
                        Store(x0 + lane, y, !machine.Kept(lane), emit, litColor, machine.Normal(lit, lane));
                    }
                }
                return machine;
            }, _ => { });
        }
        else
        {
            Parallel.For(0, height, ParallelLimits.Options, () => new Machine(compiled, constants), (y, _, machine) =>
            {
                for (int x = 0; x < width; x++)
                {
                    Vector2 uv = new Vector2((x + 0.5f) / width, (y + 0.5f) / height);
                    bool discarded = !machine.Run(uv, out Vector4 emit, out Vector4 lit, out Vector4 viewNormal);
                    if (viewDependent)
                    {
                        Vector4 nearEmit = default, nearLit = default, farEmit = default, farLit = default;
                        for (int tilt = 0; tilt < TiltedCameras.Length; tilt++)
                        {
                            machine.SetCamera(TiltedCameras[tilt]);
                            machine.Run(uv, out Vector4 sideEmit, out Vector4 sideLit, out Vector4 _);
                            FoldTilted(tilt, sideEmit, ref nearEmit, ref farEmit);
                            FoldTilted(tilt, sideLit, ref nearLit, ref farLit);
                        }
                        machine.SetCamera(Vector3.UnitZ);
                        emit = CapToViews(emit, nearEmit, farEmit);
                        lit = CapToViews(lit, nearLit, farLit);
                    }
                    Store(x, y, discarded, emit, lit, viewNormal);
                }
                return machine;
            }, _ => { });
        }

        // The specular, in a pass of its own at up to MaxSpecularSize: it costs three shader runs
        // a texel (MeasureSpecular), and highlights don't need the detail. Each texel takes the
        // normal (and cutout) of the full-size texel at its middle.
        int specularWidth = width, specularHeight = height;
        while (specularWidth > MaxSpecularSize || specularHeight > MaxSpecularSize)
        {
            specularWidth /= 2;
            specularHeight /= 2;
        }
        Vector3[] specularColor = lightCompiled != null ? new Vector3[specularWidth * specularHeight] : null;
        float[] specularPower = lightCompiled != null ? new float[specularWidth * specularHeight] : null;
        // The texel's normal in the shader's own (DirectX) tangent space: green flipped back.
        Vector3 SpecularNormal(int full)
        {
            if (!hasNormal)
                return Vector3.UnitZ;
            Vector4 packed = normal[full].ToVector4();
            return Vector3.Normalize(new Vector3(packed.X * 2f - 1f, 1f - packed.Y * 2f, packed.Z * 2f - 1f));
        }
        if (lightCompiled?.Wide != null)
        {
            Parallel.For(0, specularHeight, ParallelLimits.Options, () => new WideMachine(lightCompiled), (y, _, lightMachine) =>
            {
                int step = width / specularWidth;
                Span<float> u = stackalloc float[Lanes], v = stackalloc float[Lanes];
                // The normal, and the camera across it and tilted from it, by component and lane.
                Span<float> n = stackalloc float[3 * Lanes], across = stackalloc float[3 * Lanes], tilted = stackalloc float[3 * Lanes];
                // The lit runs' colors, by run and lane.
                Span<Vector4> lit = stackalloc Vector4[3 * Lanes];
                for (int x0 = 0; x0 < specularWidth; x0 += Lanes)
                {
                    for (int lane = 0; lane < Lanes; lane++)
                    {
                        int x = Math.Min(x0 + lane, specularWidth - 1);
                        int fx = x * step + step / 2, fy = y * step + step / 2;
                        u[lane] = (fx + 0.5f) / width;
                        v[lane] = (fy + 0.5f) / height;
                        Vector3 texelNormal = SpecularNormal(fy * width + fx);
                        (Vector3 acrossIt, Vector3 tiltedIt) = SpecularCameras(texelNormal);
                        for (int c = 0; c < 3; c++)
                        {
                            n[c * Lanes + lane] = texelNormal[c];
                            across[c * Lanes + lane] = acrossIt[c];
                            tilted[c * Lanes + lane] = tiltedIt[c];
                        }
                    }
                    Vector256<float> nx = Vector256.Create<float>(n[..Lanes]), ny = Vector256.Create<float>(n[Lanes..(2 * Lanes)]),
                        nz = Vector256.Create<float>(n[(2 * Lanes)..]);
                    lightMachine.SetUv(Vector256.Create<float>(u), Vector256.Create<float>(v));
                    lightMachine.SetLight(nx, ny, nz);
                    lightMachine.SetVariant(0, nx, ny, nz, Vector256<float>.Zero);
                    lightMachine.SetVariant(1, Vector256.Create<float>(across[..Lanes]), Vector256.Create<float>(across[Lanes..(2 * Lanes)]),
                        Vector256.Create<float>(across[(2 * Lanes)..]), Vector256<float>.Zero);
                    lightMachine.SetVariant(2, Vector256.Create<float>(tilted[..Lanes]), Vector256.Create<float>(tilted[Lanes..(2 * Lanes)]),
                        Vector256.Create<float>(tilted[(2 * Lanes)..]), Vector256<float>.Zero);
                    // Lit, then with the light off (MeasureSpecular): only the light's part is solved.
                    lightMachine.Run();
                    for (int lane = 0; lane < Lanes; lane++)
                        for (int run = 0; run < 3; run++)
                            lit[run * Lanes + lane] = lightMachine.Color(run, lane);
                    lightMachine.SetLightColor(0f);
                    lightMachine.Run();
                    lightMachine.SetLightColor(1f);
                    for (int lane = 0; lane < Lanes && x0 + lane < specularWidth; lane++)
                    {
                        int x = x0 + lane;
                        int fx = x * step + step / 2, fy = y * step + step / 2;
                        int i = y * specularWidth + x;
                        specularPower[i] = 1f;
                        if (albedo[fy * width + fx].A == 0)
                            continue;
                        (specularColor[i], specularPower[i]) = SolveSpecular(lit[lane] - lightMachine.Color(0, lane),
                            lit[Lanes + lane] - lightMachine.Color(1, lane), lit[2 * Lanes + lane] - lightMachine.Color(2, lane));
                    }
                }
                return lightMachine;
            }, _ => { });
        }
        else if (lightCompiled != null)
        {
            Parallel.For(0, specularHeight, ParallelLimits.Options, () => new Machine(lightCompiled, lightConstants), (y, _, lightMachine) =>
            {
                int step = width / specularWidth;
                for (int x = 0; x < specularWidth; x++)
                {
                    int fx = x * step + step / 2, fy = y * step + step / 2;
                    Vector2 uv = new Vector2((fx + 0.5f) / width, (fy + 0.5f) / height);
                    int i = y * specularWidth + x;
                    int full = fy * width + fx;
                    specularPower[i] = 1f;
                    if (albedo[full].A == 0)
                        continue;
                    (specularColor[i], specularPower[i]) = MeasureSpecular(lightMachine, uv, SpecularNormal(full));
                }
                return lightMachine;
            }, _ => { });
        }

        if (WideCheck && compiled.Wide != null)
            CheckWide(program, constants, slots, width, height, lightProgram, lightConstants, compiled, lightCompiled, hasNormal ? normal : null);

        // The map, scaled to fit 8 bits when the color passes 1.
        MemoryImage? specularImage = null;
        float specularScale = 1f;
        if (specularColor != null)
        {
            float peak = 0f;
            double powerSum = 0, weightSum = 0;
            for (int i = 0; i < specularColor.Length; i++)
            {
                float strength = MathF.Max(specularColor[i].X, MathF.Max(specularColor[i].Y, specularColor[i].Z));
                peak = MathF.Max(peak, strength);
                powerSum += specularPower[i] * strength;
                weightSum += strength;
            }
            if (peak < MinSpecular)
                specularNote = ", no specular";
            else
            {
                specularScale = MathF.Max(1f, peak);
                Rgba32[] specular = new Rgba32[specularWidth * specularHeight];
                for (int i = 0; i < specular.Length; i++)
                {
                    Vector3 c = specularColor[i] / specularScale;
                    specular[i] = new Rgba32(MaterialBaker.Srgb(c.X), MaterialBaker.Srgb(c.Y), MaterialBaker.Srgb(c.Z),
                        MathF.Log2(MathF.Max(specularPower[i], 1f)) / 8f);
                }
                specularImage = DdsTextures.Encode(specular, specularWidth, specularHeight, normalMap: false);
                specularNote = $", {specularWidth}x{specularHeight} specular (peak {peak:0.00}, power {powerSum / weightSum:0}, "
                    + (lightCompiled.Wide != null || lightCompiled.Runs != null ? $"{lightCompiled.RunsShared}/{lightCompiled.Length} shared)" : "unshared)");
            }
        }

        // A glow brighter than 1: the whole map divided by its peak (texels at or under 1 read back
        // from their 8-bit value, the brighter ones from their exact one), the peak its strength.
        float emissiveStrength = 1f;
        if (hasEmissive && glowPeaks.Max() > 1.001f)
        {
            emissiveStrength = glowPeaks.Max();
            float scale = 1f / emissiveStrength;
            for (int i = 0; i < emissive.Length; i++)
            {
                Rgba32 c = emissive[i];
                emissive[i] = new Rgba32(MaterialBaker.Srgb(MaterialBaker.Linear(c.R / 255f) * scale),
                    MaterialBaker.Srgb(MaterialBaker.Linear(c.G / 255f) * scale), MaterialBaker.Srgb(MaterialBaker.Linear(c.B / 255f) * scale), 1f);
            }
            foreach (List<(int Index, Vector3 Glow)> row in brightTexels)
            {
                foreach ((int index, Vector3 glow) in row ?? [])
                    emissive[index] = new Rgba32(MaterialBaker.Srgb(glow.X * scale), MaterialBaker.Srgb(glow.Y * scale), MaterialBaker.Srgb(glow.Z * scale), 1f);
            }
        }
        string note = $"{width}x{height} from {baseMaterial.ObjectName.Instanced}"
            + (compiled.Wide != null || compiled.Runs != null ? $" ({compiled.RunsShared}/{compiled.Length} shared)" : "") + (cutout ? ", cutout" : "") + (hasEmissive ? ", emissive" : "")
            + (emissiveStrength > 1f ? $" (strength {emissiveStrength:0.##})" : "")
            + (depthPassClip > 0f ? $", translucent (depth pass at {depthPassClip:0.###})" : "")
            + specularNote;
        // Each encode is single-threaded, so the three run side by side.
        MemoryImage albedoImage = default;
        MemoryImage? normalImage = null, emissiveImage = null;
        Parallel.Invoke(ParallelLimits.Options,
            () => albedoImage = DdsTextures.Encode(albedo, width, height, normalMap: false),
            () => normalImage = hasNormal ? DdsTextures.Encode(normal, width, height, normalMap: true) : (MemoryImage?)null,
            () => emissiveImage = hasEmissive ? DdsTextures.Encode(emissive, width, height, normalMap: false) : (MemoryImage?)null);
        Result result = new Result(albedoImage, normalImage, emissiveImage, specularImage, specularScale, cutout, note,
            map, asm, slotTextures, width, height, baseMaterial, depthPassClip, emissiveStrength);
        Remember(key, result);
        return result;
    }

    // A texel's specular color and power, from the dominant light's shader lit along the normal
    // n: with the camera along n (R·L = 1), across it (R·L clamps to the shader's 0.0001), and
    // at PowerCosine. The first two differ by the color, the last two by the power. Each camera
    // runs again with the light off, and that is taken out first: some shaders add a glow that
    // follows the camera but not the light (the human faces' red rim, strongest across the
    // normal), which the solve would otherwise subtract from the color (leaving it cyan) and
    // read as a wide highlight.
    private static (Vector3 Color, float Power) MeasureSpecular(Machine machine, Vector2 uv, Vector3 n)
    {
        (Vector3 across, Vector3 tilted) = SpecularCameras(n);
        machine.RunLit(uv, n, n, across, tilted, out Vector4 full, out Vector4 none, out Vector4 partial);
        machine.SetLightColor(0f);
        machine.RunLit(uv, n, n, across, tilted, out Vector4 fullUnlit, out Vector4 noneUnlit, out Vector4 partialUnlit);
        machine.SetLightColor(1f);
        return SolveSpecular(full - fullUnlit, none - noneUnlit, partial - partialUnlit);
    }

    // A straight-on color capped at a little over what the 30° (near) and 45° (far) cameras'
    // darker sides predict for it (TiltedCameras); alpha stays the straight-on run's.
    private static Vector4 CapToViews(Vector4 straight, Vector4 near, Vector4 far)
    {
        // Never below the 30° view itself: the prediction only corrects for the falloff.
        Vector3 predicted = Vector3.Max(near.AsVector3() * 2f - far.AsVector3(), near.AsVector3());
        Vector3 cap = predicted * ViewCapScale + new Vector3(ViewCapOffset);
        return new Vector4(Vector3.Min(straight.AsVector3(), cap), straight.W);
    }

    // The tilted runs' darker side per tilt, folded in one run at a time (TiltedCameras' order:
    // the two 30° cameras, then the two 45° ones).
    private static void FoldTilted(int tilt, Vector4 color, ref Vector4 near, ref Vector4 far)
    {
        if (tilt == 0)
            near = color;
        else if (tilt == 1)
            near = Vector4.Min(near, color);
        else if (tilt == 2)
            far = color;
        else
            far = Vector4.Min(far, color);
    }

    // The cameras across the normal and at PowerCosine to it (the first run's is the normal).
    private static (Vector3 Across, Vector3 Tilted) SpecularCameras(Vector3 n)
    {
        Vector3 across = Vector3.Normalize(Vector3.Cross(n, MathF.Abs(n.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY));
        return (across, n * PowerCosine + across * MathF.Sqrt(1f - PowerCosine * PowerCosine));
    }

    // The color and power from the three runs' results.
    private static (Vector3 Color, float Power) SolveSpecular(Vector4 full, Vector4 none, Vector4 partial)
    {
        Vector3 color = Vector3.Max(full.AsVector3() - none.AsVector3(), Vector3.Zero);
        float strength = color.X + color.Y + color.Z;
        float measured = Vector3.Dot(partial.AsVector3() - none.AsVector3(), Vector3.One);
        // pow(PowerCosine, power) = measured / strength.
        float power = strength > 1e-5f && measured > 0f
            ? MathF.Log(MathF.Min(measured / strength, 1f)) / MathF.Log(PowerCosine)
            : 1f;
        return (color, Math.Clamp(float.IsFinite(power) ? power : 1f, 1f, MaxPower));
    }

    // Finished bakes by everything that decides their pixels, oldest dropped first past the
    // budget: most bakes are unique to one NPC, so only a little is worth keeping.
    private const long BakedBudget = 256L * 1024 * 1024;
    private static readonly Dictionary<string, Result> Baked = new();
    private static readonly Queue<(string Key, long Bytes)> BakedOrder = new();
    private static long _bakedBytes;

    private static void Remember(string key, Result result)
    {
        long bytes = result.Albedo.Content.Length + (result.Normal?.Content.Length ?? 0) + (result.Emissive?.Content.Length ?? 0)
            + (result.Specular?.Content.Length ?? 0);
        lock (Baked)
        {
            if (!Baked.TryAdd(key, result))
                return;
            BakedOrder.Enqueue((key, bytes));
            _bakedBytes += bytes;
            while (_bakedBytes > BakedBudget && BakedOrder.Count > 1)
            {
                (string oldest, long size) = BakedOrder.Dequeue();
                Baked.Remove(oldest);
                _bakedBytes -= size;
            }
        }
    }

    // The Material a material instance renders with. ME1 characters' instances hang off an
    // RvrEffectsMaterialUser (which layers combat effects), whose base material is imported
    // from BIOC_Materials.
    private static ExportEntry BaseMaterial(IMEPackage pcc, ExportEntry material)
    {
        for (ExportEntry current = material; current != null;)
        {
            if (current.ClassName == "Material")
                return current;
            PropertyCollection props = current.GetProperties();
            int next = current.ClassName == "RvrEffectsMaterialUser"
                ? props.GetProp<ObjectProperty>("m_pBaseMaterial")?.Value ?? 0
                : props.GetProp<ObjectProperty>("Parent")?.Value ?? 0;
            current = Resolve(current.FileRef, next);
        }
        return null;
    }

    // An export of the package, or the export an import names in the global material package
    // (or the import's own package file, when the game has one).
    private static ExportEntry Resolve(IMEPackage pcc, int uIndex)
    {
        if (pcc.TryGetUExport(uIndex, out ExportEntry export))
            return export;
        if (pcc.GetEntry(uIndex) is not ImportEntry import || pcc.FilePath == null)
            return null;
        string folder = Path.GetDirectoryName(pcc.FilePath)!;
        string own = import.InstancedFullPath.Split('.')[0] + ".pcc";
        foreach (string file in new[] { own, "BIOC_Materials.pcc" })
        {
            if (EntryScope.OpenShared(Path.Combine(folder, file))?.FindExport(import.InstancedFullPath) is ExportEntry found)
                return found;
        }
        // An LE2/LE3 area's persistent level, then the packages the game always has loaded (ME3's
        // placeable master, BIOG_APL_MASTER_MATERIAL, is in SFXGame).
        return TextureCache.AreaExport(pcc, import) ?? TextureCache.Resolve(pcc, uIndex);
    }

    // A texture's key in the run-wide caches (decoded texels, finished bakes): its game and path.
    // The path alone isn't unique: LE1, LE2, and LE3 each cook their own BIOG_KRO_HED_PROMorph
    // textures, and an ME3 krogan head baked with whichever game's mask a manifest run decoded
    // first (its crest lost its red; found by the creator's recoloring check, 0.56.0.8).
    internal static string TextureKey(ExportEntry texture) => $"{texture.Game}:{texture.InstancedFullPath}";

    // Where a material's compiled shaders may live: the character's package, the base
    // material's package, and the game's RefShaderCache.
    private static IEnumerable<ShaderCache> Caches(IMEPackage pcc, ExportEntry baseMaterial, string vertexFactory)
    {
        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (IMEPackage package in new[] { pcc, baseMaterial.FileRef })
        {
            if (package?.FilePath == null || !seen.Add(package.FilePath))
                continue;
            if (ShaderAnalysis.CacheOf(package) is ShaderCache cache)
                yield return cache;
        }
        string refCache = Path.Combine(Path.GetDirectoryName(pcc.FilePath)!, ShaderAnalysis.RefShaderCache);
        if (ShaderAnalysis.CacheOfFile(refCache, vertexFactory) is ShaderCache shared)
            yield return shared;
    }

    // A texture decoded to linear floats (sRGB textures decoded as the GPU would), sampled
    // bilinearly with wrapping.
    private sealed class Texels
    {
        public int Width, Height;
        private Vector4[] _data;

        // Lazy, so a texture shared by two materials decoding at once is still decoded only once,
        // without one lock holding up every other texture's decode.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Texels>> Cache = new();

        // Decoded textures are 16 bytes a texel (64 MB at 2048²), so the cache keeps only the
        // most recently used ones: enough for models that share an outfit or species textures,
        // without a full manifest run growing past what a player's machine can hold.
        private const long CacheBudget = 1L * 1024 * 1024 * 1024;
        private static readonly object TrimLock = new();
        private static long _clock;
        private long _lastUsed;
        private long Bytes => _data.LongLength * 16;

        public static Texels Load(ExportEntry texture)
        {
            Texels texels;
            try
            {
                texels = Cache.GetOrAdd(TextureKey(texture), _ => new Lazy<Texels>(() => Decode(texture))).Value;
            }
            catch
            {
                // A Lazy keeps its exception; let a later bake try this texture again.
                Cache.TryRemove(TextureKey(texture), out _);
                throw;
            }
            if (texels != null)
            {
                Interlocked.Exchange(ref texels._lastUsed, Interlocked.Increment(ref _clock));
                Trim();
            }
            return texels;
        }

        // Drops the least recently used textures past the budget. A bake still holding one keeps
        // its own reference.
        private static void Trim()
        {
            lock (TrimLock)
            {
                List<(string Key, Texels Texels)> loaded = Cache.Where(kv => kv.Value.IsValueCreated && kv.Value.Value != null)
                    .Select(kv => (kv.Key, Texels: kv.Value.Value)).ToList();
                long total = loaded.Sum(t => t.Texels.Bytes);
                foreach ((string key, Texels texels) in loaded.OrderBy(t => Interlocked.Read(ref t.Texels._lastUsed)))
                {
                    if (total <= CacheBudget)
                        break;
                    Cache.TryRemove(key, out _);
                    total -= texels.Bytes;
                }
            }
        }

        private static Texels Decode(ExportEntry texture)
        {
            MaterialBaker.Pixels pixels = MaterialBaker.Pixels.Load(texture);
            if (pixels == null)
                return null;
            // Converted in place: the decoded pixels belong to this texture alone.
            Texels texels = new Texels { Width = pixels.Width, Height = pixels.Height, _data = pixels.Data };
            texels._wrapX = (pixels.Width & (pixels.Width - 1)) == 0;
            texels._wrapY = (pixels.Height & (pixels.Height - 1)) == 0;
            if (MaterialBaker.IsSrgb(texture))
            {
                Vector4[] data = texels._data;
                Parallel.For(0, pixels.Height, ParallelLimits.Options, y =>
                {
                    for (int i = y * pixels.Width, end = i + pixels.Width; i < end; i++)
                        data[i] = new Vector4(MaterialBaker.Linear(data[i].AsVector3()), data[i].W);
                });
            }
            return texels;
        }

        // Power-of-two sides wrap with a mask (the same result as the modulo, much cheaper).
        private bool _wrapX, _wrapY;

        public Vector4 Sample(float u, float v)
        {
            float fx = u * Width - 0.5f, fy = v * Height - 0.5f;
            int x0 = (int)MathF.Floor(fx), y0 = (int)MathF.Floor(fy);
            float tx = fx - x0, ty = fy - y0;
            int xa = WrapX(x0), xb = WrapX(x0 + 1);
            int ya = WrapY(y0) * Width, yb = WrapY(y0 + 1) * Width;
            return Vector4.Lerp(Vector4.Lerp(_data[ya + xa], _data[ya + xb], tx), Vector4.Lerp(_data[yb + xa], _data[yb + xb], tx), ty);
        }

        // Eight bilinear samples at once, with the same float operations as Sample (Vector4.Lerp
        // is MultiplyAddEstimate(a, 1 - t, b · t), fused where the CPU has FMA, as here) and
        // the texel reads lane by lane. Sides that aren't powers of two, and coordinates too far
        // out or not numbers (where int conversion could differ), go through Sample.
        public Quad SampleWide(Vector256<float> u, Vector256<float> v)
        {
            Vector256<float> fx = u * Vector256.Create((float)Width) - Vector256.Create(0.5f);
            Vector256<float> fy = v * Vector256.Create((float)Height) - Vector256.Create(0.5f);
            Vector256<float> limit = Vector256.Create(1e9f);
            if (!_wrapX || !_wrapY || !Vector256.LessThanAll(Vector256.Abs(fx), limit) || !Vector256.LessThanAll(Vector256.Abs(fy), limit))
                return SampleLanes(u, v);

            Vector256<float> floorX = Vector256.Floor(fx), floorY = Vector256.Floor(fy);
            Vector256<float> tx = fx - floorX, ty = fy - floorY;
            Vector256<int> x0 = Vector256.ConvertToInt32(floorX), y0 = Vector256.ConvertToInt32(floorY);
            Vector256<int> maskX = Vector256.Create(Width - 1), maskY = Vector256.Create(Height - 1), one = Vector256<int>.One;
            Vector256<int> xa = x0 & maskX, xb = (x0 + one) & maskX;
            Vector256<int> ya = (y0 & maskY) * Vector256.Create(Width), yb = ((y0 + one) & maskY) * Vector256.Create(Width);

            // The four taps' texels, by channel and lane.
            Span<float> taps = stackalloc float[4 * 4 * Lanes];
            Span<Vector256<int>> corners = stackalloc Vector256<int>[4];
            corners[0] = ya + xa;
            corners[1] = ya + xb;
            corners[2] = yb + xa;
            corners[3] = yb + xb;
            for (int corner = 0; corner < 4; corner++)
                for (int lane = 0; lane < Lanes; lane++)
                {
                    Vector4 texel = _data[corners[corner].GetElement(lane)];
                    int at = corner * 4 * Lanes + lane;
                    taps[at] = texel.X;
                    taps[at + Lanes] = texel.Y;
                    taps[at + 2 * Lanes] = texel.Z;
                    taps[at + 3 * Lanes] = texel.W;
                }
            return new Quad
            {
                X = Channel(taps, 0, tx, ty), Y = Channel(taps, 1, tx, ty), Z = Channel(taps, 2, tx, ty), W = Channel(taps, 3, tx, ty),
            };
        }

        private static Vector256<float> Channel(ReadOnlySpan<float> taps, int c, Vector256<float> tx, Vector256<float> ty)
        {
            Vector256<float> Tap(ReadOnlySpan<float> all, int corner) => Vector256.Create<float>(all.Slice((corner * 4 + c) * Lanes, Lanes));
            return Lerp(Lerp(Tap(taps, 0), Tap(taps, 1), tx), Lerp(Tap(taps, 2), Tap(taps, 3), tx), ty);
        }

        private static Vector256<float> Lerp(Vector256<float> a, Vector256<float> b, Vector256<float> t) =>
            Vector256.MultiplyAddEstimate(a, Vector256<float>.One - t, b * t);

        // Eight samples through Sample, lane by lane.
        public Quad SampleLanes(Vector256<float> u, Vector256<float> v)
        {
            Span<float> x = stackalloc float[Lanes], y = stackalloc float[Lanes], z = stackalloc float[Lanes], w = stackalloc float[Lanes];
            for (int i = 0; i < Lanes; i++)
            {
                Vector4 s = Sample(u.GetElement(i), v.GetElement(i));
                x[i] = s.X;
                y[i] = s.Y;
                z[i] = s.Z;
                w[i] = s.W;
            }
            return new Quad { X = Vector256.Create<float>(x), Y = Vector256.Create<float>(y), Z = Vector256.Create<float>(z), W = Vector256.Create<float>(w) };
        }

        private int WrapX(int i) => _wrapX ? i & (Width - 1) : Wrap(i, Width);
        private int WrapY(int i) => _wrapY ? i & (Height - 1) : Wrap(i, Height);
        private static int Wrap(int i, int n) => ((i % n) + n) % n;
    }

    // ---------------------------------------------------------------
    // The shader, parsed once
    // ---------------------------------------------------------------

    private enum Kind { Temp, Input, Output, Constant, Literal, Null }

    private sealed class Operand
    {
        public Kind Kind;
        public int Index;
        public int[] Swizzle = [0, 1, 2, 3];
        public bool Negate, Absolute;
        public Vector4 Value;
        public bool[] Mask = [true, true, true, true];
        public bool Identity => Swizzle[0] == 0 && Swizzle[1] == 1 && Swizzle[2] == 2 && Swizzle[3] == 3;
        public bool FullMask => Mask[0] && Mask[1] && Mask[2] && Mask[3];
    }

    // Opcodes the machine runs; anything else is Unsupported and throws when reached, as before.
    private enum OpCode
    {
        Unsupported, DiscardNz, DiscardZ, Sample, Mov, Add, Mul, Mad, Div, Min, Max, Sqrt, Rsq, Log, Exp, Frc,
        RoundNe, RoundNi, RoundPi, RoundZ, Dp2, Dp3, Dp4, Lt, Ge, Eq, Ne, Movc, And, Or, Sincos, Deriv,
    }

    private static readonly Dictionary<string, OpCode> Codes = new()
    {
        ["discard_nz"] = OpCode.DiscardNz, ["discard_z"] = OpCode.DiscardZ,
        ["sample"] = OpCode.Sample, ["sample_indexable"] = OpCode.Sample, ["sample_l"] = OpCode.Sample,
        ["sample_b"] = OpCode.Sample, ["sample_d"] = OpCode.Sample,
        ["mov"] = OpCode.Mov, ["add"] = OpCode.Add, ["mul"] = OpCode.Mul, ["mad"] = OpCode.Mad, ["div"] = OpCode.Div,
        ["min"] = OpCode.Min, ["max"] = OpCode.Max, ["sqrt"] = OpCode.Sqrt, ["rsq"] = OpCode.Rsq, ["log"] = OpCode.Log,
        ["exp"] = OpCode.Exp, ["frc"] = OpCode.Frc, ["round_ne"] = OpCode.RoundNe, ["round_ni"] = OpCode.RoundNi,
        ["round_pi"] = OpCode.RoundPi, ["round_z"] = OpCode.RoundZ, ["dp2"] = OpCode.Dp2, ["dp3"] = OpCode.Dp3,
        ["dp4"] = OpCode.Dp4, ["lt"] = OpCode.Lt, ["ge"] = OpCode.Ge, ["eq"] = OpCode.Eq, ["ne"] = OpCode.Ne,
        ["movc"] = OpCode.Movc, ["and"] = OpCode.And, ["or"] = OpCode.Or, ["sincos"] = OpCode.Sincos,
    };

    private sealed class Instruction
    {
        public string Op;
        public OpCode Code;
        public bool Saturate;
        public Operand[] Operands;
        public int Resource = -1;
    }

    private sealed class Program
    {
        private static readonly Regex SignatureRow = new(@"^//\s+(\w+)\s+(\d+)\s+[xyzw]+\s+(\d+)\s+\w+\s+\w+");
        private static readonly Regex CbufferField = new(@"^//\s+\w+\s+(\w+)(\[\d+\])?;\s*// Offset:\s+(\d+)\s+Size:\s+(\d+)");
        private static readonly Regex Binding = new(@"^//\s+(\S+)\s+texture\s+\S+\s+(\S+)\s+t(\d+)\s");
        private static readonly Regex OperandPattern = new(@"^(?<neg>-)?(?<abs>\|)?(?<reg>[a-z]+)(?<num>\d+)?(\[(?<idx>\d+)\])?(\.(?<swz>[xyzw]+))?\|?$");

        public readonly List<Instruction> Code = new();
        public readonly int Temps;
        // Input register -> what it carries (semantic name + index).
        public readonly Dictionary<int, string> Inputs = new();
        // Resource register -> texture slot (-1: a cubemap or something else, sampled as black).
        public readonly Dictionary<int, int> Resources = new();
        public IEnumerable<int> TextureSlots => Resources.Values.Where(s => s >= 0).Distinct();
        private readonly List<(string Name, int Offset, int Size)> _fields = new();
        private readonly HashSet<int> _outputs = new();

        public bool Writes(int output) => _outputs.Contains(output);

        public Program(string asm)
        {
            string section = "";
            bool started = false;
            foreach (string raw in asm.Split('\n'))
            {
                string line = raw.Trim();
                if (!started)
                {
                    if (line.StartsWith("// Input signature"))
                        section = "input";
                    else if (line.StartsWith("// Output signature"))
                        section = "output";
                    else if (line.StartsWith("// Buffer Definitions"))
                        section = "cbuffer";
                    else if (line.StartsWith("// Resource Bindings"))
                        section = "bindings";
                    Match m;
                    if (section == "input" && (m = SignatureRow.Match(line)).Success)
                        Inputs[int.Parse(m.Groups[3].Value)] = m.Groups[1].Value + m.Groups[2].Value;
                    else if (section == "cbuffer" && (m = CbufferField.Match(line)).Success)
                        _fields.Add((m.Groups[1].Value, int.Parse(m.Groups[3].Value), int.Parse(m.Groups[4].Value)));
                    else if (section == "bindings" && (m = Binding.Match(line)).Success)
                    {
                        Match slot = Regex.Match(m.Groups[1].Value, @"^Texture2D_(\d+)$");
                        Resources[int.Parse(m.Groups[3].Value)] = slot.Success ? int.Parse(slot.Groups[1].Value) : -1;
                    }
                    started = line.StartsWith("ps_");
                    continue;
                }
                if (line.Length == 0 || line.StartsWith("//"))
                    continue;
                if (line == "ret")
                    break;
                if (line.StartsWith("dcl_temps "))
                {
                    Temps = int.Parse(line["dcl_temps ".Length..]);
                    continue;
                }
                if (line.StartsWith("dcl_"))
                    continue;
                Code.Add(Parse(line));
            }
        }

        private Instruction Parse(string line)
        {
            int space = line.IndexOf(' ');
            string opcode = space < 0 ? line : line[..space];
            bool saturate = opcode.EndsWith("_sat");
            string op = saturate ? opcode[..^4] : opcode;
            // "sample_indexable(texture2d)(float,float,float,float)" -> "sample_indexable"
            op = op.Split('(')[0];
            List<string> texts = space < 0 ? new() : SplitOperands(line[(space + 1)..]);
            // Screen-space derivatives are zero over a flat texel grid.
            OpCode code = Codes.TryGetValue(op, out OpCode known) ? known : op.StartsWith("deriv_") ? OpCode.Deriv : OpCode.Unsupported;
            Instruction instruction = new Instruction { Op = op, Code = code, Saturate = saturate, Operands = new Operand[texts.Count] };
            for (int i = 0; i < texts.Count; i++)
            {
                Match t = OperandPattern.Match(texts[i]);
                if (t.Success && t.Groups["reg"].Value == "t")
                {
                    // A texture resource: its swizzle picks the sampled channels.
                    instruction.Resource = int.Parse(t.Groups["num"].Value);
                    instruction.Operands[i] = new Operand { Kind = Kind.Null, Swizzle = Swizzle(t.Groups["swz"].Success ? t.Groups["swz"].Value : "xyzw") };
                    continue;
                }
                instruction.Operands[i] = ParseOperand(texts[i]);
            }
            return instruction;
        }

        private Operand ParseOperand(string text)
        {
            if (text == "null")
                return new Operand { Kind = Kind.Null };
            if (text.StartsWith("l("))
            {
                float[] values = text[2..^1].Split(',').Select(p => LiteralComponent(p.Trim())).ToArray();
                Vector4 v = values.Length == 1 ? new Vector4(values[0]) : new Vector4(values[0], values[1], values[2], values[3]);
                return new Operand { Kind = Kind.Literal, Value = v };
            }
            Match m = OperandPattern.Match(text);
            if (!m.Success)
                throw new NotSupportedException($"operand {text}");
            string reg = m.Groups["reg"].Value;
            string swizzle = m.Groups["swz"].Success ? m.Groups["swz"].Value : "xyzw";
            Operand operand = new Operand
            {
                Negate = m.Groups["neg"].Success,
                Absolute = m.Groups["abs"].Success,
                Swizzle = Swizzle(swizzle),
                Mask = [swizzle.Contains('x'), swizzle.Contains('y'), swizzle.Contains('z'), swizzle.Contains('w')],
            };
            int number = m.Groups["num"].Success ? int.Parse(m.Groups["num"].Value) : 0;
            switch (reg)
            {
                case "r":
                    operand.Kind = Kind.Temp;
                    operand.Index = number;
                    break;
                case "o":
                    operand.Kind = Kind.Output;
                    operand.Index = number;
                    _outputs.Add(number);
                    break;
                case "v":
                    operand.Kind = Kind.Input;
                    operand.Index = number;
                    break;
                // Samplers only carry filtering state.
                case "s":
                    operand.Kind = Kind.Null;
                    break;
                case "cb" when number == 0 && m.Groups["idx"].Success:
                    operand.Kind = Kind.Constant;
                    operand.Index = int.Parse(m.Groups["idx"].Value);
                    break;
                default:
                    throw new NotSupportedException($"operand {text}");
            }
            return operand;
        }

        // The constant buffer, a float4 per register: the material's uniforms, an identity
        // view matrix (so o2 is the tangent-space normal), and zero for the rest. Ambient is
        // set per run by the machine.
        public int AmbientRegister = -1;
        // LightColorAndFalloffExponent's register (white here); the specular bake turns it off
        // per run to tell the light's part from what the shader draws without it.
        public int LightColorRegister = -1;

        public float[] Constants(Func<int, double[]> vector, Func<int, double[]> scalar)
        {
            int size = _fields.Count == 0 ? 0 : _fields.Max(f => f.Offset + f.Size);
            float[] cb = new float[(size + 15) / 16 * 4 + 4];
            foreach ((string name, int offset, int fieldSize) in _fields)
            {
                Match slot;
                if ((slot = Regex.Match(name, @"^UniformPixelVector_(\d+)$")).Success)
                {
                    double[] value = vector(int.Parse(slot.Groups[1].Value));
                    for (int c = 0; c < 4; c++)
                        cb[offset / 4 + c] = (float)value[Math.Min(c, value.Length - 1)];
                }
                else if ((slot = Regex.Match(name, @"^UniformPixelScalar_(\d+)$")).Success)
                    cb[offset / 4] = (float)scalar(int.Parse(slot.Groups[1].Value))[0];
                // ME2 and ME3 pack four scalars a register (4k to 4k + 3).
                else if ((slot = Regex.Match(name, @"^UniformPixelScalars_(\d+)$")).Success)
                {
                    for (int c = 0; c < fieldSize / 4; c++)
                        cb[offset / 4 + c] = (float)scalar(int.Parse(slot.Groups[1].Value) * 4 + c)[0];
                }
                else if (name == "WorldToViewMatrix")
                {
                    for (int row = 0; row < 3; row++)
                        cb[offset / 4 + row * 4 + row] = 1f;
                }
                else if (name == "AmbientColorAndSkyFactor")
                    AmbientRegister = offset / 16;
                else if (name == "LightColorAndFalloffExponent")
                {
                    // A white light, for the specular bake.
                    LightColorRegister = offset / 16;
                    for (int c = 0; c < 4; c++)
                        cb[offset / 4 + c] = 1f;
                }
            }
            return cb;
        }

        private static int[] Swizzle(string s)
        {
            string full = s.Length == 1 ? new string(s[0], 4) : s.PadRight(4, s[^1]);
            return full.Select(c => "xyzw".IndexOf(c)).ToArray();
        }

        private static float LiteralComponent(string text)
        {
            if (text.Contains('.') || text.Contains('e') || text.Contains('E'))
                return float.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
            uint bits = text.StartsWith("0x")
                ? uint.Parse(text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                : unchecked((uint)int.Parse(text, CultureInfo.InvariantCulture));
            return BitConverter.UInt32BitsToSingle(bits);
        }

        private static List<string> SplitOperands(string text)
        {
            List<string> operands = new List<string>();
            int depth = 0, start = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '(')
                    depth++;
                else if (text[i] == ')')
                    depth--;
                else if (text[i] == ',' && depth == 0)
                {
                    operands.Add(text[start..i].Trim());
                    start = i + 1;
                }
            }
            operands.Add(text[start..].Trim());
            return operands;
        }
    }

    // ---------------------------------------------------------------
    // Running it: compiled once per bake, run by one machine per thread
    // ---------------------------------------------------------------

    // A stretch of the shader: reads the registers from r and o, runs, and writes them back
    // (also when it discards, returning false).
    private delegate bool Segment(Vector4[] v, Vector4[] cb, Vector4[] r, Vector4[] o);

    // The shader turned into .NET code. These shaders never branch, so each instruction becomes
    // straight-line math over locals, and the JIT compiles the whole thing to native code instead
    // of the bake interpreting every instruction at every texel. The math is the same float
    // operations the interpreter did, so the bakes are bit-identical.
    private sealed class CompiledShader
    {
        public readonly int AmbientRegister, LightColorRegister, Temps, Inputs, ConstantCount, Length;
        // Without Runs: everything before the first read of AmbientColorAndSkyFactor is the same
        // at either ambient, so it runs once per texel and only the rest runs twice.
        public readonly int Split;
        public readonly Segment Prefix, Suffix;
        // The runs in one (RunsCompiler), when they can be: the base pass's two ambients or the
        // specular bake's three cameras. Else Prefix and Suffix, the whole shader each run.
        public readonly Runs Runs;
        // How many instructions the runs share (run once, not once per run).
        public readonly int RunsShared;
        // Eight texels at a time (WideCompiler), with its constants and number of runs: the base
        // pass's two ambients (one when it reads none) or the specular's three cameras.
        public readonly Wide Wide;
        public readonly Vector256<float>[] WideConstants;
        public readonly int WideRuns;
        // What the vertex shader would pass (TEXCOORD0, the UV, is set per texel).
        public readonly Vector4[] InputValues;
        public readonly int[] UvRegisters;
        // The tangent-space light vector and camera vector (TEXCOORD6), set per run by the
        // specular bake (`lit`). The light vector is TEXCOORD4, except in translucent materials,
        // which pass it in TEXCOORD3 and their fog in TEXCOORD4.
        public readonly int[] LightRegisters, CameraRegisters;

        public CompiledShader(Program program, float[] constants, Dictionary<int, Texels> slots, bool lit = false, bool wide = true)
        {
            Instruction[] code = program.Code.ToArray();
            Length = code.Length;
            AmbientRegister = program.AmbientRegister;
            LightColorRegister = program.LightColorRegister;
            Temps = Math.Max(program.Temps, 1);
            ConstantCount = constants.Length / 4;

            Split = code.Length;
            int inputs = program.Inputs.Keys.DefaultIfEmpty(0).Max() + 1;
            Texels[] textures = new Texels[code.Length];
            for (int i = 0; i < code.Length; i++)
            {
                Instruction ins = code[i];
                foreach (Operand o in ins.Operands)
                {
                    if (o.Kind == Kind.Input)
                        inputs = Math.Max(inputs, o.Index + 1);
                    if (o.Kind == Kind.Constant && o.Index == AmbientRegister && i < Split)
                        Split = i;
                }
                // Cubemaps (reflections) and unknown textures sample black, as in the level bakes.
                if (ins.Code == OpCode.Sample && program.Resources.TryGetValue(ins.Resource, out int slot) && slot >= 0)
                    slots.TryGetValue(slot, out textures[i]);
            }
            Inputs = inputs;

            // An identity tangent frame (tangent +X, normal +Z, binormal sign +1), a camera
            // straight down the normal, and white.
            InputValues = new Vector4[inputs];
            List<int> uvRegisters = new List<int>();
            foreach ((int register, string semantic) in program.Inputs)
            {
                if (semantic == "TEXCOORD0")
                    uvRegisters.Add(register);
                InputValues[register] = semantic switch
                {
                    "TEXCOORD10" => new Vector4(1f, 0f, 0f, 0f),
                    "TEXCOORD11" => new Vector4(0f, 0f, 1f, 1f),
                    "TEXCOORD6" or "TEXCOORD7" => new Vector4(0f, 0f, 1f, 0f),
                    // Translucent materials' height fog: nothing added (xyz), the color kept
                    // whole (w). Zero made their whole result black (the hair). Opaque lit
                    // shaders read their light vector here instead, set per run.
                    "TEXCOORD4" => new Vector4(0f, 0f, 0f, 1f),
                    "COLOR0" => Vector4.One,
                    "SV_IsFrontFace0" => new Vector4(BitConverter.UInt32BitsToSingle(0xFFFFFFFF)),
                    _ => Vector4.Zero,
                };
            }
            UvRegisters = uvRegisters.ToArray();
            bool translucent = lit && program.Inputs.ContainsValue("TEXCOORD3");
            string lightSemantic = translucent ? "TEXCOORD3" : "TEXCOORD4";
            LightRegisters = program.Inputs.Where(kv => kv.Value == lightSemantic).Select(kv => kv.Key).ToArray();
            CameraRegisters = program.Inputs.Where(kv => kv.Value == "TEXCOORD6").Select(kv => kv.Key).ToArray();

            Func<Operand, bool> camera = op => op.Kind == Kind.Input && CameraRegisters.Contains(op.Index);
            Func<Operand, bool> ambient = op => op.Kind == Kind.Constant && op.Index == AmbientRegister;
            if (WideEnabled && wide)
            {
                WideRuns = lit ? 3 : AmbientRegister >= 0 ? 2 : 1;
                Wide = WideCompiler.Compile(this, code, textures, WideRuns, lit ? camera : AmbientRegister >= 0 ? ambient : _ => false,
                    constants, out WideConstants, out RunsShared);
            }
            if (Wide == null && lit)
                Runs = RunsCompiler.Compile(this, code, textures, 3, camera, out RunsShared);
            else if (Wide == null && AmbientRegister >= 0)
                Runs = RunsCompiler.Compile(this, code, textures, 2, ambient, out RunsShared);
            if (Wide == null && Runs == null)
            {
                Prefix = new SegmentCompiler(this, code, textures).Compile(0, Split);
                Suffix = new SegmentCompiler(this, code, textures).Compile(Split, code.Length);
            }
        }
    }

    private sealed class SegmentCompiler
    {
        private readonly CompiledShader _shader;
        private readonly Instruction[] _code;
        private readonly Texels[] _textures;
        private readonly ParameterExpression _v = Expression.Parameter(typeof(Vector4[]), "v");
        private readonly ParameterExpression _cb = Expression.Parameter(typeof(Vector4[]), "cb");
        private readonly ParameterExpression _rArray = Expression.Parameter(typeof(Vector4[]), "r");
        private readonly ParameterExpression _oArray = Expression.Parameter(typeof(Vector4[]), "o");
        private readonly ParameterExpression[] _r, _o;
        private readonly LabelTarget _return = Expression.Label(typeof(bool), "done");

        public SegmentCompiler(CompiledShader shader, Instruction[] code, Texels[] textures)
        {
            _shader = shader;
            _code = code;
            _textures = textures;
            _r = Enumerable.Range(0, shader.Temps).Select(i => Expression.Variable(typeof(Vector4), $"r{i}")).ToArray();
            _o = Enumerable.Range(0, 8).Select(i => Expression.Variable(typeof(Vector4), $"o{i}")).ToArray();
        }

        public Segment Compile(int from, int to)
        {
            List<Expression> body = new List<Expression>();
            for (int i = 0; i < _r.Length; i++)
                body.Add(Expression.Assign(_r[i], Expression.ArrayIndex(_rArray, Expression.Constant(i))));
            for (int i = 0; i < _o.Length; i++)
                body.Add(Expression.Assign(_o[i], Expression.ArrayIndex(_oArray, Expression.Constant(i))));
            for (int i = from; i < to; i++)
                body.Add(Emit(i));
            body.Add(Store());
            body.Add(Expression.Label(_return, Expression.Constant(true)));
            BlockExpression block = Expression.Block(typeof(bool), _r.Concat(_o), body);
            return Expression.Lambda<Segment>(block, _v, _cb, _rArray, _oArray).Compile();
        }

        // Writes every register back to the arrays.
        private Expression Store()
        {
            List<Expression> writes = new List<Expression>();
            for (int i = 0; i < _r.Length; i++)
                writes.Add(Expression.Assign(Expression.ArrayAccess(_rArray, Expression.Constant(i)), _r[i]));
            for (int i = 0; i < _o.Length; i++)
                writes.Add(Expression.Assign(Expression.ArrayAccess(_oArray, Expression.Constant(i)), _o[i]));
            return Expression.Block(writes);
        }

        private Expression Emit(int index)
        {
            Instruction ins = _code[index];
            Operand[] o = ins.Operands;
            switch (ins.Code)
            {
                case OpCode.DiscardNz:
                case OpCode.DiscardZ:
                    return Expression.IfThen(Discards(ins, Read), Discard());
                case OpCode.Sincos:
                {
                    // Both results come from the source as it was before either write.
                    ParameterExpression x = Expression.Variable(typeof(Vector4), "x");
                    List<Expression> steps = new List<Expression> { Expression.Assign(x, Read(o[2])) };
                    if (o[0].Kind != Kind.Null)
                        steps.Add(Write(o[0], Op(nameof(Ops.Sin), x), ins.Saturate));
                    if (o[1].Kind != Kind.Null)
                        steps.Add(Write(o[1], Op(nameof(Ops.Cos), x), ins.Saturate));
                    steps.Add(Expression.Empty());
                    return Expression.Block(new[] { x }, steps);
                }
                case OpCode.Unsupported:
                    return Unsupported(ins);
                default:
                    return Write(o[0], Computed(ins, _textures[index], Read), ins.Saturate);
            }
        }

        private Expression Discard() => Expression.Block(Store(), Expression.Return(_return, Expression.Constant(false)));

        private Expression Read(Operand op) => Modified(op, op.Kind switch
        {
            Kind.Temp => _r[op.Index],
            Kind.Output => _o[op.Index],
            Kind.Input => op.Index < _shader.Inputs ? Expression.ArrayIndex(_v, Expression.Constant(op.Index)) : Expression.Constant(Vector4.Zero),
            Kind.Constant => op.Index < _shader.ConstantCount ? Expression.ArrayIndex(_cb, Expression.Constant(op.Index)) : Expression.Constant(Vector4.Zero),
            Kind.Literal => Expression.Constant(op.Value),
            _ => Expression.Constant(Vector4.Zero),
        });

        private Expression Write(Operand op, Expression value, bool saturate)
        {
            ParameterExpression bank = op.Kind == Kind.Temp ? _r[op.Index] : op.Kind == Kind.Output ? _o[op.Index] : null;
            return bank == null ? Expression.Empty() : Expression.Assign(bank, Written(op, bank, value, saturate));
        }
    }

    // A shader run several times at one texel with only one operand changing between runs: the
    // base pass's ambient (0 for the emissive, 1 for the lit color) and the specular bake's camera
    // vector (three runs). What doesn't depend on that operand runs once; the rest runs once per
    // run, each in its own copy of the registers. These are the same float operations as running
    // the whole shader each time, so the results are the same. variants[k] is the operand's value
    // in run k; outputs gets each run's o0 and o2 (2k and 2k + 1); false when it discards.
    private delegate bool Runs(Vector4[] v, Vector4[] variants, Vector4[] cb, Vector4[] outputs);

    private sealed class RunsCompiler
    {
        private readonly CompiledShader _shader;
        private readonly Instruction[] _code;
        private readonly Texels[] _textures;
        private readonly int _runs;
        // The operand that changes between runs.
        private readonly Func<Operand, bool> _variant;
        private readonly ParameterExpression _v = Expression.Parameter(typeof(Vector4[]), "v");
        private readonly ParameterExpression _variants = Expression.Parameter(typeof(Vector4[]), "variants");
        private readonly ParameterExpression _cb = Expression.Parameter(typeof(Vector4[]), "cb");
        private readonly ParameterExpression _outputs = Expression.Parameter(typeof(Vector4[]), "outputs");
        // Each run's registers. A register is either shared (run 0's copy holds it for every run)
        // or per run (every copy holds its run's whole value), and each component knows whether
        // it differs between runs: the compiler packs unrelated values into one register's
        // components, so a camera-dependent .xyz mustn't make the .w beside it look dependent.
        private readonly ParameterExpression[][] _r, _o;
        private readonly bool[] _perRunR, _perRunO;
        private readonly bool[,] _variesR, _variesO;
        private readonly LabelTarget _done = Expression.Label(typeof(bool), "done");
        private bool _discardVaries;
        private int _shared;

        private RunsCompiler(CompiledShader shader, Instruction[] code, Texels[] textures, int runs, Func<Operand, bool> variant)
        {
            _variant = variant;
            _shader = shader;
            _code = code;
            _textures = textures;
            _runs = runs;
            _r = Enumerable.Range(0, runs).Select(k => Enumerable.Range(0, shader.Temps)
                .Select(i => Expression.Variable(typeof(Vector4), $"r{i}_{k}")).ToArray()).ToArray();
            _o = Enumerable.Range(0, runs).Select(k => Enumerable.Range(0, 8)
                .Select(i => Expression.Variable(typeof(Vector4), $"o{i}_{k}")).ToArray()).ToArray();
            _perRunR = new bool[shader.Temps];
            _perRunO = new bool[8];
            _variesR = new bool[shader.Temps, 4];
            _variesO = new bool[8, 4];
        }

        // Null when a discard depends on the variant: the runs could end at different points, so
        // the shader runs whole each time instead.
        public static Runs Compile(CompiledShader shader, Instruction[] code, Texels[] textures, int runs, Func<Operand, bool> variant,
            out int shared)
        {
            shared = 0;
            RunsCompiler compiler = new RunsCompiler(shader, code, textures, runs, variant);
            List<ParameterExpression> registers = compiler._r.SelectMany(bank => bank).Concat(compiler._o.SelectMany(bank => bank)).ToList();
            // Every register starts at zero, as the machine clears them before a run.
            List<Expression> body = registers.Select(register => (Expression)Expression.Assign(register, Expression.Constant(Vector4.Zero))).ToList();
            for (int i = 0; i < code.Length; i++)
                body.Add(compiler.Emit(i));
            if (compiler._discardVaries)
                return null;
            shared = compiler._shared;
            body.Add(compiler.StoreOutputs());
            body.Add(Expression.Label(compiler._done, Expression.Constant(true)));
            BlockExpression block = Expression.Block(typeof(bool), registers, body);
            return Expression.Lambda<Runs>(block, compiler._v, compiler._variants, compiler._cb, compiler._outputs).Compile();
        }

        private Expression Emit(int index)
        {
            Instruction ins = _code[index];
            Operand[] o = ins.Operands;
            if (ins.Code == OpCode.Unsupported)
                return Unsupported(ins);
            if (ins.Code is OpCode.DiscardNz or OpCode.DiscardZ)
            {
                if (Varies(o[0]))
                {
                    _discardVaries = true;
                    return Expression.Empty();
                }
                return Expression.IfThen(Discards(ins, op => Read(op, 0)),
                    Expression.Block(StoreOutputs(), Expression.Return(_done, Expression.Constant(false))));
            }

            bool sincos = ins.Code == OpCode.Sincos;
            Operand[] sources = sincos ? [o[2]] : o[1..];
            Operand[] destinations = (sincos ? new[] { o[0], o[1] } : [o[0]]).Where(d => d.Kind is Kind.Temp or Kind.Output).ToArray();
            bool varies = sources.Any(Varies);
            int copies = varies ? _runs : 1;
            if (!varies)
                _shared++;

            // Every copy's new values first, then the writes, so no copy reads another's write.
            List<ParameterExpression> temps = new List<ParameterExpression>();
            List<Expression> steps = new List<Expression>();
            ParameterExpression[,] values = new ParameterExpression[copies, destinations.Length];
            for (int k = 0; k < copies; k++)
            {
                int run = k;
                Func<Operand, Expression> read = op => Read(op, run);
                Expression[] results;
                if (sincos)
                {
                    ParameterExpression x = Expression.Variable(typeof(Vector4), "x");
                    temps.Add(x);
                    steps.Add(Expression.Assign(x, read(o[2])));
                    results = destinations.Select(d => Op(d == o[0] ? nameof(Ops.Sin) : nameof(Ops.Cos), x)).ToArray();
                }
                else
                    results = destinations.Length == 0 ? [] : [Computed(ins, _textures[index], read)];
                for (int d = 0; d < destinations.Length; d++)
                {
                    values[k, d] = Expression.Variable(typeof(Vector4), "w");
                    temps.Add(values[k, d]);
                    steps.Add(Expression.Assign(values[k, d], results[d]));
                }
            }

            for (int d = 0; d < destinations.Length; d++)
            {
                Operand destination = destinations[d];
                bool perRun = PerRun(destination);
                // A run's own value goes to its own copy, so a shared register becomes per run
                // (its unwritten components taken from run 0's copy); a shared value goes to
                // every copy of a per-run register, else only to run 0's.
                // Run 0's copy is written last: the others may still read it.
                if (varies || perRun)
                {
                    for (int k = _runs - 1; k >= 0; k--)
                        steps.Add(Expression.Assign(Bank(destination, k),
                            Written(destination, Bank(destination, perRun ? k : 0), values[varies ? k : 0, d], ins.Saturate)));
                }
                else
                    steps.Add(Expression.Assign(Bank(destination, 0), Written(destination, Bank(destination, 0), values[0, d], ins.Saturate)));

                bool[,] flags = destination.Kind == Kind.Temp ? _variesR : _variesO;
                bool anyVaries = false;
                for (int c = 0; c < 4; c++)
                {
                    if (destination.Mask[c])
                        flags[destination.Index, c] = varies;
                    anyVaries |= flags[destination.Index, c];
                }
                // Once no component differs, every copy holds the same value, so run 0's will do.
                SetPerRun(destination, varies || (perRun && anyVaries));
            }
            steps.Add(Expression.Empty());
            return Expression.Block(temps, steps);
        }

        // Whether a source's value differs between runs: any component it reads does.
        private bool Varies(Operand op)
        {
            if (_variant(op))
                return true;
            if (op.Kind is not (Kind.Temp or Kind.Output))
                return false;
            bool[,] flags = op.Kind == Kind.Temp ? _variesR : _variesO;
            return op.Swizzle.Any(c => flags[op.Index, c]);
        }

        private bool PerRun(Operand op) => op.Kind == Kind.Temp ? _perRunR[op.Index] : _perRunO[op.Index];

        private void SetPerRun(Operand op, bool perRun)
        {
            if (op.Kind == Kind.Temp)
                _perRunR[op.Index] = perRun;
            else
                _perRunO[op.Index] = perRun;
        }

        private ParameterExpression Bank(Operand op, int run) => op.Kind == Kind.Temp ? _r[run][op.Index] : _o[run][op.Index];

        // A register's value in this run: its own copy when it's per run, else run 0's.
        private Expression Current(Operand op, int run) => Bank(op, PerRun(op) ? run : 0);

        private Expression Read(Operand op, int run) => Modified(op, op.Kind switch
        {
            Kind.Temp or Kind.Output => Current(op, run),
            _ when _variant(op) => Expression.ArrayIndex(_variants, Expression.Constant(run)),
            Kind.Input => op.Index < _shader.Inputs ? Expression.ArrayIndex(_v, Expression.Constant(op.Index)) : Expression.Constant(Vector4.Zero),
            Kind.Constant => op.Index < _shader.ConstantCount ? Expression.ArrayIndex(_cb, Expression.Constant(op.Index)) : Expression.Constant(Vector4.Zero),
            Kind.Literal => Expression.Constant(op.Value),
            _ => Expression.Constant(Vector4.Zero),
        });

        // Each run's o0 and o2 as they stand at this point.
        private Expression StoreOutputs()
        {
            Operand o0 = new Operand { Kind = Kind.Output, Index = 0 }, o2 = new Operand { Kind = Kind.Output, Index = 2 };
            return Expression.Block(Enumerable.Range(0, _runs).SelectMany(k => new[]
            {
                (Expression)Expression.Assign(Expression.ArrayAccess(_outputs, Expression.Constant(2 * k)), Current(o0, k)),
                Expression.Assign(Expression.ArrayAccess(_outputs, Expression.Constant(2 * k + 1)), Current(o2, k)),
            }));
        }
    }

    // ---------------------------------------------------------------
    // The instructions' expressions, shared by both compilers
    // ---------------------------------------------------------------

    private static Expression Op(string name, params Expression[] args) => Expression.Call(typeof(Ops).GetMethod(name)!, args);

    // What a discard tests: true discards the texel.
    private static Expression Discards(Instruction ins, Func<Operand, Expression> read)
    {
        Expression nonZero = Op(nameof(Ops.NonZeroX), read(ins.Operands[0]));
        return ins.Code == OpCode.DiscardNz ? nonZero : Expression.Not(nonZero);
    }

    // Reached only when the texel gets this far, as with the interpreter.
    private static Expression Unsupported(Instruction ins) =>
        Expression.Throw(Expression.New(typeof(NotSupportedException).GetConstructor([typeof(string)])!, Expression.Constant($"instruction {ins.Op}")));

    // The value an instruction computes for its first operand, its sources read through `read`
    // (not for discards, sincos, or unsupported instructions).
    private static Expression Computed(Instruction ins, Texels texels, Func<Operand, Expression> read)
    {
        Operand[] o = ins.Operands;
        Expression S(int i) => read(o[i]);
        switch (ins.Code)
        {
            case OpCode.Sample:
            {
                if (texels == null)
                    return Expression.Constant(Vector4.Zero);
                ParameterExpression coord = Expression.Variable(typeof(Vector4), "uv");
                Expression sampled = Expression.Call(Expression.Constant(texels), typeof(Texels).GetMethod(nameof(Texels.Sample))!,
                    Expression.Field(coord, "X"), Expression.Field(coord, "Y"));
                Operand resource = o[2];
                return Expression.Block(typeof(Vector4), [coord], Expression.Assign(coord, S(1)),
                    resource.Identity ? sampled : Swizzled(sampled, resource.Swizzle));
            }
            case OpCode.Mov: return S(1);
            case OpCode.Add: return Op(nameof(Ops.Add), S(1), S(2));
            case OpCode.Mul: return Op(nameof(Ops.Mul), S(1), S(2));
            case OpCode.Mad: return Op(nameof(Ops.Mad), S(1), S(2), S(3));
            case OpCode.Div: return Op(nameof(Ops.Div), S(1), S(2));
            case OpCode.Min: return Op(nameof(Ops.Min), S(1), S(2));
            case OpCode.Max: return Op(nameof(Ops.Max), S(1), S(2));
            case OpCode.Sqrt: return Op(nameof(Ops.Sqrt), S(1));
            case OpCode.Rsq: return Op(nameof(Ops.Rsq), S(1));
            case OpCode.Log: return Op(nameof(Ops.Log), S(1));
            case OpCode.Exp: return Op(nameof(Ops.Exp), S(1));
            case OpCode.Frc: return Op(nameof(Ops.Frc), S(1));
            case OpCode.RoundNe: return Op(nameof(Ops.RoundNe), S(1));
            case OpCode.RoundNi: return Op(nameof(Ops.RoundNi), S(1));
            case OpCode.RoundPi: return Op(nameof(Ops.RoundPi), S(1));
            case OpCode.RoundZ: return Op(nameof(Ops.RoundZ), S(1));
            case OpCode.Dp2: return Op(nameof(Ops.Dp2), S(1), S(2));
            case OpCode.Dp3: return Op(nameof(Ops.Dp3), S(1), S(2));
            case OpCode.Dp4: return Op(nameof(Ops.Dp4), S(1), S(2));
            case OpCode.Lt: return Op(nameof(Ops.Lt), S(1), S(2));
            case OpCode.Ge: return Op(nameof(Ops.Ge), S(1), S(2));
            case OpCode.Eq: return Op(nameof(Ops.Eq), S(1), S(2));
            case OpCode.Ne: return Op(nameof(Ops.Ne), S(1), S(2));
            case OpCode.Movc: return Op(nameof(Ops.Movc), S(1), S(2), S(3));
            case OpCode.And: return Op(nameof(Ops.And), S(1), S(2));
            case OpCode.Or: return Op(nameof(Ops.Or), S(1), S(2));
            // Screen-space derivatives are zero over a flat texel grid.
            case OpCode.Deriv: return Expression.Constant(Vector4.Zero);
            default: throw new InvalidOperationException($"no single result for {ins.Op}");
        }
    }

    // A source operand's modifiers over its register's value.
    private static Expression Modified(Operand op, Expression value)
    {
        if (op.Kind != Kind.Literal && !op.Identity)
            value = Swizzled(value, op.Swizzle);
        if (op.Absolute)
            value = Expression.Call(typeof(Vector4).GetMethod(nameof(Vector4.Abs), [typeof(Vector4)])!, value);
        if (op.Negate)
            value = Expression.Call(typeof(Vector4).GetMethod(nameof(Vector4.Negate), [typeof(Vector4)])!, value);
        return value;
    }

    private static readonly string[] Components = ["X", "Y", "Z", "W"];
    private static readonly System.Reflection.ConstructorInfo Vector4Of4 =
        typeof(Vector4).GetConstructor([typeof(float), typeof(float), typeof(float), typeof(float)])!;
    private static readonly System.Reflection.ConstructorInfo Vector4Of1 = typeof(Vector4).GetConstructor([typeof(float)])!;

    // A swizzle built from the vector's fields, so the JIT sees the components as constants.
    // Calling a helper with the components as arguments wasn't inlined into the compiled
    // shaders, and its per-component switch was a quarter of all bake time.
    private static Expression Swizzled(Expression value, int[] s)
    {
        ParameterExpression vector = value as ParameterExpression;
        ParameterExpression temp = null;
        if (vector == null)
            vector = temp = Expression.Variable(typeof(Vector4), "s");
        Expression swizzled = s[0] == s[1] && s[1] == s[2] && s[2] == s[3]
            ? Expression.New(Vector4Of1, Expression.Field(vector, Components[s[0]]))
            : Expression.New(Vector4Of4, Expression.Field(vector, Components[s[0]]), Expression.Field(vector, Components[s[1]]),
                Expression.Field(vector, Components[s[2]]), Expression.Field(vector, Components[s[3]]));
        return temp == null ? swizzled : Expression.Block(typeof(Vector4), [temp], Expression.Assign(temp, value), swizzled);
    }

    // The value a destination gets: saturated, and, past its write mask, what `current` held
    // (destination swizzles are write masks; a source's components line up with them).
    private static Expression Written(Operand op, Expression current, Expression value, bool saturate)
    {
        if (saturate)
            value = Op(nameof(Ops.Saturate), value);
        if (!op.FullMask)
            value = Op(nameof(Ops.Masked), current, value,
                Expression.Constant(op.Mask[0]), Expression.Constant(op.Mask[1]), Expression.Constant(op.Mask[2]), Expression.Constant(op.Mask[3]));
        return value;
    }

    // The instructions' math, called from the compiled shaders.
    private static class Ops
    {
        public static bool NonZeroX(Vector4 v) => Bits(v.X) != 0;
        public static Vector4 Add(Vector4 a, Vector4 b) => a + b;
        public static Vector4 Mul(Vector4 a, Vector4 b) => a * b;
        public static Vector4 Mad(Vector4 a, Vector4 b, Vector4 c) => a * b + c;
        public static Vector4 Div(Vector4 a, Vector4 b) => a / b;
        public static Vector4 Min(Vector4 a, Vector4 b) => Vector4.Min(a, b);
        public static Vector4 Max(Vector4 a, Vector4 b) => Vector4.Max(a, b);
        public static Vector4 Sqrt(Vector4 v) => new(MathF.Sqrt(v.X), MathF.Sqrt(v.Y), MathF.Sqrt(v.Z), MathF.Sqrt(v.W));
        public static Vector4 Rsq(Vector4 v) => new(1f / MathF.Sqrt(v.X), 1f / MathF.Sqrt(v.Y), 1f / MathF.Sqrt(v.Z), 1f / MathF.Sqrt(v.W));
        public static Vector4 Log(Vector4 v) => new(MathF.Log2(v.X), MathF.Log2(v.Y), MathF.Log2(v.Z), MathF.Log2(v.W));
        public static Vector4 Exp(Vector4 v) => new(MathF.Pow(2f, v.X), MathF.Pow(2f, v.Y), MathF.Pow(2f, v.Z), MathF.Pow(2f, v.W));
        public static Vector4 Frc(Vector4 v) => new(v.X - MathF.Floor(v.X), v.Y - MathF.Floor(v.Y), v.Z - MathF.Floor(v.Z), v.W - MathF.Floor(v.W));
        public static Vector4 RoundNe(Vector4 v) => new(MathF.Round(v.X, MidpointRounding.ToEven), MathF.Round(v.Y, MidpointRounding.ToEven),
            MathF.Round(v.Z, MidpointRounding.ToEven), MathF.Round(v.W, MidpointRounding.ToEven));
        public static Vector4 RoundNi(Vector4 v) => new(MathF.Floor(v.X), MathF.Floor(v.Y), MathF.Floor(v.Z), MathF.Floor(v.W));
        public static Vector4 RoundPi(Vector4 v) => new(MathF.Ceiling(v.X), MathF.Ceiling(v.Y), MathF.Ceiling(v.Z), MathF.Ceiling(v.W));
        public static Vector4 RoundZ(Vector4 v) => new(MathF.Truncate(v.X), MathF.Truncate(v.Y), MathF.Truncate(v.Z), MathF.Truncate(v.W));
        public static Vector4 Sin(Vector4 v) => new(MathF.Sin(v.X), MathF.Sin(v.Y), MathF.Sin(v.Z), MathF.Sin(v.W));
        public static Vector4 Cos(Vector4 v) => new(MathF.Cos(v.X), MathF.Cos(v.Y), MathF.Cos(v.Z), MathF.Cos(v.W));
        public static Vector4 Dp2(Vector4 a, Vector4 b) => new(a.X * b.X + a.Y * b.Y);
        public static Vector4 Dp3(Vector4 a, Vector4 b) => new(a.X * b.X + a.Y * b.Y + a.Z * b.Z);
        public static Vector4 Dp4(Vector4 a, Vector4 b) => new(Vector4.Dot(a, b));
        public static Vector4 Lt(Vector4 a, Vector4 b) => new(Mask(a.X < b.X), Mask(a.Y < b.Y), Mask(a.Z < b.Z), Mask(a.W < b.W));
        public static Vector4 Ge(Vector4 a, Vector4 b) => new(Mask(a.X >= b.X), Mask(a.Y >= b.Y), Mask(a.Z >= b.Z), Mask(a.W >= b.W));
        public static Vector4 Eq(Vector4 a, Vector4 b) => new(Mask(a.X == b.X), Mask(a.Y == b.Y), Mask(a.Z == b.Z), Mask(a.W == b.W));
        public static Vector4 Ne(Vector4 a, Vector4 b) => new(Mask(a.X != b.X), Mask(a.Y != b.Y), Mask(a.Z != b.Z), Mask(a.W != b.W));
        public static Vector4 Movc(Vector4 c, Vector4 a, Vector4 b) =>
            new(Bits(c.X) != 0 ? a.X : b.X, Bits(c.Y) != 0 ? a.Y : b.Y, Bits(c.Z) != 0 ? a.Z : b.Z, Bits(c.W) != 0 ? a.W : b.W);
        public static Vector4 And(Vector4 a, Vector4 b) =>
            new(Float(Bits(a.X) & Bits(b.X)), Float(Bits(a.Y) & Bits(b.Y)), Float(Bits(a.Z) & Bits(b.Z)), Float(Bits(a.W) & Bits(b.W)));
        public static Vector4 Or(Vector4 a, Vector4 b) =>
            new(Float(Bits(a.X) | Bits(b.X)), Float(Bits(a.Y) | Bits(b.Y)), Float(Bits(a.Z) | Bits(b.Z)), Float(Bits(a.W) | Bits(b.W)));
        public static Vector4 Saturate(Vector4 v) => Vector4.Clamp(v, Vector4.Zero, Vector4.One);
        public static Vector4 Masked(Vector4 current, Vector4 value, bool x, bool y, bool z, bool w) =>
            new(x ? value.X : current.X, y ? value.Y : current.Y, z ? value.Z : current.Z, w ? value.W : current.W);
        private static uint Bits(float f) => BitConverter.SingleToUInt32Bits(f);
        private static float Float(uint u) => BitConverter.UInt32BitsToSingle(u);
        private static float Mask(bool b) => Float(b ? 0xFFFFFFFF : 0u);
    }

    private sealed class Machine
    {
        private readonly CompiledShader _shader;
        private readonly Vector4[] _v, _cb, _r, _o, _savedR, _savedO;
        private readonly Vector4[] _variants = new Vector4[3], _outputs = new Vector4[6];

        public Machine(CompiledShader shader, float[] constants)
        {
            _shader = shader;
            _v = (Vector4[])shader.InputValues.Clone();
            _cb = new Vector4[shader.ConstantCount];
            for (int i = 0; i < _cb.Length; i++)
                _cb[i] = new Vector4(constants[i * 4], constants[i * 4 + 1], constants[i * 4 + 2], constants[i * 4 + 3]);
            _r = new Vector4[shader.Temps];
            _o = new Vector4[8];
            _savedR = new Vector4[_r.Length];
            _savedO = new Vector4[_o.Length];
        }

        // The tangent-space camera vector (TEXCOORD6) Run uses from now on.
        public void SetCamera(Vector3 camera)
        {
            foreach (int register in _shader.CameraRegisters)
                _v[register] = new Vector4(camera, 0f);
        }

        // The light's color from now on: white (1) or off (0). Its falloff exponent stays.
        public void SetLightColor(float value)
        {
            if (_shader.LightColorRegister >= 0)
                _cb[_shader.LightColorRegister] = new Vector4(value, value, value, _cb[_shader.LightColorRegister].W);
        }

        // Runs the shader at one UV with ambient at 0 (emit) and at 1 (lit, and the normal);
        // false when the ambient-0 run discards the pixel.
        public bool Run(Vector2 uv, out Vector4 emit, out Vector4 lit, out Vector4 normal)
        {
            if (_shader.Runs != null)
            {
                foreach (int register in _shader.UvRegisters)
                    _v[register] = new Vector4(uv, 0f, 0f);
                _variants[0] = Vector4.Zero;
                _variants[1] = Vector4.One;
                bool runsKept = _shader.Runs(_v, _variants, _cb, _outputs);
                emit = _outputs[0];
                lit = _outputs[2];
                normal = _outputs[3];
                return runsKept;
            }
            Array.Clear(_r);
            Array.Clear(_o);
            foreach (int register in _shader.UvRegisters)
                _v[register] = new Vector4(uv, 0f, 0f);

            // A discard before the split, or no ambient at all: both runs end the same way.
            bool prefixKept = _shader.Prefix(_v, _cb, _r, _o);
            if (!prefixKept || _shader.Split == _shader.Length)
            {
                emit = lit = _o[0];
                normal = _o[2];
                return prefixKept;
            }

            Array.Copy(_r, _savedR, _r.Length);
            Array.Copy(_o, _savedO, _o.Length);
            _cb[_shader.AmbientRegister] = Vector4.Zero;
            bool kept = _shader.Suffix(_v, _cb, _r, _o);
            emit = _o[0];

            Array.Copy(_savedR, _r, _r.Length);
            Array.Copy(_savedO, _o, _o.Length);
            _cb[_shader.AmbientRegister] = Vector4.One;
            _shader.Suffix(_v, _cb, _r, _o);
            lit = _o[0];
            normal = _o[2];
            return kept;
        }

        // Runs the whole shader once at one UV, lit from `light` and seen from `camera` (both in
        // tangent space), with the constants as they are.
        public bool RunLit(Vector2 uv, Vector3 light, Vector3 camera, out Vector4 color)
        {
            Array.Clear(_r);
            Array.Clear(_o);
            foreach (int register in _shader.UvRegisters)
                _v[register] = new Vector4(uv, 0f, 0f);
            foreach (int register in _shader.LightRegisters)
                _v[register] = new Vector4(light, 0f);
            foreach (int register in _shader.CameraRegisters)
                _v[register] = new Vector4(camera, 0f);
            bool kept = _shader.Prefix(_v, _cb, _r, _o) && _shader.Suffix(_v, _cb, _r, _o);
            color = _o[0];
            return kept;
        }

        // Three lit runs at one UV, seen from three cameras: in one go when the shader compiled
        // that way (CompiledShader.Runs), else run whole three times.
        public void RunLit(Vector2 uv, Vector3 light, Vector3 cameraA, Vector3 cameraB, Vector3 cameraC,
            out Vector4 colorA, out Vector4 colorB, out Vector4 colorC)
        {
            if (_shader.Runs == null)
            {
                RunLit(uv, light, cameraA, out colorA);
                RunLit(uv, light, cameraB, out colorB);
                RunLit(uv, light, cameraC, out colorC);
                return;
            }
            foreach (int register in _shader.UvRegisters)
                _v[register] = new Vector4(uv, 0f, 0f);
            foreach (int register in _shader.LightRegisters)
                _v[register] = new Vector4(light, 0f);
            _variants[0] = new Vector4(cameraA, 0f);
            _variants[1] = new Vector4(cameraB, 0f);
            _variants[2] = new Vector4(cameraC, 0f);
            _shader.Runs(_v, _variants, _cb, _outputs);
            colorA = _outputs[0];
            colorB = _outputs[2];
            colorC = _outputs[4];
        }
    }
}
