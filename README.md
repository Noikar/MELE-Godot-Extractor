# MELE-Godot-Extractor

**LexExport** turns Mass Effect Legendary Edition game files into glTF (`.glb`) models, levels,
effects, textures, music, and sounds that Godot loads directly. It reads the game's packages
through [Legendary Explorer](https://github.com/ME3Tweaks/LegendaryExplorer)'s `LegendaryExplorerCore`,
and it's the first-run asset extractor of the Mass Effect Zero fan project.

**No game files are included.** You need your own copy of Mass Effect Legendary Edition. The
tool reads it from your install, so a game built on it can do the same: each player extracts the
assets from their own copy, and nobody hosts or redistributes BioWare's or EA's work.

Not affiliated with or endorsed by EA, BioWare, or ME3Tweaks.

## What it exports

- **Characters and weapons** (`mesh`): skinned meshes on a merged skeleton (body, head, hair),
  animation clips, and materials. Cooking strips ME1's material graphs, so each material is baked
  from its compiled pixel shader: diffuse, emissive, normal, and specular maps that match how the
  game draws them, including tints and per-NPC overrides. A weapon can also carry its shot,
  clip, and impact sounds and effects (`--sounds`, `--vfx`).
- **Levels** (`level`): the static world of a level's sublevels in one `.glb`: mesh instances,
  lights (with UE3's lighting channels), start markers, ME1's lightmaps, particle emitters,
  placeables' and ambient sounds, and player collision (hulls and trimeshes under a `Collision`
  node). A level can also take named actors from another package (`--borrow`, optionally clipped
  to a box), and lists its NPCs' looks in a looks manifest that exports each one as its own model.
- **Props** (`prop`): one static mesh in its own frame, its materials baked from their compiled
  shaders like a character's (the emissive glow on its own texture, so a game can switch it), with
  its simplified collision; through a props manifest, optionally a hologram screen per state.
- **Music** (`music`): a level's area music as `.ogg` from ME1's ISACT banks, with
  `music.json` holding each track's loop points, fade times, and volume.
- **Powers** (through a powers manifest): ME3's effects for a power as `vfx.glb`, with their
  particle systems and translated shaders, and LE2/LE3's Wwise sounds as `.wav` with
  `sounds.json`, decoded by [vgmstream](https://github.com/vgmstream/vgmstream).
- **Heads** (`heads`): a survey of every morph face in the three games' level packages, with
  what references it and the colors it carries, as JSON ids and paths for a character creator.
- **Manifests** (`manifest`): batch exports from a JSON list. This is what a game runs on first
  launch, with machine-readable progress lines.
- **Inspection tools** for working out a new level or asset: `list`, `exports`, `props`,
  `texture`, `shaders`, `particles`, `vfx`, `refs`, `2da`, `conversation`, `script`, `isb`,
  `streambank`, `wwise`, `decals`, `reflect`, `find`.

Run the tool with no arguments for the full command reference. Package paths can be written
`ME1/<file>.pcc` (or `ME2`, `ME3`), relative to the game root.

## Layout

- `Core/`: the entry point, the `manifest` and `extract` queue, and shared helpers (output files,
  core limits, UE-to-glTF space, finding the game)
- `Characters/`: skinned meshes, skeletons, animation clips, morph faces, the heads survey
- `Levels/`: level export (geometry merging, lights, lightmaps, collision, pawns, movers, decals)
- `Materials/`: material and shader baking, shader translation, textures and DDS
- `Audio/`: ISACT music and banks, sounds, LE2/LE3 Wwise
- `Vfx/`: particle systems and power and weapon effects
- `Props/`: single static meshes as props
- `Dialogue/`: conversations and ME1's talk files
- `Inspect/`: the inspection commands
- `Manifests/`: Mass Effect Zero's manifests (see [Manifests](#manifests))
- `Scripts/`: build helpers (vgmstream, the Legendary Explorer source zip) and the character
  creator's manifest generators

## Building

You need:

- Windows, the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), and
  [PowerShell 7](https://github.com/PowerShell/PowerShell) (`pwsh`)
- Mass Effect Legendary Edition (Steam or EA app)
- A [Legendary Explorer](https://github.com/ME3Tweaks/LegendaryExplorer/releases) release,
  extracted to a folder. The tool is built and tested against **6.6.0.6689** (its DLLs report that file version too).

```
dotnet build -c Release -p:LexDir="C:\path\to\Legendary Explorer"
dotnet run -c Release -p:LexDir="C:\path\to\Legendary Explorer" -- locate
```

`LexDir` defaults to `%USERPROFILE%\Downloads\Legendary Explorer`. At runtime the tool loads
LEX's DLLs from there, from next to its own executable (a published build), or from the
`LEX_DIR` environment variable. The developer commands find the game through `ME_LE_ROOT`
(the folder holding `Game\ME1`), or else take the first install `locate` finds; `locate` prints
the installs it finds through Steam and the EA app.

The first build needs an internet connection: `Scripts/vgmstream.ps1` downloads a pinned
[vgmstream](https://github.com/vgmstream/vgmstream) release (checked by its SHA-256 and cached
in `obj/vgmstream/`) and puts `vgmstream-cli` in `vgmstream/` beside the build. The tool runs it
as a separate program to decode LE2 and LE3's Wwise audio.

### Publishing a self-contained build

```
dotnet publish -c Release -r win-x64 --self-contained true -p:LexDir="..." -o <out folder>
```

This produces a folder players can run without .NET or Legendary Explorer installed. It holds
LEX's runtime DLLs, vgmstream, the GPL license, this tool's source, `THIRD-PARTY-NOTICES.txt`,
and a zip of the Legendary Explorer source matching the shipped DLLs. `Scripts/lex_source.ps1` fetches
that zip from the release tag named by `LegendaryExplorerCore.dll`'s file version (it needs
`git`), and it fails the publish if LEX has no such tag.

## Manifests

A manifest is a list of entries for `manifest` to export. `characters.json`, `weapons.json`,
`levels.json`, `powers.json`, `props.json`, `glyphs.json`, and `parts.json` (with its colors, `swatches.json`) in `Manifests/` are Mass Effect Zero's own, kept as working examples:

- **Character and weapon entries** name a `package`, an `out` path, and the `args` passed to
  `mesh` (meshes, `--mat`, `--morph`, `--override`, `--anim <AnimSequence>=<Clip>[@other.pcc]`, ...).
- **Level entries** name their sublevel `packages` (wildcards allowed), the area `music`, start
  `markers`, Rapid Transit stages (`transit`), which `npcs` to bake, the persistent level holding
  their `music_volumes` and `stream_volumes`, the playable area's `collision_bounds`, and any
  actors to `borrow` from other packages. A level writes `<id>.looks.json` beside its `.glb`, a
  manifest of its NPCs' looks; run it through `manifest` to export each look as a model.
- **Power entries** name a `package`, the power class whose effects to export (`vfx`), and the
  Wwise events to export as its `sounds`.
- **Prop entries** name a `package`, a StaticMesh (`mesh`), and an `out` path. The mesh is written
  in its own frame with its materials baked from their compiled shaders (emissive on its own
  texture) and its simplified collision. An optional `screen` lays a quad over the prop's screen
  per state (`corners`, and per state a hologram `texture` from the same package and a `tint`).
- **Glyph entries** name a `package` and its `glyphs`, `{ <id>: <Texture2D path> }`, each written
  as `<id>.png` at its stored size. `tint` is for the game (whether it recolors the icon).

```
LexExport manifest Manifests/characters.json "<game root>" "<out folder>" [--only <id>,...] [--lanes <n>] [--background]
```

The tool prints `PROGRESS <n>/<total> <name>` as each entry starts, `OK <id>` after each success,
and `FAILED <name>: <reason>` after each failure. The exit code is 0 only when every entry
exported. `--background` runs at below-normal priority on half the cores, for extracting while a
game is being played.

## Using the output in Godot

The `.glb` files are standard glTF 2.0, Y-up, in meters. They use two glTF extensions that
Godot's importer skips. The loaders in [`godot/`](godot/) add them:

- **`DdsExtension.gd`** reads `MSFT_texture_dds`. Every texture is DDS (ME1's own block-compressed
  data where a texture is carried unchanged, or BC1, BC3, or BC5 for baked maps) with mipmaps, so
  textures reach the GPU as stored instead of as uncompressed RGBA. BC5 normal maps hold X and Y
  only, so Z must be rebuilt from them.
- **`SpecularExtension.gd`** reads `KHR_materials_specular`. Each material's baked specular map
  (color in RGB, Phong power in alpha as `log2(power) / 8`) and its color scale are stored on the
  imported material as metadata (`me_specular`, `me_specular_scale`) for your own shader to use.

Register both before loading a file:

```gdscript
DdsExtension.ensure_registered()
SpecularExtension.ensure_registered()

var document: GLTFDocument = GLTFDocument.new()
var state: GLTFState = GLTFState.new()
if document.append_from_file(path, state) == OK:
	var scene: Node = document.generate_scene(state)
```

The loaders need a Godot version with `Image.load_dds_from_buffer` (4.4 and later). They're
tested on 4.8.

## Roadmap

Planned work on the extractor:

- **Characters:** `mesh --mat` taking materials from other packages (`@package`, for more armor
  colors), and translucent glass (quarian helmet visors draw opaque today).
- **Levels:**
  - Static props (furniture, crates, stalls) as their own entries with per-prop collision,
    instead of one trimesh per sublevel.
  - NPC looks borrowed from other levels, so crowds aren't clones, and idle clips for skeletons
    a level has none of.
  - Lit translucent materials exported as translucent, the cubemap reflections of props whose
    master material lives in `BIOC_Materials`, shaders that read the scene color, and
    spotlights' real radii.
- **Audio:** every track of a multi-track music event (only the first today), reverb volumes
  (`ReverbVolume`, `BioAudioVolume`), and ISACT sound entities' timelines, so a level's ambient
  sounds can be sequenced as ME1 plays them.
- **Codex:** ME1's codex entries from `BioCodexMap`.

## License

- **The extractor** (everything outside `godot/`) is GPLv3 ([LICENSE](LICENSE)), because it links
  Legendary Explorer, which is GPLv3. [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) lists
  every bundled component's license.
- **The Godot loaders** (`godot/`) are MIT ([godot/LICENSE](godot/LICENSE)).

A game that runs the extractor as a separate program, and only reads the files it writes, is not
bound by the GPL and can use any license, closed or open. The GPL's aggregation clause (GPLv3
§5) covers that case. The loaders are MIT so that they can be compiled into such a game. If you
ship the extractor with your game, you ship GPL software. Include its license and source, as a
published build does on its own.
