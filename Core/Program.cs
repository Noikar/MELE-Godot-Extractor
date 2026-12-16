using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using LegendaryExplorerCore;
using LegendaryExplorerCore.Compression;
using LegendaryExplorerCore.Packages;
using SharpGLTF.Scenes;

namespace LexExport;

public static class Program
{
    // Folder of an extracted Legendary Explorer release. Baked in at build time from the
    // LexDir MSBuild property; override at runtime with the LEX_DIR environment variable.
    public static readonly string LexDir = ResolveLexDir();

    // The Legendary Edition install. The manifest command takes it as an argument (the game
    // passes the player's install); the developer commands use ME_LE_ROOT, else the first
    // install `locate` finds.
    public static string GameRoot = Environment.GetEnvironmentVariable("ME_LE_ROOT");

    // Names the install on any command's line (Run).
    private const string GameRootArg = "--game-root=";

    // How every .glb is written. SharpGLTF merges all meshes' vertices into one shared buffer
    // view by default, and Godot's glTF parser copies an accessor's whole buffer view each time
    // it decodes one: on the Wards (one 25 MB view, about 18,000 accessors) that took 117 s of
    // a 121 s load. Unmerged, each mesh gets its own views and the same level parses in 5 s.
    public static readonly SceneBuilderSchema2Settings GltfSettings = new()
    {
        UseStridedBuffers = true,
        MergeBuffers = false,
    };

    // How every .glb is saved: without SharpGLTF's validation pass, which checks the whole model
    // (every accessor of the Wards' 800 MB) and changes nothing in the file.
    public static readonly SharpGLTF.Schema2.WriteSettings GlbSettings = new()
    {
        Validation = SharpGLTF.Validation.ValidationMode.Skip,
    };

    public static int Main(string[] args)
    {
        // The game reads our output as UTF-8 and parses numbers the invariant way. With the
        // system's culture (en-SE: "0,5", a no-break space between a Vector3's parts) written in
        // the console's OEM code page, the no-break space arrived as byte 0xFF and flooded the
        // client log with "Invalid UTF-8 leading byte". No BOM, so the first line stays clean.
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = System.Globalization.CultureInfo.InvariantCulture;
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.InvariantCulture;

        if (args.Length == 0)
        {
            PrintUsage();
            return 1;
        }

        // LegendaryExplorerCore and its dependencies stay in the LEX folder; load them from there.
        AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
        {
            string path = Path.Combine(LexDir, new AssemblyName(e.Name).Name + ".dll");
            return File.Exists(path) ? Assembly.LoadFrom(path) : null;
        };

        return Run(args);
    }

    // Kept separate from Main so the JIT doesn't touch LEX types before the resolver is set.
    private static int Run(string[] args)
    {
        // Finding the install needs nothing from LEX or the game.
        if (args[0] == "locate")
            return LocateCommand.Run();

        // --game-root=<dir> names the install for any command (the game passes the player's
        // install to the quick music step it runs before `extract`); it's taken out of the
        // arguments, so commands with open-ended lists don't read it as one of theirs.
        string rootArg = args.FirstOrDefault(a => a.StartsWith(GameRootArg, StringComparison.Ordinal));
        if (rootArg != null)
        {
            GameRoot = rootArg[GameRootArg.Length..];
            args = [.. args.Where(a => !a.StartsWith(GameRootArg, StringComparison.Ordinal))];
            Console.SetError(Console.Out);
        }
        if ((args[0] == "manifest" && args.Length >= 4) || (args[0] == "extract" && args.Length >= 3))
        {
            GameRoot = args[0] == "extract" ? args[1] : args[2];
            // The game reads a single pipe; an unread stderr could fill up and stall us.
            Console.SetError(Console.Out);
        }
        if (string.IsNullOrEmpty(GameRoot))
            GameRoot = LocateCommand.Installs().FirstOrDefault();
        if (GameRoot == null)
        {
            Console.Error.WriteLine("No Legendary Edition install found; set ME_LE_ROOT to the folder holding Game\\ME1.");
            return 2;
        }

        // Always one core free; --background (the game extracting while it's played) takes half,
        // and --below-normal (the game's first run) lowers the priority alone.
        ParallelLimits.Apply(background: args.Contains("--background"), belowNormal: args.Contains("--below-normal"));

        // Native helpers LEX ships next to its DLLs (texture conversion, etc.).
        SetDllDirectory(LexDir);
        if (Wine.IsRunning)
            Wine.UseShippedShaderCompiler(LexDir);

        LegendaryExplorerCoreLib.InitLib(TaskScheduler.Default, s => Console.Error.WriteLine($"[LEX] {s}"));

        // LE packages are Oodle-compressed; the game ships the decompressor.
        if (!OodleHelper.EnsureOodleDll(GameRoot) && !LoadGameOodle(GameRoot))
        {
            Console.Error.WriteLine($"Could not load the Oodle DLL from {GameRoot}.");
            return 2;
        }

        try
        {
            return args[0] switch
            {
                "list" when args.Length >= 2 => ListCommand.Run(args[1], args.Length >= 3 ? args[2] : null),
                "mesh" when args.Length >= 4 => MeshCommand.Run(args[1], args[2], args[3..]),
                "level" when args.Length >= 3 => LevelCommand.Run(args[1], args[2..]),
                "prop" when args.Length >= 4 => RunProp(args[1], args[2], args[3]),
                "find" when args.Length >= 5 => FindCommand.Run(args[1], args[2], args[3], args[4]),
                "heads" when args.Length >= 2 => LevelBuilder.RunHeads(args[1], args[2..]),
                "clothes" when args.Length >= 2 => LevelBuilder.RunClothes(args[1], args[2..]),
                "manifest" when args.Length >= 4 => ManifestCommand.Run(args[1], args[3], args[4..]),
                "extract" when args.Length >= 3 => ExtractCommand.Run(args[2]),
                "music" when args.Length >= 3 => MusicCommand.Run(args[1], args[2..]),
                "wwise-music" when args.Length >= 3 => MusicCommand.RunWwise(args[1], args[2..]),
                "exports" when args.Length >= 2 => ExportsCommand.Run(args[1], args.Length >= 3 ? args[2] : null),
                "props" when args.Length >= 3 => PropsCommand.Run(args[1], args[2]),
                "texture" when args.Length >= 4 => TextureCommand.Run(args[1], args[2], args[3], args.Contains("--dds")),
                "particles" when args.Length >= 3 => ParticlesCommand.Run(args[1], args[2]),
                "vfx" when args.Length >= 3 => VfxCommand.Run(args[1], args[2]),
                "shaders" when args.Length >= 3 => ShadersCommand.Run(args[1], args[2..]),
                "2da" when args.Length >= 3 => TableCommand.Run(args[1], args[2]),
                "items" when args.Length >= 2 => ItemsCommand.Run(args[1]),
                "difficulty" when args.Length >= 2 => DifficultyCommand.Run(args[1]),
                "armor-audit" when args.Length >= 3 => ArmorAuditCommand.Run(args[1], args[2]),
                "creator" when args.Length >= 2 => CreatorCommand.Run(args[1..]),
                "faces" when args.Length >= 4 => FacesCommand.Run(args[1..]),
                "conversation" when args.Length >= 3 => ConversationCommand.Run(args[1], args[2]),
                "isb" when args.Length >= 2 => IsbCommand.Run(args[1], args.Length >= 3 && args[2] != "-" ? args[2] : null,
                    args.Length >= 4 ? args[3] : null),
                "streambank" when args.Length >= 3 => StreamBankCommand.Run(args[1], args[2], args.Contains("--raw")),
                "reflect" when args.Length >= 2 => ReflectCommand.Run(args[1]),
                "decals" when args.Length >= 2 => DecalsCommand.Run(args[1]),
                "lightmaps" when args.Length >= 3 => LightmapsCommand.Run(args[1], args[2], args.Length >= 4 ? int.Parse(args[3]) : 20),
                "refs" when args.Length >= 3 => RefsCommand.Run(args[1], args[2]),
                "cars" when args.Length >= 2 => LevelBuilder.DescribeCars(args[1]),
                "gfx" when args.Length >= 4 => GfxCommand.Run(args[1], args[2], args[3]),
                "script" when args.Length >= 3 => ScriptCommand.Run(args[1], args[2..]),
                "wwise" when args.Length >= 3 => WwiseExport.Describe(ResolvePackage(args[1]), args[2]),
                _ => PrintUsage(),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 3;
        }
    }

    private static int RunProp(string package, string outPath, string meshPath)
    {
        LevelBuilder.ExportProp(package, outPath: outPath, meshPath: meshPath);
        return 0;
    }

    private static int PrintUsage()
    {
        Console.WriteLine("""
            LexExport — Mass Effect LE asset exporter (via LegendaryExplorerCore)

              list <package.pcc> [filter]
                  Lists SkeletalMesh / AnimSet / AnimSequence / Texture2D / Material exports.
                  [filter] is a case-insensitive substring of the export path.

              mesh <package.pcc> <out.glb> <SkeletalMesh path>... [--anim <AnimSequence path>[=Clip]]...
                  Exports the meshes into one skinned .glb on a merged skeleton (body + head),
                  with each --anim baked in as a clip. --check <AnimSequence> verifies the
                  animation conventions against the bind pose instead.
                  --mat <MaterialInstance>,... after a mesh swaps its materials (color variant).
                  --morph <BioMorphFace> adds a morph head, its hair, and the character's
                  appearance overrides. --hide <name> drops sections whose material matches.
                  --morph-targets <MorphTargetSet> after a mesh carries the set's targets as glTF
                  morph targets, with their face-bone offsets in the Armature's extras.

              level <out.glb> <package.pcc>... [--max-texture <px>] [--markers <package.pcc> <tags>]
                  Exports the static world of the packages (a level's sublevels; wildcards
                  allowed, e.g. ME1/BIOA_STA60_??_LAY.pcc) into one .glb: mesh instances,
                  lights, start markers, and the player collision as hull and trimesh
                  meshes under a "Collision" node. Textures are capped at 1024 px by default.
                  --markers adds another package's start locations whose Tag matches,
                  e.g. --markers ME1/BIOA_STA00.pcc start_sta60_*
                  --transit adds another package's Rapid Transit stages (BioStages) whose Tag
                  matches, e.g. --transit ME1/BIOA_STA00.pcc stage_callCab?

              prop <package.pcc> <out.glb> <StaticMesh path>
                  Exports one StaticMesh as a prop in its own frame (props.json): its materials
                  baked from their compiled shaders, emissive on its own texture, and its
                  simplified collision as hulls under PropAsset/Collision.

              find <folder> <file glob> <class> <filter>
                  Searches every package matching the glob for exports of <class> whose path
                  contains <filter>, e.g.: find <CookedPCConsole> BioH_*.pcc AnimSequence Idle

              heads <out.json> [--games ME1,ME2,ME3] [--glob <game>=<pattern>,...] [--only <package glob>] [--background]
              clothes <out.json> [--games ME1,ME2,ME3] [--only <package glob>] [--background]
                  Harvests every BioMorphFace in the games' level packages (LE1 BIOA_*, LE2 and
                  LE3 BioD_*) with its users and their colors, plus the quarian suits, into the
                  creator's heads.json (an existing file's "exclude" list is kept).

              faces <parts.json> <species> <out.bin> [--check <parts folder>]
                  Writes the species' face sliders' data (every curated head's shape against
                  ME1's base head, FacesCommand.cs); --check compares each head rebuilt from it
                  with its exported .glb.

              manifest <characters.json|weapons.json|levels.json|powers.json|canon.json|props.json|glyphs.json|parts.json> <game root> <out folder> [--only <id>,...] [--lanes <n>]
                  Exports every entry of the manifest (character or weapon models, levels with their
                  music, powers' sounds, conversations' canon lines and voices, props, or button
                  glyphs) from that install into the folder, several at once, printing "START",
                  "OK", and "FAILED" lines for each (ExtractQueue.cs). --only exports just those
                  entries; --lanes runs at most n at once.

              extract <game root> <job.json> [--below-normal]
                  The game's first-run extraction: every manifest the job lists, in one shared
                  queue, each level's NPC looks queued as soon as the level is written
                  (ExtractCommand.cs). --below-normal runs at below-normal priority.

              music <out folder> <MusicID>...
                  Exports Mass Effect 1's area music by MusicID (the names its music volumes
                  carry, e.g. Wards): <out folder>/<musicid>.ogg, as stored in the game's ISACT
                  bank, plus music.json with each track's loop, fade times, and volume.

              wwise-music <out folder> <id>=<WwiseEvent path>@<package>...
                  Exports LE2/LE3 interactive music (a playlist looping one segment, e.g.
                  me3_title=Wwise_Main_Menu_Streaming.Play_mus_main_menu@ME3/SFXGame.pcc):
                  <out folder>/<id>.wav, merged into music.json with its loop points and fades.
                  A WwiseStream path in place of the event exports the one segment playing it,
                  looped into itself (LE2, e.g. extracting=Wwise_Mordin_Acq_Music.
                  mus_mordin_acq_conv_1_wav@ME2/BioSnd_OmgPrA.pcc).

              --game-root=<folder>
                  On any command: the Legendary Edition install to read (else ME_LE_ROOT, else
                  the first install `locate` finds).

              locate
                  Prints "FOUND <path>" for each Legendary Edition install found through Steam
                  or the EA app.

            Inspection (for developers reading a new level or asset):

              exports <package.pcc> [filter]
                  Lists exports (index, class, path, size) whose path or class contains [filter].

              props <package.pcc> <filter>
                  Prints the properties of exports whose path contains <filter> (or whose class
                  is <filter>, e.g. SkyLightComponent).

              texture <package.pcc> <filter> <out folder> [--dds]
                  Writes each Texture2D whose path contains <filter> to <out folder> as PNG,
                  as stored (for working out a tinted material's recipe). --dds writes the
                  format and mips ME1 stores instead, as the exports carry them.

              vfx <package.pcc> <power class>
                  Prints a power's effect templates (from its class default, e.g.
                  SFXPowerCustomAction_Warp): their modules, which particle emitters can be
                  read, and each material's translation (ME3: shaders from RefShaderCache).

              shaders <out folder> <package.pcc>... [--filter <material>] [--skinned] [--cache <package>]
                  Writes each base Material's base-pass pixel shaders, disassembled, with its
                  uniform slots and the instances using it: <out folder>/<Material>.txt.
                  --skinned dumps the skeletal-mesh (character) variants instead. --cache reads
                  the compiled shaders from another package (a level, or RefShaderCache-PC-D3D-SM5.upk).

              2da <package.pcc> <export path>
                  Prints a Bio2DA table as tab-separated rows.

              creator export <parts folder>
                  ME1's human creator: both base heads with their morph targets, every hair,
                  the textures its tables name, and creator/human.json (CreatorCommand).
              creator check-save <head.json> <male|female>
                  Rebuilds a saved LE1 head from its features and prints how far it lands.

              isb <bank.isb> [out folder|-] [filter]
                  Lists an ISACT bank's samples (by indx), and with a folder, extracts them.

              streambank <package.pcc> <export path> [--raw]
                  Prints a BioSoundNodeWaveStreamingData's ISACT index as a chunk tree.

              reflect <filter>
                  Prints the public members of LegendaryExplorerCore types matching <filter>.

              script <package.pcc> <filter>...
                  Decompiles the UnrealScript Functions and States whose path contains a filter
                  (and a Class whose path ends with one), for porting game behavior.

              wwise <package.pcc> <filter>
                  Prints each WwiseEvent whose path contains <filter>: its actions, the node tree
                  they play (volumes, pitches, each sound's media and where it is), and its layers.

            Package paths may be written ME1/<file>.pcc (or ME2, ME3), relative to the game root.
            """);
        return 1;
    }

    // "ME2/BioP_ProFre.pcc" -> <game root>\Game\ME2\BioGame\CookedPCConsole\BioP_ProFre.pcc, and a DLC's
    // "ME3/DLC_EXP_Pack002/BioD_Omg001_620Nyreen_Conv.pcc" ->
    // <game root>\Game\ME3\BioGame\DLC\DLC_EXP_Pack002\CookedPCConsole\BioD_Omg001_620Nyreen_Conv.pcc.
    // Anything else is returned unchanged (a full path, or a name resolved by the caller).
    public static string ResolvePackage(string path)
    {
        Match dlc = Regex.Match(path, @"^(ME[123])[/\\](DLC_[^/\\]+)[/\\](.+)$", RegexOptions.IgnoreCase);
        if (dlc.Success)
        {
            return Path.Combine(GameRoot, "Game", dlc.Groups[1].Value.ToUpperInvariant(), "BioGame", "DLC",
                dlc.Groups[2].Value, "CookedPCConsole", dlc.Groups[3].Value);
        }

        Match match = Regex.Match(path, @"^(ME[123])[/\\](.+)$", RegexOptions.IgnoreCase);
        return match.Success
            ? Path.Combine(GameRoot, "Game", match.Groups[1].Value.ToUpperInvariant(), "BioGame", "CookedPCConsole", match.Groups[2].Value)
            : path;
    }

    // The reverse: <game root>\Game\ME1\BioGame\CookedPCConsole\BIOA_STA60_02_DSG.pcc ->
    // "ME1/BIOA_STA60_02_DSG.pcc", so a manifest names a package on any install.
    public static string GameRelative(string path)
    {
        Match dlc = Regex.Match(path ?? "", @"[/\\](ME[123])[/\\]BioGame[/\\]DLC[/\\](DLC_[^/\\]+)[/\\]CookedPCConsole[/\\](.+)$",
            RegexOptions.IgnoreCase);
        if (dlc.Success)
            return $"{dlc.Groups[1].Value.ToUpperInvariant()}/{dlc.Groups[2].Value}/{dlc.Groups[3].Value}";

        Match match = Regex.Match(path ?? "", @"[/\\](ME[123])[/\\]BioGame[/\\]CookedPCConsole[/\\](.+)$", RegexOptions.IgnoreCase);
        return match.Success ? $"{match.Groups[1].Value.ToUpperInvariant()}/{match.Groups[2].Value}" : path;
    }

    // EnsureOodleDll only finds the DLL through LEX's own install detection (the registry),
    // which comes up empty under Wine/Proton, and it never looks under the root it's given.
    // Each game ships the DLL in Game\ME<n>\Binaries\Win64, so load the first one there.
    private static bool LoadGameOodle(string gameRoot)
    {
        foreach (string game in new[] { "ME1", "ME2", "ME3" })
        {
            string dll = Path.Combine(gameRoot, "Game", game, "Binaries", "Win64", CompressionHelper.OODLE_DLL_NAME);
            if (!File.Exists(dll))
                continue;
            try
            {
                OodleHelper.LoadOodleDll(dll);
                return true;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Couldn't load {dll}: {ex.Message}");
            }
        }
        return false;
    }

    private static string ResolveLexDir()
    {
        string env = Environment.GetEnvironmentVariable("LEX_DIR");
        if (!string.IsNullOrEmpty(env))
            return env;
        // Shipped extractor: the LEX DLLs sit next to the executable.
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "LegendaryExplorerCore.dll")))
            return AppContext.BaseDirectory;
        return typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "LexDir")?.Value ?? "";
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectory(string lpPathName);
}
