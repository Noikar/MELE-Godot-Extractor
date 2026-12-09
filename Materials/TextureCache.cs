using System.Numerics;
using System.Text.Json.Nodes;
using LegendaryExplorerCore.Packages;
using System.Text.RegularExpressions;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.BinaryConverters.Shaders;
using LegendaryExplorerCore.Unreal.Classes;
using Texture2D = LegendaryExplorerCore.Unreal.Classes.Texture2D;
using SharpGLTF.Materials;
using SharpGLTF.Memory;

namespace LexExport;

// Builds glTF materials from Unreal material instances: reads the instance's texture and color
// parameters and embeds a base-color texture, either the diffuse as-is or one baked from tint
// masks (MaterialBaker). Each texture is decoded once.
public class TextureCache
{
    private readonly IMEPackage _pcc;
    // Keyed by full path, so the caches of several packages (a level's sublevels, which each
    // carry their own copies of shared assets) can share one set.
    private readonly Dictionary<string, MemoryImage?> _images;
    private readonly Dictionary<string, MaterialBuilder> _materials;

    // Largest texture side to embed (0 = full size); a smaller mip is picked to fit.
    public int MaxTextureSize { get; init; }

    // When a material has no "Diff" parameter, pick its diffuse by texture name instead.
    // Level materials name their parameters freely; characters keep the strict rule.
    public bool GuessDiffuse { get; init; }

    // Level surfaces: unlit materials stay unlit (translucent ones are baked from their
    // compiled shader), and lit ones get their normal map and a roughness map from their
    // specular map.
    public bool SurfaceShading { get; init; }

    // NPC looks: unlit additive materials (the VI holograms) also carry their original shader,
    // translated, over the bake (which stays as the fallback), with their textures collected in
    // CarriedTextures, as level surfaces do.
    public bool TranslateAdditive { get; init; }

    // The vertex factory whose compiled shaders AddTranslatedShader reads: level surfaces and
    // effects are FLocalVertexFactory, characters FGPUSkinVertexFactory.
    public string VertexFactory { get; init; } = "FLocalVertexFactory";

    // Level surfaces: when set, lit materials also carry their original shader, translated
    // (AddTranslatedShader), and the textures it samples are collected here by key for the
    // level to embed. Shared across packages, like the images.
    public Dictionary<string, MemoryImage?> CarriedTextures { get; init; }

    // Level surfaces (--light-passes): lit materials also carry UE3's per-light passes, over a
    // static shadow map or unshadowed (the directional, spot, and point TLightPixelShader with
    // FShadowTexturePolicy or FNoStaticShadowingPolicy), for the lights a level draws live instead of baking into its
    // lightmaps (LE3's MP maps: their sun and floodlights). Off for the levels that never
    // needed them, so their output stays as it was.
    public bool LightPasses { get; init; }

    // Characters: bake each material's color and normal map from its compiled shader
    // (ShaderBaker), falling back to MaterialBaker's recipes and the plain diffuse.
    public bool BakeShaders { get; init; }

    // The creator's heads: a shader-baked material also carries the shader its albedo was baked
    // from, translated (key "unlit"), with every vector and scalar parameter as a uniform of its
    // own ("tints": name -> uniform and value) and the textures it samples in CarriedTextures, so
    // the game can bake the albedo again with other colors (CharacterTint). Normal and specular
    // stay as baked.
    public bool TranslateTints { get; init; }

    // The vertex factory those bakes run the shaders of: skinned for characters, local for
    // static props (PropExport).
    public string BakeVertexFactory { get; init; } = ShaderBaker.SkinnedVertexFactory;

    // Skeletal placeables in a level: unlit materials (a door's glass) come from this cache,
    // the level's own, so they're the level's materials with their translated shaders (the
    // railings' scanline glass), not a skinned bake, which has nothing to bake for them.
    public TextureCache UnlitSource { get; init; }

    // Effects from ME2's and ME3's seek-free packages, which hold no shaders: translate from
    // the game's RefShaderCache instead (ShaderAnalysis.CacheWithShared), along with their
    // distortion pass.
    public bool SharedShaders { get; init; }

    // Characters and NPC looks: a material (or parent) imported from another package resolves,
    // as the game loads it (Own: the eyelash instances in BIOG_HMM_HED_PROMorph.pcc, their
    // master in BIOC_Materials). Levels keep to their own package.
    public bool ResolveImports { get; init; }

    private ShaderTranslator.Policy[] UnlitPolicies => SharedShaders
        ? [ShaderTranslator.Policy.Unlit, ShaderTranslator.Policy.Distortion]
        : [ShaderTranslator.Policy.Unlit];

    // A lit level material's translations, and with LightPasses its per-light passes too.
    private static readonly ShaderTranslator.Policy[] LitPolicies =
    [
        ShaderTranslator.Policy.TextureLightmap, ShaderTranslator.Policy.VertexLightmap, ShaderTranslator.Policy.Unlit,
        ShaderTranslator.Policy.LightEnvironment,
    ];
    private static readonly ShaderTranslator.Policy[] LitPoliciesWithLights =
    [
        .. LitPolicies, ShaderTranslator.Policy.LightDirectional, ShaderTranslator.Policy.LightSpot,
        ShaderTranslator.Policy.LightPoint, ShaderTranslator.Policy.LightDirectionalUnshadowed,
        ShaderTranslator.Policy.LightSpotUnshadowed, ShaderTranslator.Policy.LightPointUnshadowed,
    ];

    // A character's own appearance (a BioMaterialOverride: skin tone, hair color, face
    // textures), which wins over every material instance's defaults.
    private readonly Dictionary<string, ExportEntry> _textureOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Vector3> _colorOverrides = new(StringComparer.OrdinalIgnoreCase);
    // Scalar parameters set by hand (SetParameter); vectors set by hand join _colorOverrides.
    private readonly Dictionary<string, float> _scalarOverrides = new(StringComparer.OrdinalIgnoreCase);

    // Material-name substrings whose sections are left out of the mesh.
    private readonly List<string> _hidden;

    // The package whose material references this resolves.
    public IMEPackage Package => _pcc;

    public TextureCache(IMEPackage pcc, List<string> hidden,
        Dictionary<string, MaterialBuilder> sharedMaterials = null, Dictionary<string, MemoryImage?> sharedImages = null)
    {
        _pcc = pcc;
        _hidden = hidden;
        _materials = sharedMaterials ?? new();
        _images = sharedImages ?? new();
    }

    // Matched against the material and its parents: a level pawn's own instances have generic
    // names (BioMaterialInstanceConstant_3528) under a parent that says what they are.
    public bool IsHidden(int materialUIndex)
    {
        IEntry entry = materialUIndex != 0 ? _pcc.GetEntry(materialUIndex) : null;
        for (int depth = 0; entry != null && depth < 8; depth++)
        {
            string name = entry.ObjectName.Instanced;
            if (_hidden.Any(h => name.Contains(h, StringComparison.OrdinalIgnoreCase)))
                return true;
            entry = entry is ExportEntry export && export.GetProperties().GetProp<ObjectProperty>("Parent") is ObjectProperty parent
                ? _pcc.GetEntry(parent.Value) : null;
        }
        return false;
    }

    // A parameter set by hand ("mesh --param"): "<name>=<value>" for a scalar, "<name>=<r>,<g>,<b>"
    // for a vector's RGB (linear; its alpha stays the material's). Applied over every material
    // that has it, after the appearance overrides.
    public void SetParameter(string assignment)
    {
        string[] pair = assignment.Split('=', 2, StringSplitOptions.TrimEntries);
        float[] values = pair.Length == 2
            ? pair[1].Split(',', StringSplitOptions.TrimEntries).Select(v => float.Parse(v, System.Globalization.CultureInfo.InvariantCulture)).ToArray()
            : [];
        if (values.Length == 1)
            _scalarOverrides[pair[0]] = values[0];
        else if (values.Length == 3)
            _colorOverrides[pair[0]] = new Vector3(values[0], values[1], values[2]);
        else
            throw new ArgumentException($"--param takes <name>=<value> or <name>=<r>,<g>,<b>, not '{assignment}'.");
        Console.WriteLine($"  parameter {pair[0]} = {pair[1]}");
    }

    // keepSkinTone leaves an earlier SkinTone in place. An ME1 pawn's override tints its
    // clothes, but its head takes skin from the morph face, and some pawns' overrides carry
    // a human skin tone that would turn an asari pink.
    public void AddOverrides(ExportEntry materialOverride, bool keepSkinTone = false)
    {
        PropertyCollection props = materialOverride.GetProperties();
        foreach (StructProperty p in props.GetProp<ArrayProperty<StructProperty>>("m_aTextureOverrides") ?? Enumerable.Empty<StructProperty>())
        {
            string name = p.GetProp<NameProperty>("nName")?.Value.Instanced;
            int uIndex = p.GetProp<ObjectProperty>("m_pTexture")?.Value ?? 0;
            // The override may come from another package than the meshes.
            if (name != null && name != "None" && materialOverride.FileRef.TryGetUExport(uIndex, out ExportEntry tex))
                _textureOverrides[name] = tex;
        }
        foreach (StructProperty p in props.GetProp<ArrayProperty<StructProperty>>("m_aColorOverrides") ?? Enumerable.Empty<StructProperty>())
        {
            string name = p.GetProp<NameProperty>("nName")?.Value.Instanced;
            if (name == null || name == "None" || p.GetProp<StructProperty>("cValue") is not StructProperty c)
                continue;
            if (keepSkinTone && name.Equals("SkinTone", StringComparison.OrdinalIgnoreCase) && _colorOverrides.ContainsKey(name))
                continue;
            _colorOverrides[name] = LinearColor(c);
        }
        Console.WriteLine($"  appearance {materialOverride.ObjectName.Instanced}: {_textureOverrides.Count} texture(s), {_colorOverrides.Count} color(s)");
    }

    // materialUIndex is the SkeletalMesh's material reference for a section; fallbackName names
    // the material when that reference can't be resolved (e.g. it points at another package).
    public MaterialBuilder MaterialFor(int materialUIndex, string fallbackName) =>
        MaterialFor(materialUIndex != 0 ? Own(_pcc, materialUIndex) : null, fallbackName);

    // The same for a material export of any package (an effect's, imported from SFXGame).
    public MaterialBuilder MaterialFor(ExportEntry material, string fallbackName)
    {
        string key = material?.InstancedFullPath ?? fallbackName;
        if (_materials.TryGetValue(key, out MaterialBuilder cached))
            return cached;

        MaterialBuilder builder = new MaterialBuilder(material?.ObjectName.Instanced ?? fallbackName)
            .WithMetallicRoughnessShader()
            .WithMetallicRoughness(0f, 0.7f);

        Dictionary<string, ExportEntry> textures = new Dictionary<string, ExportEntry>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, Vector3> colors = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, float> scalars = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        // Vector parameters' alpha, which the translated shaders read (colors keep RGB only).
        Dictionary<string, float> alphas = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        if (material != null)
            ReadParameters(material, textures, colors, scalars, alphas);

        ExportEntry baseMaterial = material != null ? BaseMaterial(material) : null;
        if (UnlitSource != null && baseMaterial?.GetProperties().GetProp<EnumProperty>("LightingModel")?.Value.Instanced == "MLM_Unlit")
        {
            _materials[key] = UnlitSource.MaterialFor(material, fallbackName);
            return _materials[key];
        }
        // BioWare's volumetric light shafts and glow puffs: no texture to bake, only shader
        // parameters, which ride along in the extras for the game's own glow shader. In
        // ORIGINAL mode their translated shader draws them instead.
        if (baseMaterial != null && baseMaterial.ObjectName.Instanced.StartsWith("Volumetric", StringComparison.OrdinalIgnoreCase))
        {
            string translated = CarriedTextures != null
                ? AddTranslatedShader(builder, baseMaterial, material, textures, colors, scalars, alphas, [ShaderTranslator.Policy.Unlit])
                : "";
            _materials[key] = VolumetricMaterial(builder, colors, scalars, translated);
            return _materials[key];
        }

        // Eyelash cards. Their master (HMN_HED_LASH_Unlit_MASTER_MAT, in BIOC_Materials) is unlit
        // and alpha-blended, which skinned bakes don't carry: its color is HED_Lash_Diff_Vector
        // (black by default, and no instance sets it) through the HED_Lash_Diff opacity mask,
        // scaled by HED_Lash_Opac_Scalar. ME2's and ME3's lash instances parent to an
        // RvrEffectsMaterialUser instead (LashMaster), which BaseMaterial doesn't follow.
        if (material != null && LashMaster(material) is ExportEntry lashMaster
            && LashMask(material, lashMaster) is ExportEntry lashMask
            && MaterialBaker.Pixels.Load(lashMask) is MaterialBaker.Pixels lash)
        {
            // A centimeter-wide card: 512 px is plenty.
            while (lash.Width > 512)
                lash = lash.Half();
            Vector3 lashColor = colors.GetValueOrDefault("HED_Lash_Diff_Vector", Vector3.Zero);
            float opacity = scalars.GetValueOrDefault("HED_Lash_Opac_Scalar", 1f);
            // The masks are sRGB textures (DXT1, SRGB left on), so the shader reads their red
            // linearized: raw, every strand's soft edge drew about twice as opaque, and the
            // roots' band read as a solid black card (asari, whose cards hug the lid, most).
            bool srgb = MaterialBaker.IsSrgb(lashMask);
            builder.WithUnlitShader().WithDoubleSide(true).WithAlpha(AlphaMode.BLEND)
                .WithChannelImage(KnownChannel.BaseColor, lash.Map((_, _, d) =>
                    new Vector4(lashColor, (srgb ? MaterialBaker.Linear(d.X) : d.X) * opacity)));
            Console.WriteLine($"  material {builder.Name}: eyelashes, unlit blend of {lashMask.ObjectName.Instanced} x {opacity:0.##}");
            _materials[key] = builder;
            return builder;
        }

        // A texture override only replaces a parameter the material actually has (the face
        // diffuse must not leak into the eyes); colors are looked up by name, so they all apply.
        foreach ((string name, ExportEntry tex) in _textureOverrides)
        {
            if (textures.ContainsKey(name))
                textures[name] = tex;
        }
        foreach ((string name, Vector3 color) in _colorOverrides)
            colors[name] = color;
        // Like colors, a scalar set by hand applies by name; one the material lacks does nothing.
        foreach ((string name, float value) in _scalarOverrides)
            scalars[name] = value;

        MemoryImage? image = null;
        bool alphaMask = false;
        string recipe = null, shaderNote = "";
        MemoryImage? shaderNormal = null;
        // A quarian visor drawn live by the game (VisorExtras): unlit, so no surface maps.
        bool liveVisor = false;
        if (BakeShaders && material != null)
        {
            ShaderBaker.Result shaded = ShaderBaker.Bake(_pcc, material, textures, colors, scalars, MaxTextureSize > 0 ? MaxTextureSize : 2048, out string failure,
                BakeVertexFactory);
            if (shaded != null)
            {
                image = shaded.Albedo;
                alphaMask = shaded.Cutout;
                shaderNormal = shaded.Normal;
                if (shaded.Emissive.HasValue)
                {
                    builder.WithChannelImage(KnownChannel.Emissive, shaded.Emissive.Value).WithEmissive(Vector3.One);
                    // A glow brighter than white (ShaderBaker): KHR_materials_emissive_strength,
                    // which Godot reads as the emission's energy multiplier.
                    if (shaded.EmissiveStrength > 1f)
                        builder.WithChannelParam(KnownChannel.Emissive, KnownProperty.EmissiveStrength, shaded.EmissiveStrength);
                }
                // KHR_materials_specular's color texture, with the power in its alpha (our own
                // convention; see ShaderBaker) and the scale as its color factor.
                if (shaded.Specular.HasValue)
                {
                    builder.WithChannelImage(KnownChannel.SpecularColor, shaded.Specular.Value);
                    builder.WithChannelParam(KnownChannel.SpecularColor, KnownProperty.RGB, new Vector3(shaded.SpecularScale));
                }
                recipe = "shader";
                shaderNote = ", " + shaded.Note;
                if (TranslateTints && CarriedTextures != null && shaded.BaseMaterial != null)
                    shaderNote += AddTranslatedShader(builder, shaded.BaseMaterial, material, textures, colors, scalars, alphas,
                        [ShaderTranslator.Policy.Unlit], shaded);
                if (shaded.DepthPassClip > 0f)
                    shaderNote += DepthPassTranslucency(builder, shaded);
                if (TranslateTints && IsVisorMaster(shaded.BaseMaterial))
                {
                    shaderNote += VisorExtras(builder);
                    liveVisor = true;
                }
            }
            else
                shaderNote = $", shader not baked ({failure})";
        }
        if (image == null)
            image = MaterialBaker.Bake(textures, colors, scalars, out alphaMask, out recipe);
        ExportEntry diffuse = null;
        if (image == null)
        {
            diffuse = textures.FirstOrDefault(kv => kv.Key.Contains("Diff", StringComparison.OrdinalIgnoreCase)).Value;
            if (diffuse == null && GuessDiffuse && material != null)
                diffuse = GuessDiffuseTexture(material, textures.Values);
            image = diffuse != null ? Decode(diffuse) : null;
        }

        // The base material decides cutout, two-sidedness (grates, foliage, signs), and lighting.
        PropertyCollection baseProps = baseMaterial?.GetProperties();
        string blendMode = baseProps?.GetProp<EnumProperty>("BlendMode")?.Value.Instanced ?? "BLEND_Opaque";
        // A shader bake knows its own cutout (and the effects user isn't a Material).
        if (blendMode == "BLEND_Masked" && recipe != "shader")
            alphaMask = true;
        if (baseProps?.GetProp<BoolProperty>("TwoSided")?.Value == true)
            builder.WithDoubleSide(true);
        bool unlit = (SurfaceShading || TranslateAdditive && blendMode == "BLEND_Additive")
            && baseProps?.GetProp<EnumProperty>("LightingModel")?.Value.Instanced == "MLM_Unlit";
        if (unlit)
            builder.WithUnlitShader();

        // ME's glass, holo signs, light shafts, and sky traffic are unlit translucent: alpha
        // blends whose color and opacity come from their shader. When the shader can't be
        // read, the diffuse stands in with its alpha as opacity.
        string shading = "";
        bool translucent = unlit && blendMode == "BLEND_Translucent";
        bool baked = false;
        if (translucent)
        {
            builder.WithAlpha(AlphaMode.BLEND);
            baked = TranslucentSurface(builder, baseMaterial, textures, colors, scalars, out shading);
            // The original shader draws it in ORIGINAL mode, animated; the bake is the fallback.
            if (CarriedTextures != null && baseMaterial != null)
                shading += AddTranslatedShader(builder, baseMaterial, material, textures, colors, scalars, alphas, UnlitPolicies);
        }

        if (baked)
        {
            // TranslucentSurface set the color.
        }
        else if (image.HasValue)
            builder.WithChannelImage(KnownChannel.BaseColor, image.Value);
        else if (colors.TryGetValue("VSR_Colour_01", out Vector3 visor))
            builder.WithBaseColor(new Vector4(visor, 1f));
        else
            builder.WithBaseColor(new Vector4(0.6f, 0.6f, 0.6f, 1f));
        if (alphaMask)
            builder.WithAlpha(AlphaMode.MASK, 0.5f).WithDoubleSide(true);
        // A masked material with nothing in its opacity mask is never drawn (Avina's eyelashes):
        // cut it out entirely rather than draw the gray stand-in.
        bool hidden = alphaMask && recipe != "shader" && material != null && baseMaterial != null && AlwaysDiscards(material, baseMaterial);
        if (hidden)
            builder.WithBaseColor(Vector4.Zero);

        if (translucent)
        {
            // Noted by TranslucentSurface.
        }
        else if (unlit && blendMode == "BLEND_Additive")
        {
            // Level meshes drop additive sections, but particles (holograms) draw with them:
            // added over what's behind them, with the original shader in ORIGINAL mode.
            builder.WithAlpha(AlphaMode.BLEND);
            builder.Extras = new JsonObject { ["me_shader"] = "additive" };
            shading = ", unlit additive";
            if (CarriedTextures != null && baseMaterial != null)
                shading += AddTranslatedShader(builder, baseMaterial, material, textures, colors, scalars, alphas, UnlitPolicies);
        }
        else if (unlit)
        {
            // Unlit opaque and cut-out surfaces (the Presidium's trees, the skyline) light
            // themselves in their shader, so in ORIGINAL mode that shader draws them.
            shading = ", unlit";
            if (CarriedTextures != null && baseMaterial != null)
                shading += AddTranslatedShader(builder, baseMaterial, material, textures, colors, scalars, alphas, UnlitPolicies);
        }
        else if (liveVisor)
            shading = shaderNote;
        else if (BakeShaders && material != null)
        {
            // The shader's own normal, else the material's normal map by name; roughness
            // from a specular map when it has one.
            shading = shaderNote;
            if (shaderNormal.HasValue)
            {
                builder.WithChannelImage(KnownChannel.Normal, shaderNormal.Value);
                shading += ", shader normal";
            }
            shading += AddSurfaceMaps(builder, material, textures.Values, diffuse, normals: !shaderNormal.HasValue);
        }
        else if (SurfaceShading && material != null)
        {
            shading = AddSurfaceMaps(builder, material, textures.Values, diffuse);
            if (CarriedTextures != null && baseMaterial != null)
                shading += AddTranslatedShader(builder, baseMaterial, material, textures, colors, scalars, alphas,
                    LightPasses ? LitPoliciesWithLights : LitPolicies);
        }

        string source = recipe != null ? $"baked ({recipe})"
            : diffuse != null ? "diffuse " + diffuse.ObjectName.Instanced
            : "no diffuse found";
        Console.WriteLine($"  material {builder.Name}: {source}" + (blendMode != "BLEND_Opaque" ? $" ({blendMode})" : "") + shading
            + (hidden ? ", always discarded (hidden)" : "")
            + (textures.Count > 0 ? $"  [params: {string.Join(", ", textures.Keys)}]" : ""));
        _materials[key] = builder;
        return builder;
    }

    // An unlit, alpha-blended stand-in (so the shape still reads as faint light anywhere the
    // extras are ignored) carrying Volumetric_1SIDED_MM's parameters: Color (linear, can exceed
    // 1 for a bloom), Opacity, Falloff (how sharply it fades toward its silhouette), and
    // FadeNear/FadeFar (fades near the camera and where it meets geometry). translated is
    // AddTranslatedShader's note, for the log.
    private static MaterialBuilder VolumetricMaterial(MaterialBuilder builder, Dictionary<string, Vector3> colors, Dictionary<string, float> scalars,
        string translated)
    {
        Vector3 color = colors.GetValueOrDefault("Color", Vector3.One);
        float Scalar(string name, float fallback) => scalars.TryGetValue(name, out float v) ? v : fallback;
        float opacity = Scalar("Opacity", 1f);

        builder.WithUnlitShader()
            .WithBaseColor(new Vector4(Vector3.Clamp(color, Vector3.Zero, Vector3.One), Math.Clamp(opacity, 0f, 1f) * 0.25f))
            .WithAlpha(AlphaMode.BLEND);
        // Kept beside the translation AddTranslatedShader may already have stored.
        JsonObject extras = builder.Extras as JsonObject ?? new JsonObject();
        extras["me_shader"] = "volumetric";
        extras["color"] = new JsonArray(color.X, color.Y, color.Z);
        extras["opacity"] = opacity;
        extras["falloff"] = Scalar("Falloff", 4f);
        extras["fade_near"] = Scalar("FadeNear", 1f);
        extras["fade_far"] = Scalar("FadeFar", 1f);
        builder.Extras = extras;
        Console.WriteLine($"  material {builder.Name}: volumetric, color {color}, opacity {opacity}{translated}");
        return builder;
    }

    // Parameter name -> texture export, -> color, and -> scalar, following the material-instance
    // parent chain so values inherited from a parent instance are found too.
    private void ReadParameters(ExportEntry material, Dictionary<string, ExportEntry> textures, Dictionary<string, Vector3> colors,
        Dictionary<string, float> scalars, Dictionary<string, float> alphas = null)
    {
        for (ExportEntry current = material; current != null;)
        {
            PropertyCollection props = current.GetProperties();
            foreach (StructProperty p in props.GetProp<ArrayProperty<StructProperty>>("TextureParameterValues") ?? Enumerable.Empty<StructProperty>())
            {
                string name = p.GetProp<NameProperty>("ParameterName")?.Value.Instanced;
                int uIndex = p.GetProp<ObjectProperty>("ParameterValue")?.Value ?? 0;
                // Imported textures stay out, ResolveImports or not: resolving them changed every
                // face bake (a krogan's tints from BIOC_Materials turned its teeth purple), which
                // wants checking against ME1 first.
                ExportEntry tex = SharedShaders ? Resolve(current.FileRef, uIndex)
                    : current.FileRef.TryGetUExport(uIndex, out ExportEntry own) ? own : null;
                if (name != null && !textures.ContainsKey(name) && tex != null)
                    textures[name] = tex;
            }
            foreach (StructProperty p in props.GetProp<ArrayProperty<StructProperty>>("VectorParameterValues") ?? Enumerable.Empty<StructProperty>())
            {
                string name = p.GetProp<NameProperty>("ParameterName")?.Value.Instanced;
                if (name != null && !colors.ContainsKey(name) && p.GetProp<StructProperty>("ParameterValue") is StructProperty c)
                {
                    colors[name] = LinearColor(c);
                    if (alphas != null)
                        alphas[name] = c.GetProp<FloatProperty>("A")?.Value ?? 1f;
                }
            }
            foreach (StructProperty p in props.GetProp<ArrayProperty<StructProperty>>("ScalarParameterValues") ?? Enumerable.Empty<StructProperty>())
            {
                string name = p.GetProp<NameProperty>("ParameterName")?.Value.Instanced;
                if (name != null && !scalars.ContainsKey(name) && p.GetProp<FloatProperty>("ParameterValue") is FloatProperty f)
                    scalars[name] = f.Value;
            }
            current = Parent(current, props.GetProp<ObjectProperty>("Parent")?.Value ?? 0);
            // A ResolveImports master from the global material package decides blending and
            // the shader; its parameter defaults stay out, as before ResolveImports.
            if (current != null && !SharedShaders && IsGlobal(current.FileRef))
                break;
        }
    }

    // The lash master a material renders with, or null when it isn't a lash material. Follows
    // an RvrEffectsMaterialUser's m_pBaseMaterial as well as Parent: ME2's and ME3's lash
    // instances hang off HMN_HED_LASH_Unlit_MASTER_MAT_USER, and missed by BaseMaterial, they
    // went through the general shader bake, which writes no opacity: 81 of the creator's 106
    // asari heads drew their lashes as opaque black cards.
    private ExportEntry LashMaster(ExportEntry material)
    {
        for (ExportEntry current = material; current != null;)
        {
            if (current.ClassName == "Material")
                return current.ObjectName.Instanced == "HMN_HED_LASH_Unlit_MASTER_MAT" ? current : null;
            PropertyCollection props = current.GetProperties();
            int next = current.ClassName == "RvrEffectsMaterialUser"
                ? props.GetProp<ObjectProperty>("m_pBaseMaterial")?.Value ?? 0
                : props.GetProp<ObjectProperty>("Parent")?.Value ?? 0;
            current = Parent(current, next);
        }
        return null;
    }

    // A lash instance's HED_Lash_Diff (imports included: the asari's comes from BIOC_Materials),
    // else the master's own default texture.
    private ExportEntry LashMask(ExportEntry material, ExportEntry master)
    {
        for (ExportEntry current = material; current != null && current != master;)
        {
            PropertyCollection props = current.GetProperties();
            foreach (StructProperty p in props.GetProp<ArrayProperty<StructProperty>>("TextureParameterValues") ?? Enumerable.Empty<StructProperty>())
            {
                if (p.GetProp<NameProperty>("ParameterName")?.Value.Instanced == "HED_Lash_Diff"
                    && Own(current.FileRef, p.GetProp<ObjectProperty>("ParameterValue")?.Value ?? 0) is ExportEntry texture)
                    return texture;
            }
            current = Parent(current, props.GetProp<ObjectProperty>("Parent")?.Value ?? 0);
        }
        foreach (ObjectProperty expression in master.GetProperties().GetProp<ArrayProperty<ObjectProperty>>("Expressions") ?? Enumerable.Empty<ObjectProperty>())
        {
            if (master.FileRef.TryGetUExport(expression.Value, out ExportEntry sample)
                && sample.GetProperties() is PropertyCollection props && props.GetProp<NameProperty>("ParameterName")?.Value.Instanced == "HED_Lash_Diff")
                return Own(master.FileRef, props.GetProp<ObjectProperty>("Texture")?.Value ?? 0);
        }
        return null;
    }

    private static bool IsGlobal(IMEPackage pcc) =>
        pcc.FilePath != null && SharedPackages.GetValueOrDefault(pcc.Game, ["BIOC_Materials.pcc"])
            .Contains(Path.GetFileName(pcc.FilePath), StringComparer.OrdinalIgnoreCase);

    // What an entry's property references: an export of its own package, or with SharedShaders
    // (effects, whose instances parent to materials in SFXGame), the shared package's export an
    // import names. Levels keep to their own package.
    private ExportEntry Parent(ExportEntry from, int uIndex) =>
        SharedShaders ? Resolve(from.FileRef, uIndex) : Own(from.FileRef, uIndex);

    // An export of the package, or with ResolveImports, the export an import names: in its own
    // package's file when the game has one (inside it, the path leaves out the package's name),
    // else in the global material package (BIOG_Humanoid_MASTER_MTR_R's masters live in
    // BIOC_Materials).
    private ExportEntry Own(IMEPackage pcc, int uIndex)
    {
        if (pcc.TryGetUExport(uIndex, out ExportEntry export))
            return export;
        if (!ResolveImports || pcc.GetEntry(uIndex) is not ImportEntry import || pcc.FilePath == null)
            return null;
        string[] path = import.InstancedFullPath.Split('.', 2);
        IMEPackage file = path.Length == 2 ? EntryScope.OpenShared(Path.Combine(Path.GetDirectoryName(pcc.FilePath)!, path[0] + ".pcc")) : null;
        return file?.FindExport(path[1]) ?? AreaExport(pcc, import) ?? Resolve(pcc, uIndex);
    }

    // LE2 and LE3 cook what an area's levels share into its persistent level: a BioD_<area>_*
    // sublevel's imports (an LE2 crowd's head materials) are exports of BioP_<area>.pcc.
    internal static ExportEntry AreaExport(IMEPackage pcc, ImportEntry import)
    {
        if (pcc.Game is not (MEGame.LE2 or MEGame.LE3))
            return null;
        string[] name = Path.GetFileNameWithoutExtension(pcc.FilePath).Split('_');
        if (name.Length < 2 || !name[0].Equals("BioD", StringComparison.OrdinalIgnoreCase))
            return null;
        string persistent = Path.Combine(Path.GetDirectoryName(pcc.FilePath)!, $"BioP_{name[1]}.pcc");
        return File.Exists(persistent) ? EntryScope.OpenShared(persistent)?.FindExport(import.InstancedFullPath) : null;
    }

    // Bakes an unlit translucent material from its compiled pixel shader (ShaderAnalysis):
    // color and opacity as a constant plus weighted texture channels. Samples at the surface's
    // main UVs are baked per pixel; other samples (view-dependent fake reflections, other
    // tilings) count at their texture's average. Cubemaps, the scene color, realtime
    // reflections, and other view-dependent math are left out. Colors above 1 (glows) ride
    // along as an "emission_scale" extra. Returns false when the shader or its opacity can't
    // be read; the material is then tagged "additive" (the old stand-in, which suits the
    // light shafts that end up there).
    private bool TranslucentSurface(MaterialBuilder builder, ExportEntry baseMaterial, Dictionary<string, ExportEntry> textures,
        Dictionary<string, Vector3> colors, Dictionary<string, float> scalars, out string note)
    {
        double[] Parameter(string name) =>
            colors.TryGetValue(name, out Vector3 c) ? [c.X, c.Y, c.Z, 1]
            : scalars.TryGetValue(name, out float f) ? [f]
            : null;
        double? Mean(MaterialUniformExpressionTexture slot, int channel) =>
            TextureFor(slot, baseMaterial, textures) is ExportEntry t ? MaterialBaker.ChannelMean(t, channel) : null;

        string failure = "no base material";
        ShaderAnalysis.Result shader = baseMaterial != null
            ? ShaderAnalysis.Analyze(_pcc, baseMaterial, Parameter, Mean, out failure, SharedShaders)
            : null;
        if (shader == null)
            return Additive(builder, $"shader not read: {failure}", out note);

        ShaderAnalysis.Linear[] outputs = [.. shader.Color, shader.Opacity];
        Vector4 Weights(string term) => new(
            (float)outputs[0].Terms.GetValueOrDefault(term), (float)outputs[1].Terms.GetValueOrDefault(term),
            (float)outputs[2].Terms.GetValueOrDefault(term), (float)outputs[3].Terms.GetValueOrDefault(term));

        // The main UVs: the first-UV-set tiling that carries the most weight.
        IGrouping<(float ScaleU, float ScaleV), KeyValuePair<string, ShaderAnalysis.Sample>> main = shader.Samples
            .Where(s => s.Value.Uv0)
            .GroupBy(s => (s.Value.ScaleU, s.Value.ScaleV))
            .OrderByDescending(g => g.Sum(s => Weights(s.Key).Length()))
            .FirstOrDefault();

        Vector4 constant = new Vector4((float)outputs[0].Constant, (float)outputs[1].Constant, (float)outputs[2].Constant, (float)outputs[3].Constant);
        List<MaterialBaker.ChannelTerm> terms = new List<MaterialBaker.ChannelTerm>();
        HashSet<string> used = new HashSet<string>();
        List<string> averaged = new List<string>();
        foreach ((string name, ShaderAnalysis.Sample sample) in shader.Samples)
        {
            ExportEntry texture = sample.Slot < (shader.Textures?.Length ?? 0) ? TextureFor(shader.Textures[sample.Slot], baseMaterial, textures) : null;
            if (texture == null)
                continue;
            used.Add(name);
            if (main != null && main.Any(m => m.Key == name))
                terms.Add(new MaterialBaker.ChannelTerm(texture, sample.Channel, Weights(name)));
            else
            {
                constant += Weights(name) * MaterialBaker.ChannelMean(texture, sample.Channel);
                averaged.Add(name);
            }
        }
        List<string> dropped = outputs.SelectMany(o => o.Terms.Keys).Distinct().Where(t => !used.Contains(t)).ToList();
        string summary = $"color ({outputs[0]} | {outputs[1]} | {outputs[2]}), opacity {outputs[3]}";

        // Opacity made only of things left out (scene depth fades, view angles) would bake as
        // fully transparent.
        if (constant.W <= 0.001f && !terms.Any(t => t.Weights.W != 0f))
            return Additive(builder, "opacity not read: " + summary, out note);

        float scale = 1f;
        MemoryImage? image = terms.Count > 0 ? MaterialBaker.BakeTranslucent(terms, constant, out scale) : null;
        if (image.HasValue)
        {
            builder.WithChannelImage(KnownChannel.BaseColor, image.Value);
            (float u, float v) = main.Key;
            if (u != 1f || v != 1f)
                builder.UseChannel(KnownChannel.BaseColor).Texture.WithTransform(Vector2.Zero, new Vector2(u, v));
        }
        else
        {
            Vector3 color = Vector3.Max(new Vector3(constant.X, constant.Y, constant.Z), Vector3.Zero);
            scale = MathF.Max(1f, MathF.Max(color.X, MathF.Max(color.Y, color.Z)));
            builder.WithBaseColor(new Vector4(color / scale, Math.Clamp(constant.W, 0f, 1f)));
        }
        if (scale > 1f)
            builder.Extras = new JsonObject { ["me_shader"] = "translucent", ["emission_scale"] = scale };

        note = ", unlit translucent: " + summary
            + (image.HasValue && (main.Key.ScaleU != 1f || main.Key.ScaleV != 1f) ? $", tiling {main.Key.ScaleU}x{main.Key.ScaleV}" : "")
            + (image.HasValue && main.Any(s => s.Value.Panning) ? ", panning ignored" : "")
            + (scale > 1f ? $", scale {scale:0.##}" : "")
            + (averaged.Count > 0 ? $", averaged {string.Join(" ", averaged)}" : "")
            + (dropped.Count > 0 ? $", dropped {string.Join(" ", dropped)}" : "");
        return true;
    }

    private static bool Additive(MaterialBuilder builder, string reason, out string note)
    {
        builder.Extras = new JsonObject { ["me_shader"] = "additive" };
        note = $", unlit additive ({reason})";
        return false;
    }

    // A shader map's default textures: Indices are entries of Package. A static permutation's
    // list belongs to the instance's package, not its base material's; resolved against the
    // base's (BIOC_Materials for the APL master material), the props' OpacityMask default
    // came back empty and sampled black, and their cutouts discarded every pixel.
    private sealed record Defaults(int[] Indices, IMEPackage Package)
    {
        public static Defaults Of(ExportEntry baseMaterial) =>
            new(ObjectBinary.From<Material>(baseMaterial).SM3MaterialResource.UniformExpressionTextures, baseMaterial.FileRef);

        // The entry at a texture index, as the package names it (an import stays an import).
        public IEntry Entry(int index) => index < Indices.Length ? Package.GetEntry(Indices[index]) : null;

        // The texture at a texture index: the package's own, or the shared package's an import names.
        public ExportEntry Texture(int index) => index < Indices.Length ? TextureCache.Resolve(Package, Indices[index]) : null;
    }

    // The texture behind a shader texture slot: a material instance's value for a texture
    // parameter, or else the material's own texture (from defaults, the shader map's list, when
    // given). Null for render targets and textures stored in another package.
    private ExportEntry TextureFor(MaterialUniformExpressionTexture expression, ExportEntry baseMaterial, Dictionary<string, ExportEntry> textures,
        Defaults defaults = null)
    {
        // An instance's own value may be a render target too (the Presidium's floor reflections).
        if (expression is MaterialUniformExpressionTextureParameter parameter
            && textures.TryGetValue(parameter.ParameterName.Instanced, out ExportEntry overridden))
            return overridden.ClassName.Contains("RenderTarget") ? null : overridden;
        defaults ??= Defaults.Of(baseMaterial);
        return defaults.Texture(expression.TextureIndex) is ExportEntry texture
            && texture.ClassName is "Texture2D" or "TextureFlipBook" ? texture : null;
    }

    // Packages the game always has loaded, which hold shared effect textures that other
    // packages import: ME1's BIOC_Materials (the holograms', distortion maps), SFXGame
    // (BIOG_V_Z_TEXTURES_A_Z: the Citadel fountains' water), and SFXVehicleResources
    // (FXT_ME1_DotTile_METR: the fountains' mist); ME3's SFXGame and Startup
    // (BioVFX_Z_TEXTURES: the powers' gradients and noise), and ME2's SFXGame.
    // Searched in order, so a package added last only fills what the others don't hold.
    private static readonly Dictionary<MEGame, string[]> SharedPackages = new()
    {
        [MEGame.LE1] = ["BIOC_Materials.pcc", "SFXGame.pcc", "SFXVehicleResources.pcc"],
        [MEGame.LE2] = ["SFXGame.pcc"],
        [MEGame.LE3] = ["SFXGame.pcc", "Startup.pcc"],
    };

    // An export of the package, or the shared package export that an import names.
    internal static ExportEntry Resolve(IMEPackage pcc, int uIndex)
    {
        if (pcc.TryGetUExport(uIndex, out ExportEntry export))
            return export;
        if (pcc.GetEntry(uIndex) is not ImportEntry import || pcc.FilePath == null)
            return null;
        foreach (string file in SharedPackages.GetValueOrDefault(pcc.Game, ["BIOC_Materials.pcc"]))
        {
            string path = Path.Combine(Path.GetDirectoryName(pcc.FilePath)!, file);
            if (EntryScope.OpenShared(path)?.FindExport(import.InstancedFullPath) is ExportEntry found)
                return found;
        }
        return null;
    }

    // Adds the material's normal map and a roughness map baked from its specular map, picked
    // by texture name like the diffuse. Returns a note for the export log.
    private string AddSurfaceMaps(MaterialBuilder builder, ExportEntry material, IEnumerable<ExportEntry> parameterTextures,
        ExportEntry diffuse, bool normals = true)
    {
        List<ExportEntry> candidates = CandidateTextures(material, parameterTextures);
        string note = "";

        ExportEntry normal = normals ? PickMap(candidates, NormalName, diffuse) : null;
        MemoryImage? normalImage = normal != null ? BakedMap("normal", normal, pixels => MaterialBaker.BakeNormal(pixels)) : null;
        if (normalImage.HasValue)
        {
            builder.WithChannelImage(KnownChannel.Normal, normalImage.Value);
            note += ", normal " + normal.ObjectName.Instanced;
        }

        ExportEntry specular = PickMap(candidates, SpecularName, diffuse);
        float roughness = 0f;
        MemoryImage? roughnessImage = specular != null
            ? BakedMap("roughness", specular, pixels => MaterialBaker.BakeRoughness(pixels, out roughness))
            : null;
        if (roughnessImage.HasValue)
        {
            // The texture holds the values; the factors only scale them.
            builder.WithChannelImage(KnownChannel.MetallicRoughness, roughnessImage.Value);
            builder.WithMetallicRoughness(0f, 1f);
            note += $", roughness from {specular.ObjectName.Instanced}" + (roughness > 0f ? $" (avg {roughness:0.00})" : "");
        }
        return note;
    }

    // Whether a material's compiled base-pass shader discards every pixel (an unconditional
    // discard: a masked material whose opacity mask is unconnected, so 0, under its clip value).
    private bool AlwaysDiscards(ExportEntry material, ExportEntry baseMaterial)
    {
        ShaderCache cache = SharedShaders ? ShaderAnalysis.CacheWithShared(_pcc) : ShaderAnalysis.CacheOf(_pcc);
        MaterialShaderMap map = cache != null ? ShaderAnalysis.ShaderMapOf(cache, material, baseMaterial, out _, out _, out _) : null;
        ShaderReference reference = map?.MeshShaderMaps
            .Where(m => m.VertexFactoryType.Instanced == VertexFactory)
            .SelectMany(m => m.Shaders)
            .FirstOrDefault(s => s.Key.Instanced.StartsWith("TBasePassPixelShader", StringComparison.Ordinal)).Value;
        if (reference == null || !cache.Shaders.TryGetValue(reference.Id, out Shader shader))
            return false;
        string asm = ShaderAnalysis.Disassemble(shader.ShaderByteCode);
        return asm != null && asm.Contains("discard_nz l(-1)");
    }

    // Translates a lit material's original base-pass shaders, one per lightmap policy
    // (ShaderTranslator), into the material's "me_material" extras, along with what they read:
    //   texture_<n>: the key of a carried texture (CarriedTextures), decoded as-is
    //   cube_<n>:    the key of a carried cubemap, whose faces are carried as "<key>#<face>"
    //   pixel_vector_<n> / pixel_scalar_<n>: the material's uniform values
    //   animated: uniforms that change over time (panners, flicker), by the same names, as
    //             Godot shading language over TIME, which the loader uses instead
    // Lit materials translate their two lightmap policies, unlit ones the unlit policy. The
    // extras join any the material already has. Returns a note for the export log.
    // bake: a character's shader bake (TranslateTints), whose map, base pass, and slot textures
    // the translation then takes as they are, so the game's bake reads what ShaderBaker read, and
    // whose parameters all become uniforms.
    private string AddTranslatedShader(MaterialBuilder builder, ExportEntry baseMaterial, ExportEntry material, Dictionary<string, ExportEntry> textures,
        Dictionary<string, Vector3> colors, Dictionary<string, float> scalars, Dictionary<string, float> alphas, ShaderTranslator.Policy[] policies,
        ShaderBaker.Result bake = null)
    {
        ShaderCache cache = bake != null ? null : SharedShaders ? ShaderAnalysis.CacheWithShared(_pcc) : ShaderAnalysis.CacheOf(_pcc);
        string staticNote = null;
        Defaults defaults = null;
        MaterialShaderMap map = bake?.Map;
        if (cache != null)
        {
            map = ShaderAnalysis.ShaderMapOf(cache, material, baseMaterial, out int[] indices, out IMEPackage package, out staticNote);
            defaults = new Defaults(indices, package);
        }
        // A shared package's material isn't in the level's own cache (ShaderAnalysis.RefCacheOf).
        if (map == null && bake == null && SharedShaders && ShaderAnalysis.RefCacheOf(_pcc) is ShaderCache shared && shared != cache)
        {
            cache = shared;
            map = ShaderAnalysis.ShaderMapOf(cache, material, baseMaterial, out int[] indices, out IMEPackage package, out staticNote);
            defaults = new Defaults(indices, package);
        }
        if (map == null)
            return ", no shader to translate";

        Dictionary<int, ExportEntry> slotTextures = new Dictionary<int, ExportEntry>();
        ExportEntry Slot(int slot) =>
            slotTextures.TryGetValue(slot, out ExportEntry t) ? t
            : slotTextures[slot] = bake != null ? bake.Slots?.GetValueOrDefault(slot)
            : slot < (map.Uniform2DTextureExpressions?.Length ?? 0) ? TextureFor(map.Uniform2DTextureExpressions[slot], baseMaterial, textures, defaults) : null;
        Dictionary<int, ExportEntry> cubeTextures = new Dictionary<int, ExportEntry>();
        ExportEntry Cube(int slot) =>
            cubeTextures.TryGetValue(slot, out ExportEntry t) ? t
            : cubeTextures[slot] = slot < (map.UniformCubeTextureExpressions?.Length ?? 0) ? CubeFor(map.UniformCubeTextureExpressions[slot], baseMaterial, textures, defaults) : null;
        // Textures that aren't in the package (another package's, or a realtime reflection's
        // render target) sample black, as the translucent bake leaves them out.
        ShaderTranslator.TextureInfo SlotInfo(int slot) =>
            Slot(slot) is ExportEntry texture ? Info(texture)
            : IsRenderTarget(map.Uniform2DTextureExpressions[slot], baseMaterial, textures, defaults) ? new ShaderTranslator.TextureInfo(false, false, true)
            : Info(null) with { Black = true };
        ShaderTranslator.TextureInfo Info(ExportEntry texture)
        {
            PropertyCollection props = texture?.GetProperties();
            return new ShaderTranslator.TextureInfo(
                props?.GetProp<BoolProperty>("SRGB")?.Value ?? true,
                props?.GetProp<EnumProperty>("AddressX")?.Value.Instanced is not ("TA_Clamp"));
        }
        ShaderTranslator.TextureInfo CubeInfo(ExportEntry cube) => Info(CubeFaces(cube)?.FirstOrDefault(f => f != null));

        JsonObject extras = new JsonObject();
        (SortedSet<int> Textures, SortedSet<int> Cubes, SortedSet<int> Vectors, SortedSet<int> Scalars, SortedSet<int> Cutouts) used =
            (new SortedSet<int>(), new SortedSet<int>(), new SortedSet<int>(), new SortedSet<int>(), new SortedSet<int>());
        List<string> notes = new List<string>();
        if (staticNote != null)
            notes.Add(staticNote);
        foreach (ShaderTranslator.Policy policy in policies)
        {
            string type = ShaderTranslator.ShaderType(policy);
            string key = ShaderTranslator.Key(policy);
            // A bake's own base pass, else the map's shader of that type.
            string asm = bake != null && policy == ShaderTranslator.Policy.Unlit ? bake.Asm : null;
            ShaderReference reference = asm != null || bake != null ? null : map.MeshShaderMaps
                .Where(m => m.VertexFactoryType.Instanced == VertexFactory)
                .SelectMany(m => m.Shaders)
                .FirstOrDefault(s => s.Key.Instanced == type).Value;
            Shader shader = null;
            if (asm == null && (reference == null || !cache.Shaders.TryGetValue(reference.Id, out shader)))
            {
                // A lit material's unlit translation is only for particles, and its light
                // environment one only for meshes ME1 didn't lightmap; most have neither. Only
                // materials that distort have a distortion pass.
                if (!(policy is ShaderTranslator.Policy.Unlit or ShaderTranslator.Policy.LightEnvironment
                        && policies.Contains(ShaderTranslator.Policy.TextureLightmap))
                    && policy != ShaderTranslator.Policy.Distortion && !ShaderTranslator.IsLightPass(policy))
                    notes.Add($"{key}: no shader");
                continue;
            }
            asm ??= ShaderAnalysis.Disassemble(shader.ShaderByteCode);
            string failure = "no disassembly";
            ShaderTranslator.Translation translation = asm != null
                ? ShaderTranslator.Translate(asm, policy, SlotInfo, slot => CubeInfo(Cube(slot)), out failure)
                : null;
            if (translation == null)
            {
                notes.Add($"{key}: not translated ({failure})");
                continue;
            }
            extras[key] = new JsonObject { ["uniforms"] = translation.Uniforms, ["code"] = translation.Code };
            // A bake carries only what its color reads (not the normal maps).
            used.Textures.UnionWith(bake != null ? translation.ColorTextures : translation.Textures);
            used.Cubes.UnionWith(translation.Cubes);
            used.Vectors.UnionWith(translation.Vectors);
            used.Scalars.UnionWith(translation.Scalars);
            used.Cutouts.UnionWith(translation.CutoutTextures);
        }
        string[] translatedKeys = policies.Select(ShaderTranslator.Key).Where(extras.ContainsKey).ToArray();
        if (translatedKeys.Length == 0)
            return ", shader not translated (" + string.Join("; ", notes) + ")";

        JsonObject parameters = new JsonObject();
        foreach (int slot in used.Textures)
        {
            ExportEntry texture = Slot(slot);
            if (texture != null && Carry(texture.InstancedFullPath, texture))
                parameters[$"texture_{slot}"] = texture.InstancedFullPath;
            else if (texture == null && IsRenderTarget(map.Uniform2DTextureExpressions[slot], baseMaterial, textures, defaults))
                notes.Add($"texture {slot} is a realtime reflection (black)");
            else
                notes.Add($"texture {slot} missing" + (texture == null ? " (black)" : ""));
        }
        foreach (int slot in used.Cubes)
        {
            ExportEntry cube = Cube(slot);
            ExportEntry[] faces = CubeFaces(cube);
            bool carried = faces != null && faces.All(f => f != null);
            for (int face = 0; carried && face < 6; face++)
                carried = Carry($"{cube.InstancedFullPath}#{face}", faces[face]);
            if (carried)
                parameters[$"cube_{slot}"] = cube.InstancedFullPath;
            else
                notes.Add($"cubemap {slot} missing");
        }

        double[] Parameter(string name) =>
            colors.TryGetValue(name, out Vector3 c) ? [c.X, c.Y, c.Z, alphas.GetValueOrDefault(name, 1f)]
            : scalars.TryGetValue(name, out float f) ? [f]
            : null;
        // Values at time 0, and the GLSL of those that change.
        JsonObject animated = new JsonObject();
        bool frozen = false;
        // A bake's parameters, each as a uniform of its own (tint_<name>), with its value here.
        JsonObject tints = new JsonObject();
        Dictionary<string, string> tintUniforms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string Live(string parameter)
        {
            if (bake == null || parameter is "SelectionColor" or "MeshEmitterVertexColor")
                return null;
            if (tintUniforms.TryGetValue(parameter, out string uniform))
                return uniform;
            // Godot identifiers: letters, digits, and single underscores (GLSL reserves "__").
            uniform = "tint_" + Regex.Replace(Regex.Replace(parameter, "[^A-Za-z0-9]", "_"), "_+", "_").Trim('_');
            while (tintUniforms.ContainsValue(uniform))
                uniform += "x";
            tintUniforms[parameter] = uniform;
            return uniform;
        }
        void Uniform(string name, MaterialUniformExpression[] expressions, int slot, bool vector)
        {
            MaterialUniformExpression expression = slot < (expressions?.Length ?? 0) ? expressions[slot] : null;
            // A mesh particle's color reaches its material through this parameter (white on
            // anything else), which the Godot side reads as in_color.
            if (expression is MaterialUniformExpressionVectorParameter { ParameterName.Instanced: "MeshEmitterVertexColor" })
            {
                parameters[name] = new JsonArray(1, 1, 1, 1);
                animated[name] = "in_color";
                return;
            }
            // A flipbook's frame offset (the shader scales the UVs to one frame itself).
            if (vector && expression is MaterialUniformExpressionTexture flipBook && expression is not MaterialUniformExpressionTextureParameter
                && FlipBookOffset(flipBook, baseMaterial, defaults) is string offset)
            {
                parameters[name] = new JsonArray(0, 0, 0, 0);
                animated[name] = offset;
                return;
            }
            bool varies = false;
            double[] value = expression != null ? ShaderAnalysis.Evaluate(expression, Parameter, ref varies, Live) : null;
            if (value == null && expression != null)
                notes.Add($"{name} unknown ({expression.GetType().Name}, 0)");
            value ??= [0, 0, 0, 0];
            string Component(string[] values, int i) => values[Math.Min(i, values.Length - 1)];
            if (vector)
                parameters[name] = new JsonArray(Enumerable.Range(0, 4).Select(i => (JsonNode)value[Math.Min(i, value.Length - 1)]).ToArray());
            else
                parameters[name] = value[0];
            if (!varies)
                return;
            string[] glsl = ShaderAnalysis.Glsl(expression, Parameter, Live);
            if (glsl == null)
                frozen = true;
            else
                animated[name] = vector ? $"vec4({string.Join(", ", Enumerable.Range(0, 4).Select(i => Component(glsl, i)))})" : glsl[0];
        }
        foreach (int slot in used.Vectors)
            Uniform($"pixel_vector_{slot}", map.UniformPixelVectorExpressions, slot, true);
        foreach (int slot in used.Scalars)
            Uniform($"pixel_scalar_{slot}", map.UniformPixelScalarExpressions, slot, false);
        // Each live parameter's uniform and value as the material sets it (its default when it
        // doesn't): a vector's four components, or a scalar.
        foreach ((string parameter, string uniform) in tintUniforms.OrderBy(kv => kv.Value, StringComparer.Ordinal))
        {
            double[] value = Parameter(parameter) ?? ParameterDefault(map, parameter);
            tints[parameter] = new JsonObject
            {
                ["uniform"] = uniform,
                ["value"] = value == null ? null : value.Length == 1 ? value[0]
                    : new JsonArray(Enumerable.Range(0, 4).Select(i => (JsonNode)value[Math.Min(i, value.Length - 1)]).ToArray()),
            };
        }
        if (tints.Count > 0)
        {
            extras["tints"] = tints;
            notes.Add($"{tints.Count} tints");
        }
        // The values the baked specular map was made with, of the parameters it scales with
        // (SpecularTints), so the game can scale it to another value without baking it again.
        if (bake != null)
        {
            JsonObject specularTints = new JsonObject();
            foreach (string parameter in SpecularTints)
            {
                if ((Parameter(parameter) ?? ParameterDefault(map, parameter)) is double[] value)
                    specularTints[parameter] = new JsonArray(Enumerable.Range(0, 4).Select(i => (JsonNode)value[Math.Min(i, value.Length - 1)]).ToArray());
            }
            if (specularTints.Count > 0)
                extras["specular_tints"] = specularTints;
        }
        if (bake != null)
        {
            extras["bake_size"] = new JsonArray(bake.Width, bake.Height);
            // Which slots a texture parameter fills, so the game can swap one (a marking).
            JsonObject slotNames = new JsonObject();
            foreach (int slot in used.Textures)
            {
                if (slot < (map.Uniform2DTextureExpressions?.Length ?? 0)
                    && map.Uniform2DTextureExpressions[slot] is MaterialUniformExpressionTextureParameter named)
                    slotNames[$"texture_{slot}"] = named.ParameterName.Instanced;
            }
            if (slotNames.Count > 0)
                extras["texture_parameters"] = slotNames;
        }
        if (animated.Count > 0)
        {
            extras["animated"] = animated;
            int timed = animated.Count(kv => kv.Value?.ToString().Contains("TIME") == true);
            if (timed > 0)
                notes.Add($"{timed} animated");
        }
        if (frozen)
            notes.Add("some animation ignored");
        extras["parameters"] = parameters;
        // A masked material's opacity mask: the carried textures whose alpha its discards test,
        // and UE3's clip value, so the game can rebuild their mips with that threshold to keep
        // the cutout's coverage.
        string[] cutouts = used.Cutouts.Select(slot => $"texture_{slot}").Where(parameters.ContainsKey).ToArray();
        if (cutouts.Length > 0)
        {
            float clip = baseMaterial.GetProperties().GetProp<FloatProperty>("OpacityMaskClipValue")?.Value ?? 0.3333f;
            extras["cutout"] = new JsonObject
            {
                ["textures"] = new JsonArray(cutouts.Select(c => (JsonNode)c).ToArray()),
                ["threshold"] = clip,
            };
            notes.Add($"cutout {string.Join(", ", cutouts)} at {clip:0.####}");
        }
        // A lit material's unlit translation is only for particles, even when its lightmap
        // translations failed (the game tells them apart by this flag).
        if (policies.Any(p => p is not (ShaderTranslator.Policy.Unlit or ShaderTranslator.Policy.Distortion)))
            extras["lit"] = true;
        // How the unlit translation blends: BLEND_Translucent (alpha) or BLEND_Additive.
        extras["blend"] = baseMaterial.GetProperties().GetProp<EnumProperty>("BlendMode")?.Value.Instanced ?? "BLEND_Opaque";
        JsonObject all = builder.Extras as JsonObject ?? new JsonObject();
        all["me_material"] = extras;
        builder.Extras = all;

        return $", translated ({string.Join(", ", translatedKeys)}"
            + (used.Cubes.Count > 0 ? $", {used.Cubes.Count} cubemap(s)" : "")
            + (notes.Count > 0 ? "; " + string.Join("; ", notes) : "") + ")";
    }

    // A baked lit translucent material with UE3's lit translucency depth pass (hair): the
    // albedo's alpha is its opacity (ShaderBaker), cut out at the depth pass's clip value (the
    // part UE3 writes depth for and casts shadows from, bCastLitTranslucencyShadowAsMasked), and
    // two-sided as its master says. The real master is the bake's: an instance's own chain ends
    // at an RvrEffectsMaterialUser, which carries none of these flags. The extras tell the game
    // to draw the faint rest as a blended pass over it ("me_translucency": { "clip" }).
    private static string DepthPassTranslucency(MaterialBuilder builder, ShaderBaker.Result shaded)
    {
        builder.WithAlpha(AlphaMode.MASK, shaded.DepthPassClip);
        bool twoSided = shaded.BaseMaterial.GetProperties().GetProp<BoolProperty>("TwoSided")?.Value == true;
        if (twoSided)
            builder.WithDoubleSide(true);
        JsonObject all = builder.Extras as JsonObject ?? new JsonObject();
        all["me_translucency"] = new JsonObject { ["clip"] = shaded.DepthPassClip };
        builder.Extras = all;
        return twoSided ? ", two-sided" : "";
    }

    // The quarian visor's master (LE2's and LE3's QRN_VSR_MASTER_MAT: MLM_Unlit, BLEND_Translucent).
    private static bool IsVisorMaster(ExportEntry baseMaterial) =>
        baseMaterial?.ObjectName.Instanced.Equals("QRN_VSR_MASTER_MAT", StringComparison.OrdinalIgnoreCase) == true;

    // A quarian visor, which the game draws live with ME's own formula (QuarianVisor.gdshader)
    // instead of the flat bake, whose reflection and rim were frozen head-on: its compiled shader is
    //   N = the normal map, f = saturate(N·V), R = V reflected about N (in world space)
    //   color = (cube(R) × VSR_CubeMap_Intensity + VSR_Colour_01) × max(f³, VSR_Colour_02.r)
    //           + (1 − f)¹² × Fresnel_Control_Scalar,  alpha = VSR_Opacity
    // Reads the values and carried textures from the translation's extras (AddTranslatedShader
    // with the bake), and writes "me_visor": { colour_01 (linear RGB), floor, opacity,
    // cube_intensity, fresnel, normal (carried key or null), cube (carried key) }. The glTF
    // material becomes a blend at the visor's opacity, the fallback where nothing reads the extras.
    private static string VisorExtras(MaterialBuilder builder)
    {
        JsonObject all = builder.Extras as JsonObject;
        if (all?["me_material"] is not JsonObject material || material["tints"] is not JsonObject tints
            || material["parameters"] is not JsonObject parameters)
            return ", visor: no translation to read";
        double Scalar(string name, double fallback) =>
            tints[name]?["value"] is JsonNode v && v.GetValueKind() == System.Text.Json.JsonValueKind.Number ? v.GetValue<double>() : fallback;
        double[] Vector(string name) =>
            tints[name]?["value"] is JsonArray a ? a.Select(n => n.GetValue<double>()).ToArray() : null;

        // The normal map's slot by its parameter's name; the one cubemap the shader samples.
        string normalSlot = (material["texture_parameters"] as JsonObject)?
            .FirstOrDefault(kv => kv.Value?.GetValue<string>() == "HMM_VSR_Norm").Key;
        string normal = normalSlot != null ? parameters[normalSlot]?.GetValue<string>() : null;
        string cube = parameters.FirstOrDefault(kv => kv.Key.StartsWith("cube_", StringComparison.Ordinal)).Value?.GetValue<string>();
        double[] colour = Vector("VSR_Colour_01") ?? [0.0677, 0.0738, 0.1275, 1];
        double[] floorColour = Vector("VSR_Colour_02") ?? [0.27, 0.27, 0.27, 1];
        // The master's own defaults where the instance and its translation give none.
        double opacity = Scalar("VSR_Opacity", 0.9);
        JsonObject visor = new JsonObject
        {
            ["colour_01"] = new JsonArray(colour[0], colour[1], colour[2]),
            ["floor"] = floorColour[0],
            ["opacity"] = opacity,
            ["cube_intensity"] = Scalar("VSR_CubeMap_Intensity", 0.55),
            ["fresnel"] = Scalar("Fresnel_Control_Scalar", 0.75),
            ["normal"] = normal,
            ["cube"] = cube,
        };
        all["me_visor"] = visor;
        builder.Extras = all;
        builder.WithUnlitShader().WithAlpha(AlphaMode.BLEND)
            .WithBaseColor(new Vector4((float)colour[0], (float)colour[1], (float)colour[2], (float)opacity));
        return $", visor (opacity {opacity:0.##}, {(normal != null ? "normal map" : "no normal map")}, {(cube != null ? "cubemap" : "no cubemap")})";
    }

    // Vector parameters the dominant light's shader multiplies the specular color by, channel
    // by channel. ME1's human faces (HMM/HMF_HED_PROCustom_MASTER_FACE_MAT): the specular is
    // HED_Diff.a × HED_Spec_Add_Vector (and in the brows and beard a blend toward the diffuse),
    // and the creator's Skin Tone rows set the vector from 0.31 (darkest) to 0.75 (palest).
    private static readonly string[] SpecularTints = ["HED_Spec_Add_Vector"];

    // A parameter's default in a shader map's uniform expressions (the first expression naming
    // it), or null when none does.
    private static double[] ParameterDefault(MaterialShaderMap map, string parameter)
    {
        double[] Find(MaterialUniformExpression expression) => expression switch
        {
            MaterialUniformExpressionVectorParameter v when v.ParameterName.Instanced == parameter =>
                [v.DefaultValue.R, v.DefaultValue.G, v.DefaultValue.B, v.DefaultValue.A],
            MaterialUniformExpressionScalarParameter f when f.ParameterName.Instanced == parameter => [f.DefaultValue],
            MaterialUniformExpressionAppendVector append => Find(append.A) ?? Find(append.B),
            MaterialUniformExpressionFoldedMath math => Find(math.A) ?? Find(math.B),
            MaterialUniformExpressionClamp clamp => Find(clamp.Input) ?? Find(clamp.Min) ?? Find(clamp.Max),
            MaterialUniformExpressionSine sine => Find(sine.X),
            MaterialUniformExpressionUnaryOp unary => Find(unary.X),
            _ => null,
        };
        foreach (MaterialUniformExpression expression in (map.UniformPixelVectorExpressions ?? []).Concat(map.UniformPixelScalarExpressions ?? []))
        {
            if (expression != null && Find(expression) is double[] value)
                return value;
        }
        return null;
    }

    // A TextureFlipBook's current frame offset as GLSL over TIME, as UE3's UTextureFlipBook
    // ticks it: FrameRate frames a second through HorizontalImages x VerticalImages, looping, in
    // the order FBMethod gives (rows or columns, from one of the four corners). Null when the
    // slot's texture isn't a flipbook.
    private string FlipBookOffset(MaterialUniformExpressionTexture expression, ExportEntry baseMaterial, Defaults defaults)
    {
        defaults ??= Defaults.Of(baseMaterial);
        if (defaults.Texture(expression.TextureIndex) is not ExportEntry book || book.ClassName != "TextureFlipBook")
            return null;
        PropertyCollection props = book.GetProperties();
        int columns = Math.Max(props.GetProp<IntProperty>("HorizontalImages")?.Value ?? 1, 1);
        int rows = Math.Max(props.GetProp<IntProperty>("VerticalImages")?.Value ?? 1, 1);
        float rate = props.GetProp<FloatProperty>("FrameRate")?.Value ?? 4f;
        string method = props.GetProp<EnumProperty>("FBMethod")?.Value.Instanced ?? "TFBM_UL_ROW";
        string F(double v) => v.ToString("0.0#####", System.Globalization.CultureInfo.InvariantCulture);
        // The frame, then its position along and across the reading direction.
        string frame = $"mod(floor(TIME * {F(rate)}), {F(columns * rows)})";
        bool byRow = !method.EndsWith("_COL");
        string along = byRow ? $"mod({frame}, {F(columns)})" : $"mod({frame}, {F(rows)})";
        string across = byRow ? $"floor({frame} / {F(columns)})" : $"floor({frame} / {F(rows)})";
        string column = byRow ? along : across, row = byRow ? across : along;
        // Starting from the right or the bottom counts that axis backwards.
        if (method.StartsWith("TFBM_UR") || method.StartsWith("TFBM_LR"))
            column = $"({F(columns - 1)} - {column})";
        if (method.StartsWith("TFBM_LL") || method.StartsWith("TFBM_LR"))
            row = $"({F(rows - 1)} - {row})";
        return $"vec4({column} / {F(columns)}, {row} / {F(rows)}, 0.0, 0.0)";
    }

    // Decodes a texture into CarriedTextures under the key, once. False when it can't be read.
    private bool Carry(string key, ExportEntry texture)
    {
        if (CarriedTextures.TryGetValue(key, out MemoryImage? carried))
            return carried.HasValue;
        MemoryImage? image = Decode(texture);
        CarriedTextures[key] = image;
        return image.HasValue;
    }

    // Whether a shader texture slot holds a render target (a realtime reflection's).
    private bool IsRenderTarget(MaterialUniformExpressionTexture expression, ExportEntry baseMaterial, Dictionary<string, ExportEntry> textures,
        Defaults defaults = null)
    {
        if (expression is MaterialUniformExpressionTextureParameter parameter
            && textures.TryGetValue(parameter.ParameterName.Instanced, out ExportEntry overridden))
            return overridden.ClassName.Contains("RenderTarget");
        defaults ??= Defaults.Of(baseMaterial);
        return defaults.Entry(expression.TextureIndex) is IEntry texture && texture.ClassName.Contains("RenderTarget");
    }

    // The cubemap behind a shader cube slot, like TextureFor.
    private ExportEntry CubeFor(MaterialUniformExpressionTexture expression, ExportEntry baseMaterial, Dictionary<string, ExportEntry> textures,
        Defaults defaults = null)
    {
        if (expression is MaterialUniformExpressionTextureParameter parameter
            && textures.TryGetValue(parameter.ParameterName.Instanced, out ExportEntry overridden))
            return overridden.ClassName == "TextureCube" ? overridden : null;
        defaults ??= Defaults.Of(baseMaterial);
        return defaults.Texture(expression.TextureIndex) is ExportEntry texture && texture.ClassName == "TextureCube" ? texture : null;
    }

    // A cubemap's six faces in Direct3D order (+X, -X, +Y, -Y, +Z, -Z), or null.
    private ExportEntry[] CubeFaces(ExportEntry cube)
    {
        if (cube == null)
            return null;
        PropertyCollection props = cube.GetProperties();
        return new[] { "FacePosX", "FaceNegX", "FacePosY", "FaceNegY", "FacePosZ", "FaceNegZ" }
            .Select(name => _pcc.TryGetUExport(props.GetProp<ObjectProperty>(name)?.Value ?? 0, out ExportEntry face) ? face : null)
            .ToArray();
    }

    // A map baked from a texture (decoded at the capped mip), once per texture and kind.
    private MemoryImage? BakedMap(string kind, ExportEntry texture, Func<MaterialBaker.Pixels, MemoryImage?> bake)
    {
        string key = kind + ":" + texture.InstancedFullPath;
        if (_images.TryGetValue(key, out MemoryImage? cached))
            return cached;
        MaterialBaker.Pixels source = DecodePixels(texture);
        MemoryImage? baked = source != null ? bake(source) : null;
        _images[key] = baked;
        return baked;
    }

    private static readonly Regex NormalName = new(@"(norm|_n$|_nrm)", RegexOptions.IgnoreCase);
    private static readonly Regex SpecularName = new(@"(spec|_s$)", RegexOptions.IgnoreCase);
    private static readonly Regex NotSurfaceMapName = new(@"(mask|msk|overlay|detail)", RegexOptions.IgnoreCase);

    // The likeliest map of a kind, preferring one named like the diffuse (STA60_FLOOR01_Diff
    // -> STA60_FLOOR01_Norm) over shared detail and overlay maps.
    private static ExportEntry PickMap(List<ExportEntry> candidates, Regex kind, ExportEntry diffuse)
    {
        List<ExportEntry> maps = candidates.Where(t => kind.IsMatch(t.ObjectName.Instanced) && !NotSurfaceMapName.IsMatch(t.ObjectName.Instanced)).ToList();
        string diffuseName = diffuse?.ObjectName.Instanced;
        int cut = diffuseName?.LastIndexOf('_') ?? -1;
        if (cut > 0)
        {
            string prefix = diffuseName[..cut];
            ExportEntry matching = maps.FirstOrDefault(t => t.ObjectName.Instanced.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            if (matching != null)
                return matching;
        }
        return maps.FirstOrDefault();
    }

    // The blend mode of a section's material ("BLEND_Opaque" when unset or unresolvable).
    public string MaterialName(int materialUIndex) =>
        materialUIndex != 0 ? _pcc.GetEntry(materialUIndex)?.ObjectName.Instanced : null;

    public string LightingModel(int materialUIndex)
    {
        if (materialUIndex == 0 || !_pcc.TryGetUExport(materialUIndex, out ExportEntry material))
            return "MLM_Phong";
        return BaseMaterial(material)?.GetProperties().GetProp<EnumProperty>("LightingModel")?.Value.Instanced ?? "MLM_Phong";
    }

    public string BlendMode(int materialUIndex)
    {
        if (materialUIndex == 0 || !_pcc.TryGetUExport(materialUIndex, out ExportEntry material))
            return "BLEND_Opaque";
        return BaseMaterial(material)?.GetProperties().GetProp<EnumProperty>("BlendMode")?.Value.Instanced ?? "BLEND_Opaque";
    }

    // Follows a material instance's parents up to the Material it derives from.
    private ExportEntry BaseMaterial(ExportEntry material)
    {
        for (ExportEntry current = material; current != null;)
        {
            // DecalMaterial is a Material subclass (the Chora's Den sign).
            if (current.ClassName is "Material" or "DecalMaterial")
                return current;
            current = Parent(current, current.GetProperties().GetProp<ObjectProperty>("Parent")?.Value ?? 0);
        }
        return null;
    }

    private static readonly Regex NotDiffuseName = new(@"(norm|_n$|_nrm|spec|_s$|mask|_m$|emis|_e$|glow|cube|_env|rough|detail|noise)", RegexOptions.IgnoreCase);
    private static readonly Regex DiffuseName = new(@"(diff|_d$|_dif|_col|albedo|base)", RegexOptions.IgnoreCase);

    // The likeliest diffuse among a material's parameter textures and the textures its base
    // material samples directly, judged by name: "_Diff"/"_D"-style names win, and normal,
    // specular, mask, and emissive maps are never picked.
    private ExportEntry GuessDiffuseTexture(ExportEntry material, IEnumerable<ExportEntry> parameterTextures)
    {
        List<ExportEntry> candidates = CandidateTextures(material, parameterTextures);
        List<ExportEntry> usable = candidates.Where(t => !NotDiffuseName.IsMatch(t.ObjectName.Instanced)).ToList();
        return usable.FirstOrDefault(t => DiffuseName.IsMatch(t.ObjectName.Instanced)) ?? usable.FirstOrDefault();
    }

    // A material's parameter textures plus every texture its base material samples directly.
    private List<ExportEntry> CandidateTextures(ExportEntry material, IEnumerable<ExportEntry> parameterTextures)
    {
        // Realtime reflections' render targets hold no image.
        List<ExportEntry> candidates = new List<ExportEntry>(parameterTextures.Where(t => !t.ClassName.Contains("RenderTarget")));
        ExportEntry baseMaterial = BaseMaterial(material);
        if (baseMaterial != null)
        {
            try
            {
                Material binary = ObjectBinary.From<Material>(baseMaterial);
                foreach (int uIndex in binary.SM3MaterialResource?.UniformExpressionTextures ?? [])
                {
                    if (_pcc.TryGetUExport(uIndex, out ExportEntry tex) && tex.ClassName == "Texture2D")
                        candidates.Add(tex);
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"  could not read {baseMaterial.InstancedFullPath}: {ex.Message}");
            }
        }
        return candidates;
    }

    private static Vector3 LinearColor(StructProperty c) => new Vector3(
        c.GetProp<FloatProperty>("R")?.Value ?? 0f,
        c.GetProp<FloatProperty>("G")?.Value ?? 0f,
        c.GetProp<FloatProperty>("B")?.Value ?? 0f);

    // A texture as embedded: ME1's own data and mips from the largest mip within
    // MaxTextureSize, or that mip encoded by us when its format has no DDS mapping. Once per
    // texture.
    internal MemoryImage? Decode(ExportEntry texture)
    {
        if (_images.TryGetValue(texture.InstancedFullPath, out MemoryImage? cached))
            return cached;
        MemoryImage? image = null;
        try
        {
            Texture2D texture2D = new Texture2D(texture);
            // Mips are listed largest first; some are empty or point at data a smaller mip
            // doesn't need, so the next one down is tried.
            foreach (Texture2DMipInfo mip in EmbeddableMips(texture2D))
            {
                image = DdsTextures.Original(texture, mip.width);
                if (image == null && MaterialBaker.Pixels.MipBgra(texture, texture2D, mip) is byte[] bgra)
                    image = DdsTextures.Encode(bgra, mip.width, mip.height, normalMap: false);
                if (image != null)
                    break;
            }
            if (image == null)
                Console.Error.WriteLine($"  could not decode {texture.InstancedFullPath}");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Console.Error.WriteLine($"  could not decode {texture.InstancedFullPath}: {ex.Message}");
        }
        _images[texture.InstancedFullPath] = image;
        return image;
    }

    // A texture's pixels at the mip Decode embeds, for the maps baked from it.
    private MaterialBaker.Pixels DecodePixels(ExportEntry texture)
    {
        try
        {
            Texture2D texture2D = new Texture2D(texture);
            foreach (Texture2DMipInfo mip in EmbeddableMips(texture2D))
            {
                if (MaterialBaker.Pixels.FromMip(texture, texture2D, mip) is MaterialBaker.Pixels pixels)
                    return pixels;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Console.Error.WriteLine($"  could not decode {texture.InstancedFullPath}: {ex.Message}");
        }
        return null;
    }

    // The non-empty mips within MaxTextureSize (every one when uncapped), largest first; the top
    // one when none fits (a texture cooked without mips, such as the Wards' 4096 px sky).
    private IEnumerable<Texture2DMipInfo> EmbeddableMips(Texture2D texture2D)
    {
        List<Texture2DMipInfo> mips = texture2D.Mips.Where(m => m.storageType != StorageTypes.empty).ToList();
        List<Texture2DMipInfo> fitting = mips.Where(m => MaxTextureSize <= 0 || (m.width <= MaxTextureSize && m.height <= MaxTextureSize)).ToList();
        return fitting.Count > 0 ? fitting : mips.Take(1);
    }
}
