using System.Diagnostics;
using System.Text.Json.Nodes;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;

namespace LexExport;

// Exports Legendary Edition 2 and 3 sounds, which are Wwise (ME1's are ISACT: SoundExport).
//
// A WwiseEvent export names its bank (Relationships.Bank) and its HIRC id (Id). In the bank's
// hierarchy (HIRC) the Event lists actions; each Play action targets a node: a Sound (one WEM),
// a random or sequence container (its children are variants, one picked per play), a blend
// container (its children play together, as layers), or a switch (its first child). Volumes and
// pitches add up from the sound through its parents (containers, actor mixers), in dB and cents.
// A WEM is in some bank's media (DIDX/DATA, LEX's EmbeddedFiles) or, when streamed, in a
// WwiseStream export pointing into an .afc file. Banks share media: Warp's cast plays a sound
// whose WEM is in Wwise_Power_Shared, in SFXGame.pcc, so the event's own package is searched
// first, then SharedPackages.
//
// LEX parses Event and EventAction objects only, so the rest is read here from the v134 (LE3)
// layout:
//   Sound:     u32 plugin, u8 stream type, u32 source id, u32 media size, u8 source bits,
//              [u32 size + params for a source plugin (plugin & 0xF == 2)], then NodeBase.
//   Container, actor mixer: NodeBase first.
//   NodeBase:  u8 override FX, u8 FX count, [u8 bypass + 7 bytes per FX], u8 override
//              attachment, u32 bus, u32 parent, u8 flags, then props (u8 count, ids, 4-byte
//              values: 0x00 volume dB, 0x02 pitch cents, 0x46 attenuation id) and ranged props
//              (u8 count, ids, min/max float pairs).
//   Attenuation: u8 cone enabled, [cone], 7 curve indices, u8 curve count, curves (u8 scaling,
//              u16 point count, points of (f32 from, f32 to, u32 interpolation)); curve 0 is
//              volume over distance, in Unreal units.
// Children are found by their parent id, which covers every container type.
//
// WEMs are decoded with vgmstream-cli (shipped beside the extractor in vgmstream/) to .wav.
public static class WwiseExport
{
    private static readonly string[] SharedPackages = ["SFXGame.pcc"];

    private const uint PropVolume = 0x00, PropPitch = 0x02, PropAttenuation = 0x46;

    // One HIRC node, as far as playing it goes.
    private sealed class Node
    {
        public uint Id;
        public HIRCType Type;
        public uint Parent;
        public float Volume, Pitch;
        public float VolumeMin, VolumeMax, PitchMin, PitchMax;
        public uint Attenuation;
        // Sounds only.
        public uint Source;
        public bool IsCodec;
    }

    // Every bank, WEM, and stream of a set of packages, merged (HIRC and media ids are global).
    private sealed class Library
    {
        public readonly Dictionary<uint, WwiseBankParsed.HIRCObject> Objects = [];
        public readonly Dictionary<uint, Node> Nodes = [];
        public readonly Dictionary<uint, List<uint>> Children = [];
        public readonly Dictionary<uint, byte[]> Media = [];
        public readonly Dictionary<uint, (ExportEntry Export, WwiseStream Stream)> Streams = [];
        public readonly Dictionary<uint, (float Min, float Max)> Attenuations = [];
    }

    // A layer of the sound: its variants (one plays, at random) and their combined settings.
    private sealed class Layer
    {
        public readonly List<uint> Sources = [];
        public float Volume, Pitch, VolumeMin, VolumeMax, PitchMin, PitchMax;
        public uint Attenuation;
    }

    // Writes <outDir>/<name>.wav (layers and variants: <name>_<n>.wav) and returns what the game
    // plays: { "layers": [{ "file", "variants"?, "volume", "pitch"?, "pitch_random"?,
    // "volume_random"?, "min_radius"?, "max_radius"? }] }, volume linear, pitch a multiplier.
    public static JsonObject Export(string packagePath, string eventPath, string outDir, string name)
    {
        IMEPackage pcc = EntryScope.OpenShared(packagePath)
            ?? throw new FileNotFoundException($"{Path.GetFileName(packagePath)} is missing from the install.");
        ExportEntry wwiseEvent = pcc.Exports.FirstOrDefault(e => e.ClassName == "WwiseEvent" && e.InstancedFullPath == eventPath)
            ?? throw new InvalidDataException($"no WwiseEvent {eventPath} in {Path.GetFileName(packagePath)}");
        Library library = Load(packagePath);
        List<Layer> layers = Layers(library, EventId(wwiseEvent));
        if (layers.Count == 0)
            throw new InvalidDataException($"{eventPath} plays nothing this exporter can read");

        Directory.CreateDirectory(outDir);
        JsonArray layerJson = new JsonArray();
        int fileIndex = 0;
        foreach (Layer layer in layers)
        {
            JsonArray files = new JsonArray();
            foreach (uint source in layer.Sources)
            {
                byte[] wem = WemOf(library, source, packagePath);
                if (wem == null)
                {
                    Console.WriteLine($"  sound {name}: media {source} not found, skipped");
                    continue;
                }
                fileIndex++;
                string file = fileIndex == 1 ? $"{name}.wav" : $"{name}_{fileIndex}.wav";
                Decode(wem, Path.Combine(outDir, file));
                files.Add((JsonNode)file);
            }
            if (files.Count == 0)
                continue;
            JsonObject json = new JsonObject
            {
                ["file"] = files[0].GetValue<string>(),
                ["volume"] = MathF.Pow(10f, layer.Volume / 20f),
            };
            if (files.Count > 1)
                json["variants"] = files;
            if (layer.Pitch != 0f)
                json["pitch"] = Cents(layer.Pitch);
            if (layer.PitchMin != 0f || layer.PitchMax != 0f)
                json["pitch_random"] = new JsonArray(Cents(layer.PitchMin), Cents(layer.PitchMax));
            if (layer.VolumeMin != 0f || layer.VolumeMax != 0f)
                json["volume_random"] = new JsonArray(layer.VolumeMin, layer.VolumeMax);
            if (library.Attenuations.TryGetValue(layer.Attenuation, out (float Min, float Max) radius))
            {
                json["min_radius"] = radius.Min;
                json["max_radius"] = radius.Max;
            }
            Console.WriteLine($"  sound {name}: {string.Join(", ", files.Select(f => f.GetValue<string>()))}, "
                + $"{layer.Volume:0.#} dB, pitch {layer.Pitch:0} cents"
                + (json.ContainsKey("max_radius") ? $", radius {radius.Min:0.#}-{radius.Max:0.#} m" : ""));
            layerJson.Add(json);
        }
        if (layerJson.Count == 0)
            throw new InvalidDataException($"{eventPath}: none of its media was found");
        return new JsonObject { ["layers"] = layerJson };
    }

    // Interactive music (LE3's menu theme, Wwise_Main_Menu_Streaming.Play_mus_main_menu): the
    // event plays a MusicPlaylistContainer whose items loop one MusicSegment, whose one
    // MusicTrack plays a streamed source trimmed to the segment. Writes <outDir>/<name>.wav and
    // returns its music.json entry: { file, loop, loop_exit (s: the segment's last marker, its
    // exit cue, where the next pass starts), loop_end (s: the segment's end, where the tail of
    // the last pass stops), fade_in / fade_out (s: the playlist's segment-to-itself transition,
    // the new pass's fade in and the old one's fade out), volume (linear) }.
    //
    // LEX parses none of the music objects, so these read v134's layouts directly:
    //   MusicTrack: flags u8, sources u32 × (plugin u32, stream type u8, source u32, size u32,
    //     bits u8), playlist u32 × (track u32, source u32, event u32, play at f64, begin trim
    //     f64, end trim f64 (negative), source duration f64), ...
    //   MusicSegment: ... children u32 × id u32, grid period f64, grid offset f64, tempo f32,
    //     beats u8, beat value u8, meter flag u8, stingers u32 × 24 bytes, duration f64,
    //     markers u32 × (id u32, position f64, name length u32, name).
    //   MusicPlaylistContainer: ... transition rules (each: sources u32 × id, destinations u32 ×
    //     id, source rule (time s32 ms, curve u32, offset s32, sync u32, cue filter u32, play
    //     post-exit u8), destination rule (time s32 ms, ...)), ..., playlist items at the end,
    //     u32 × 30 bytes (segment u32, item u32, children u32, type s32, loop s16 (0 = forever),
    //     loop min s16, loop max s16, weight u32, avoid repeat u16, use weight u8, shuffle u8).
    public static JsonObject ExportMusic(string packagePath, string eventPath, string outDir, string name)
    {
        IMEPackage pcc = EntryScope.OpenShared(packagePath)
            ?? throw new FileNotFoundException($"{Path.GetFileName(packagePath)} is missing from the install.");
        // A WwiseStream path names one segment's music directly (LE2, whose events we can't read).
        if (pcc.Exports.FirstOrDefault(e => e.ClassName == "WwiseStream" && e.InstancedFullPath == eventPath) is { } streamExport)
            return ExportStreamMusic(packagePath, streamExport, outDir, name);
        ExportEntry wwiseEvent = pcc.Exports.FirstOrDefault(e => e.ClassName == "WwiseEvent" && e.InstancedFullPath == eventPath)
            ?? throw new InvalidDataException($"no WwiseEvent {eventPath} in {Path.GetFileName(packagePath)}");
        Library library = Load(packagePath);
        if (library.Objects.GetValueOrDefault(EventId(wwiseEvent)) is not WwiseBankParsed.Event wevent)
            throw new InvalidDataException($"{eventPath} is in no loaded bank");
        WwiseBankParsed.HIRCObject playlist = wevent.EventActions
            .Select(id => library.Objects.GetValueOrDefault(id) as WwiseBankParsed.EventAction)
            .Where(action => action != null && action.ActionType.ToString().StartsWith("Play"))
            .Select(action => library.Objects.GetValueOrDefault(action.ReferencedObjectID))
            .FirstOrDefault(o => o?.Type == HIRCType.MusicPlaylistContainer)
            ?? throw new InvalidDataException($"{eventPath} plays no music playlist");
        byte[] list = playlist.unparsed;

        // The playlist's items, read back from its end: the first leaf (a segment) and its loop.
        int count = 0, itemsAt = -1;
        for (int n = 1; n <= 64 && list.Length - 4 - n * 30 >= 0; n++)
        {
            if (BitConverter.ToUInt32(list, list.Length - 4 - n * 30) == n)
            {
                (count, itemsAt) = (n, list.Length - n * 30);
                break;
            }
        }
        if (itemsAt < 0)
            throw new InvalidDataException($"{eventPath}: the playlist's items weren't found");
        uint segmentId = 0;
        short loops = 1;
        for (int i = 0; i < count; i++)
        {
            int at = itemsAt + i * 30;
            if (BitConverter.ToInt32(list, at + 12) == -1)
            {
                segmentId = BitConverter.ToUInt32(list, at);
                loops = BitConverter.ToInt16(list, at + 16);
                break;
            }
        }
        Segment main = ReadSegment(library, segmentId, eventPath);

        // The segment-to-itself transition: the old pass's fade out, the new one's fade in, and
        // the transition segment played between them, if the rule has one (LE3's theme: a 17.6 s
        // bridge; source rule 21 bytes, destination rule 26, then the transition object: enabled
        // u8, and when set: segment u32, fade in (time s32 ms, curve u32, offset s32), fade out
        // (the same), play pre-entry u8, play post-exit u8).
        // Each fade's curve is Wwise's AkCurveInterpolation (CurveNames); a loopback recording
        // of LE3's menu (2026-11-29) matched the theme's Log3 fade-out as gain 1 - x³ and the
        // others as linear gain, each starting at the exit cue (the offsets didn't show).
        double fadeOutMs = 0.0, fadeInMs = 0.0;
        uint fadeOutCurve = CurveLinear, fadeInCurve = CurveLinear;
        JsonObject bridge = null;
        byte[] selfRule = [.. BitConverter.GetBytes(1u), .. BitConverter.GetBytes(segmentId), .. BitConverter.GetBytes(1u), .. BitConverter.GetBytes(segmentId)];
        int ruleAt = IndexOf(list, selfRule);
        Segment between = null;
        double bridgeInMs = 0.0, bridgeOutMs = 0.0;
        uint bridgeInCurve = CurveLinear, bridgeOutCurve = CurveLinear;
        if (ruleAt >= 0)
        {
            fadeOutMs = BitConverter.ToInt32(list, ruleAt + 16);
            fadeOutCurve = BitConverter.ToUInt32(list, ruleAt + 16 + 4);
            fadeInMs = BitConverter.ToInt32(list, ruleAt + 16 + 21);
            fadeInCurve = BitConverter.ToUInt32(list, ruleAt + 16 + 21 + 4);
            int transitionAt = ruleAt + 16 + 21 + 26;
            if (list[transitionAt] != 0)
            {
                between = ReadSegment(library, BitConverter.ToUInt32(list, transitionAt + 1), eventPath);
                bridgeInMs = BitConverter.ToInt32(list, transitionAt + 5);
                bridgeInCurve = BitConverter.ToUInt32(list, transitionAt + 9);
                bridgeOutMs = BitConverter.ToInt32(list, transitionAt + 17);
                bridgeOutCurve = BitConverter.ToUInt32(list, transitionAt + 21);
            }
        }

        // The container's volume (its node base's props).
        float volumeDb = 0f;
        int propsAt = 1 + 1 + 1 + 1 + 4 + 4 + 1;
        int props = list[propsAt];
        for (int i = 0; i < props; i++)
        {
            if (list[propsAt + 1 + i] == PropVolume)
                volumeDb = BitConverter.ToSingle(list, propsAt + 1 + props + i * 4);
        }

        Directory.CreateDirectory(outDir);
        string file = name + ".wav";
        main.Write(library, packagePath, Path.Combine(outDir, file), eventPath);
        Console.WriteLine($"{name}: {eventPath} -> {main}, loops {(loops == 0 ? "forever" : loops.ToString())}, "
            + $"fades in {fadeInMs / 1000.0:0.##} s / out {fadeOutMs / 1000.0:0.##} s, {volumeDb:0.#} dB");
        if (between != null)
        {
            // The bridge: played from the main segment's exit cue, the main one again from its own.
            string bridgeFile = name + "_bridge.wav";
            between.Write(library, packagePath, Path.Combine(outDir, bridgeFile), eventPath);
            Console.WriteLine($"{name}: bridge {between}, fades in {bridgeInMs / 1000.0:0.##} s / out {bridgeOutMs / 1000.0:0.##} s");
            bridge = new JsonObject
            {
                ["file"] = bridgeFile,
                ["loop_exit"] = Math.Round(between.ExitMs / 1000.0, 4),
                ["loop_end"] = Math.Round(between.EndMs / 1000.0, 4),
                ["fade_in"] = bridgeInMs / 1000.0,
                ["fade_in_curve"] = CurveName(bridgeInCurve),
                ["fade_out"] = bridgeOutMs / 1000.0,
                ["fade_out_curve"] = CurveName(bridgeOutCurve),
            };
        }
        JsonObject entry = new()
        {
            ["file"] = file,
            ["loop"] = loops == 0,
            ["loop_exit"] = Math.Round(main.ExitMs / 1000.0, 4),
            ["loop_end"] = Math.Round(main.EndMs / 1000.0, 4),
            ["fade_in"] = fadeInMs / 1000.0,
            ["fade_in_curve"] = CurveName(fadeInCurve),
            ["fade_out"] = fadeOutMs / 1000.0,
            ["fade_out_curve"] = CurveName(fadeOutCurve),
            ["volume"] = MathF.Pow(10f, volumeDb / 20f),
        };
        if (bridge != null)
            entry["bridge"] = bridge;
        return entry;
    }

    // One segment's music named by its WwiseStream: LE2's WwiseEvents carry no Id we can follow
    // into the bank, so the extractor's music (ME2's mus_mordin_acq_conv_1) is named by its stream
    // instead. The segment is the one whose track plays the stream; LE2's MusicTrack and
    // MusicSegment layouts read the same as v134's (ReadSegment; checked on Wwise_Mordin_Acq_Music).
    // Looped as a segment into itself with no fades: the next pass starts at the exit cue and the
    // old one plays its post-exit tail out, as that bank's playlist transition (any to any:
    // source time 0, sync to the exit cue, play post-exit; destination time 0) does. Writes
    // <outDir>/<name>.wav; returns its music.json entry, as ExportMusic's without a volume.
    private static JsonObject ExportStreamMusic(string packagePath, ExportEntry streamExport, string outDir, string name)
    {
        string streamPath = streamExport.InstancedFullPath;
        uint source = (uint)ObjectBinary.From<WwiseStream>(streamExport).Id;
        Library library = Load(packagePath);
        // The track whose sources name the stream, then the segment whose children name the track.
        WwiseBankParsed.HIRCObject track = library.Objects.Values.FirstOrDefault(o => o.Type == HIRCType.MusicTrack
            && o.unparsed is { Length: >= 14 } data && BitConverter.ToUInt32(data, 5 + 5) == source)
            ?? throw new InvalidDataException($"{streamPath}: no music track plays it");
        byte[] child = [.. BitConverter.GetBytes(1u), .. BitConverter.GetBytes(track.ID)];
        WwiseBankParsed.HIRCObject segment = library.Objects.Values.FirstOrDefault(o => o.Type == HIRCType.MusicSegment
            && IndexOf(o.unparsed, child) >= 0)
            ?? throw new InvalidDataException($"{streamPath}: no music segment holds its track");
        Segment main = ReadSegment(library, segment.ID, streamPath);

        Directory.CreateDirectory(outDir);
        string file = name + ".wav";
        main.Write(library, packagePath, Path.Combine(outDir, file), streamPath);
        Console.WriteLine($"{name}: {streamPath} -> {main}");
        return new JsonObject
        {
            ["file"] = file,
            ["loop"] = true,
            ["loop_exit"] = Math.Round(main.ExitMs / 1000.0, 4),
            ["loop_end"] = Math.Round(main.EndMs / 1000.0, 4),
            ["fade_in"] = 0.0,
            ["fade_in_curve"] = CurveName(CurveLinear),
            ["fade_out"] = 0.0,
            ["fade_out_curve"] = CurveName(CurveLinear),
        };
    }

    // Wwise's fade curves (AkCurveInterpolation), by id.
    private const uint CurveLinear = 4;
    private static readonly string[] CurveNames = ["log3", "sine", "log1", "inv_s", "linear", "s", "exp1", "sine_recip", "exp3", "constant"];

    private static string CurveName(uint curve) => curve < CurveNames.Length ? CurveNames[curve] : "linear";

    // One music segment: its track's streamed source and trims, its length and exit cue.
    private sealed class Segment
    {
        public uint Id;
        public uint Source;
        public double BeginTrimMs;
        public double EndTrimMs;
        public double SourceMs;
        public double DurationMs;
        public double ExitMs;

        // The segment's end in the file (the file starts at the source's beginning).
        public double EndMs => DurationMs + BeginTrimMs;

        public void Write(Library library, string packagePath, string path, string eventPath)
        {
            byte[] wem = WemOf(library, Source, packagePath)
                ?? throw new InvalidDataException($"{eventPath}: media {Source} wasn't found");
            Decode(wem, path);
        }

        public override string ToString() => $"segment {Id}, media {Source} ({SourceMs / 1000.0:0.##} s, trimmed "
            + $"{BeginTrimMs / 1000.0:0.##}/{EndTrimMs / 1000.0:0.##} s), exit cue {ExitMs / 1000.0:0.###} s, end {DurationMs / 1000.0:0.###} s";
    }

    private static Segment ReadSegment(Library library, uint segmentId, string eventPath)
    {
        if (library.Objects.GetValueOrDefault(segmentId) is not { Type: HIRCType.MusicSegment } segment)
            throw new InvalidDataException($"{eventPath}: segment {segmentId} isn't in a loaded bank");

        // The segment's track: the music track naming the segment as its parent.
        WwiseBankParsed.HIRCObject track = library.Objects.Values.FirstOrDefault(o => o.Type == HIRCType.MusicTrack
            && IndexOf(o.unparsed, BitConverter.GetBytes(segmentId)) >= 0)
            ?? throw new InvalidDataException($"{eventPath}: segment {segmentId} has no track");
        byte[] trackData = track.unparsed;
        int sources = (int)BitConverter.ToUInt32(trackData, 1);
        int itemAt = 5 + sources * 14 + 4;
        Segment result = new()
        {
            Id = segmentId,
            Source = BitConverter.ToUInt32(trackData, 5 + 5),
            BeginTrimMs = BitConverter.ToDouble(trackData, itemAt + 20),
            EndTrimMs = BitConverter.ToDouble(trackData, itemAt + 28),
            SourceMs = BitConverter.ToDouble(trackData, itemAt + 36),
        };

        // The segment's children (its track), then its meter, stingers, duration, and markers.
        byte[] segmentData = segment.unparsed;
        int childrenAt = IndexOf(segmentData, [.. BitConverter.GetBytes(1u), .. BitConverter.GetBytes(track.ID)]);
        if (childrenAt < 0)
            throw new InvalidDataException($"{eventPath}: segment {segmentId}'s children weren't found");
        int cursor = childrenAt + 8 + 8 + 8 + 4 + 1 + 1 + 1;
        cursor += 4 + (int)BitConverter.ToUInt32(segmentData, cursor) * 24;
        result.DurationMs = BitConverter.ToDouble(segmentData, cursor);
        cursor += 8;
        int markers = (int)BitConverter.ToUInt32(segmentData, cursor);
        cursor += 4;
        result.ExitMs = result.DurationMs;
        for (int i = 0; i < markers; i++)
        {
            result.ExitMs = BitConverter.ToDouble(segmentData, cursor + 4);
            cursor += 16 + (int)BitConverter.ToUInt32(segmentData, cursor + 12);
        }
        return result;
    }

    private static int IndexOf(byte[] data, byte[] pattern)
    {
        if (data == null)
            return -1;
        for (int i = 0; i + pattern.Length <= data.Length; i++)
        {
            if (data.AsSpan(i, pattern.Length).SequenceEqual(pattern))
                return i;
        }
        return -1;
    }

    // The `wwise <pcc> <filter>` inspection command: each matching event's tree, with each
    // sound's media and where it is.
    public static int Describe(string packagePath, string filter)
    {
        IMEPackage pcc = EntryScope.OpenShared(packagePath);
        Library library = Load(packagePath);
        // "#refs:<id>": every unparsed HIRC object whose bytes name that id (a segment's tracks).
        if (filter.StartsWith("#refs:") && uint.TryParse(filter[6..], out uint refId))
        {
            byte[] pattern = BitConverter.GetBytes(refId);
            foreach (WwiseBankParsed.HIRCObject o in library.Objects.Values.Where(o => o.ID != refId && IndexOf(o.unparsed, pattern) >= 0))
                PrintNode(library, o.ID, "", packagePath);
            return 0;
        }
        // "#<id>": one HIRC object by id (a music segment or track a playlist names).
        if (filter.StartsWith('#') && uint.TryParse(filter[1..], out uint objectId))
        {
            PrintNode(library, objectId, "", packagePath);
            return 0;
        }
        foreach (ExportEntry e in pcc.Exports.Where(e => e.ClassName == "WwiseEvent"
            && e.InstancedFullPath.Contains(filter, StringComparison.OrdinalIgnoreCase)))
        {
            uint id = EventId(e);
            Console.WriteLine($"{e.InstancedFullPath} (HIRC {id})");
            if (library.Objects.GetValueOrDefault(id) is not WwiseBankParsed.Event wevent)
            {
                Console.WriteLine("  not in any loaded bank");
                continue;
            }
            foreach (uint actionId in wevent.EventActions)
            {
                if (library.Objects.GetValueOrDefault(actionId) is WwiseBankParsed.EventAction action)
                {
                    Console.WriteLine($"  action {action.ActionType} -> {action.ReferencedObjectID}");
                    PrintNode(library, action.ReferencedObjectID, "    ", packagePath);
                }
            }
            foreach (Layer layer in Layers(library, id))
                Console.WriteLine($"  layer: {layer.Sources.Count} variant(s), {layer.Volume:0.#} dB, pitch {layer.Pitch:0} cents, "
                    + $"pitch random {layer.PitchMin:0}..{layer.PitchMax:0}, volume random {layer.VolumeMin:0.#}..{layer.VolumeMax:0.#}, "
                    + (library.Attenuations.TryGetValue(layer.Attenuation, out (float Min, float Max) r) ? $"radius {r.Min:0.#}-{r.Max:0.#} m" : "no attenuation"));
        }
        return 0;
    }

    private static void PrintNode(Library library, uint id, string indent, string packagePath)
    {
        if (!library.Nodes.TryGetValue(id, out Node node))
        {
            // Interactive music (segments, tracks, playlists) and the like: the type and raw bytes.
            if (library.Objects.GetValueOrDefault(id) is { } raw)
            {
                Console.WriteLine($"{indent}{raw.Type} {id}: not parsed");
                if (raw.unparsed != null)
                    Console.WriteLine($"{indent}  {BitConverter.ToString(raw.unparsed)}");
            }
            else
                Console.WriteLine($"{indent}{id}: not in any loaded bank");
            return;
        }
        string media = node.Type == HIRCType.SoundSXFSoundVoice
            ? !node.IsCodec ? " (source plugin, no media)"
                : library.Media.ContainsKey(node.Source) ? $" media {node.Source} (bank)"
                : library.Streams.ContainsKey(node.Source) ? $" media {node.Source} (stream)"
                : $" media {node.Source} NOT FOUND"
            : "";
        Console.WriteLine($"{indent}{node.Type} {id}: {node.Volume:0.#} dB, pitch {node.Pitch:0}{media}");
        foreach (uint child in library.Children.GetValueOrDefault(id, []))
            PrintNode(library, child, indent + "  ", packagePath);
    }

    // LE3 stores the event's id; LE2's WwiseEvents have none, since Wwise ids are the FNV-1 hash
    // of the lowercase event name (Play_MainMenuSelect), which is what LE2's banks key it by.
    private static uint EventId(ExportEntry wwiseEvent)
    {
        IntProperty id = wwiseEvent.GetProperties().GetProp<IntProperty>("Id");
        return id != null ? (uint)id.Value : WwiseNameHash(wwiseEvent.ObjectName.Instanced);
    }

    // Wwise's 32-bit FNV-1 hash of a name (lowercased): multiply, then xor each byte.
    private static uint WwiseNameHash(string name)
    {
        uint hash = 2166136261;
        foreach (byte b in System.Text.Encoding.ASCII.GetBytes(name.ToLowerInvariant()))
            hash = (hash * 16777619) ^ b;
        return hash;
    }

    // ---------------------------------------------------------------
    // The event's layers
    // ---------------------------------------------------------------

    private static List<Layer> Layers(Library library, uint eventId)
    {
        List<Layer> layers = new List<Layer>();
        if (library.Objects.GetValueOrDefault(eventId) is not WwiseBankParsed.Event wevent)
            return layers;
        foreach (uint actionId in wevent.EventActions)
        {
            if (library.Objects.GetValueOrDefault(actionId) is not WwiseBankParsed.EventAction action)
                continue;
            if (action.ActionType is not (WwiseBankParsed.EventActionType.Play or WwiseBankParsed.EventActionType.Play_LE))
                continue;
            if (!library.Nodes.TryGetValue(action.ReferencedObjectID, out Node target))
                continue;
            // What the target's parents add on top of everything below it.
            Layer above = new Layer();
            for (uint parent = target.Parent; library.Nodes.TryGetValue(parent, out Node p); parent = p.Parent)
                Add(above, p);
            foreach (Layer layer in Collect(library, target, 0))
            {
                layer.Volume += above.Volume;
                layer.Pitch += above.Pitch;
                layer.PitchMin += above.PitchMin;
                layer.PitchMax += above.PitchMax;
                layer.VolumeMin += above.VolumeMin;
                layer.VolumeMax += above.VolumeMax;
                if (layer.Attenuation == 0)
                    layer.Attenuation = above.Attenuation;
                layers.Add(layer);
            }
        }
        return layers;
    }

    // The layers a node plays, its own settings included.
    private static List<Layer> Collect(Library library, Node node, int depth)
    {
        List<Layer> result = new List<Layer>();
        if (depth > 16)
            return result;
        List<Node> children = library.Children.GetValueOrDefault(node.Id, [])
            .Select(c => library.Nodes.GetValueOrDefault(c)).Where(c => c != null).ToList();
        switch (node.Type)
        {
            case HIRCType.SoundSXFSoundVoice:
                if (node.IsCodec)
                {
                    Layer layer = new Layer();
                    layer.Sources.Add(node.Source);
                    result.Add(layer);
                }
                break;
            case HIRCType.BlendContainer:
                foreach (Node child in children)
                    result.AddRange(Collect(library, child, depth + 1));
                break;
            case HIRCType.SwitchContainer:
                if (children.Count > 0)
                    result.AddRange(Collect(library, children[0], depth + 1));
                break;
            default:
                // Random or sequence: the children are variants of one layer, with their settings
                // averaged (the game plays one layer's variants alike).
                Layer merged = new Layer();
                int count = 0;
                foreach (Node child in children)
                {
                    foreach (Layer sub in Collect(library, child, depth + 1))
                    {
                        merged.Sources.AddRange(sub.Sources);
                        merged.Volume += sub.Volume;
                        merged.Pitch += sub.Pitch;
                        merged.Attenuation = merged.Attenuation != 0 ? merged.Attenuation : sub.Attenuation;
                        count++;
                    }
                }
                if (count > 0)
                {
                    merged.Volume /= count;
                    merged.Pitch /= count;
                    result.Add(merged);
                }
                break;
        }
        foreach (Layer layer in result)
        {
            Layer own = new Layer();
            Add(own, node);
            layer.Volume += own.Volume;
            layer.Pitch += own.Pitch;
            layer.PitchMin += own.PitchMin;
            layer.PitchMax += own.PitchMax;
            layer.VolumeMin += own.VolumeMin;
            layer.VolumeMax += own.VolumeMax;
            // The nearest attenuation wins, as a child's overrides its parents'.
            if (layer.Attenuation == 0)
                layer.Attenuation = own.Attenuation;
        }
        return result;
    }

    private static void Add(Layer layer, Node node)
    {
        layer.Volume += node.Volume;
        layer.Pitch += node.Pitch;
        layer.PitchMin += node.PitchMin;
        layer.PitchMax += node.PitchMax;
        layer.VolumeMin += node.VolumeMin;
        layer.VolumeMax += node.VolumeMax;
        if (layer.Attenuation == 0)
            layer.Attenuation = node.Attenuation;
    }

    private static float Cents(float cents) => MathF.Pow(2f, cents / 1200f);

    // ---------------------------------------------------------------
    // Banks, media, and streams
    // ---------------------------------------------------------------

    private static Library Load(string packagePath)
    {
        Library library = new Library();
        string cooked = Path.GetDirectoryName(packagePath);
        List<string> paths = new List<string> { packagePath };
        paths.AddRange(SharedPackages.Select(p => Path.Combine(cooked, p)).Where(p => !p.Equals(packagePath, StringComparison.OrdinalIgnoreCase)));
        foreach (string path in paths)
        {
            IMEPackage pcc = EntryScope.OpenShared(path);
            if (pcc == null)
                continue;
            foreach (ExportEntry export in pcc.Exports)
            {
                if (export.ClassName == "WwiseBank")
                {
                    // LEX 6.5's parser reads past the end of an empty bank (6.4.1 skipped them),
                    // so check the raw bytes first.
                    if (ObjectBinary.From<WwiseBank>(export).BnkFile is not { Length: > 0 })
                        continue;
                    WwiseBankParsed bank = ObjectBinary.From<WwiseBankParsed>(export);
                    foreach (KeyValuePair<uint, byte[]> media in bank.EmbeddedFiles)
                        library.Media.TryAdd(media.Key, media.Value);
                    foreach (KeyValuePair<uint, WwiseBankParsed.HIRCObject> hirc in bank.HIRCObjects)
                        library.Objects.TryAdd(hirc.Key, hirc.Value);
                }
                else if (export.ClassName == "WwiseStream")
                {
                    WwiseStream stream = ObjectBinary.From<WwiseStream>(export);
                    library.Streams.TryAdd((uint)stream.Id, (export, stream));
                }
            }
        }
        foreach (WwiseBankParsed.HIRCObject hirc in library.Objects.Values)
        {
            if (hirc.Type == HIRCType.Attenuation)
            {
                if (ParseAttenuation(hirc.unparsed) is { } radius)
                    library.Attenuations[hirc.ID] = radius;
                continue;
            }
            Node node = ParseNode(hirc);
            if (node == null)
                continue;
            library.Nodes[node.Id] = node;
        }
        foreach (Node node in library.Nodes.Values)
        {
            if (node.Parent != 0 && library.Nodes.ContainsKey(node.Parent))
            {
                if (!library.Children.TryGetValue(node.Parent, out List<uint> list))
                    library.Children[node.Parent] = list = [];
                list.Add(node.Id);
            }
        }
        foreach (List<uint> list in library.Children.Values)
            list.Sort();
        return library;
    }

    private static Node ParseNode(WwiseBankParsed.HIRCObject hirc)
    {
        bool sound = hirc.Type == HIRCType.SoundSXFSoundVoice;
        if (!sound && hirc.Type is not (HIRCType.RandomOrSequenceContainer or HIRCType.BlendContainer
            or HIRCType.SwitchContainer or HIRCType.ActorMixer))
            return null;
        byte[] data = hirc.unparsed;
        if (data == null)
            return null;
        try
        {
            Node node = new Node { Id = hirc.ID, Type = hirc.Type };
            int at = 0;
            if (sound)
            {
                uint plugin = BitConverter.ToUInt32(data, 0);
                node.Source = BitConverter.ToUInt32(data, 5);
                node.IsCodec = (plugin & 0xF) == 1;
                at = 14;
                if ((plugin & 0xF) == 2)
                    at += 4 + (int)BitConverter.ToUInt32(data, at);
            }
            at++; // override parent FX
            int fxCount = data[at++];
            if (fxCount > 0)
                at += 1 + fxCount * 7;
            at++; // override attachment params
            at += 4; // output bus
            node.Parent = BitConverter.ToUInt32(data, at);
            at += 4;
            at++; // priority and other flags
            int props = data[at++];
            int values = at + props;
            for (int i = 0; i < props; i++)
            {
                uint id = data[at + i];
                if (id == PropVolume)
                    node.Volume = BitConverter.ToSingle(data, values + i * 4);
                else if (id == PropPitch)
                    node.Pitch = BitConverter.ToSingle(data, values + i * 4);
                else if (id == PropAttenuation)
                    node.Attenuation = BitConverter.ToUInt32(data, values + i * 4);
            }
            at = values + props * 4;
            int ranged = data[at++];
            int pairs = at + ranged;
            for (int i = 0; i < ranged; i++)
            {
                uint id = data[at + i];
                float min = BitConverter.ToSingle(data, pairs + i * 8);
                float max = BitConverter.ToSingle(data, pairs + i * 8 + 4);
                if (id == PropVolume)
                    (node.VolumeMin, node.VolumeMax) = (min, max);
                else if (id == PropPitch)
                    (node.PitchMin, node.PitchMax) = (min, max);
            }
            return node;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    // Full volume out to where the volume curve first drops, its last point the farthest; meters.
    private static (float Min, float Max)? ParseAttenuation(byte[] data)
    {
        try
        {
            int at = 0;
            bool cone = data[at++] != 0;
            if (cone)
                at += 5 * 4; // inside angle, outside angle, outside volume, LPF, HPF
            at += 7; // which curve does what
            int curves = data[at++];
            if (curves == 0)
                return null;
            at++; // scaling
            int points = BitConverter.ToUInt16(data, at);
            at += 2;
            if (points < 2)
                return null;
            float firstTo = BitConverter.ToSingle(data, at + 4);
            float min = 0f, max = 0f;
            for (int i = 0; i < points; i++)
            {
                float from = BitConverter.ToSingle(data, at + i * 12);
                float to = BitConverter.ToSingle(data, at + i * 12 + 4);
                if (to >= firstTo - 0.05f)
                    min = from;
                max = from;
            }
            if (max <= 0f || max > 1e6f)
                return null;
            return (min, max);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static byte[] WemOf(Library library, uint source, string packagePath)
    {
        if (library.Media.TryGetValue(source, out byte[] wem))
            return wem;
        if (!library.Streams.TryGetValue(source, out (ExportEntry Export, WwiseStream Stream) stream))
            return null;
        if (stream.Stream.IsPCCStored)
            return stream.Stream.EmbeddedData;
        string afc = Path.Combine(Path.GetDirectoryName(packagePath), stream.Stream.Filename + ".afc");
        if (!File.Exists(afc))
            return null;
        using FileStream file = File.OpenRead(afc);
        file.Seek(stream.Stream.DataOffset, SeekOrigin.Begin);
        byte[] data = new byte[stream.Stream.DataSize];
        file.ReadExactly(data);
        return data;
    }

    // One WwiseStream export's media, decoded to a .wav: for sounds reached without an event's
    // HIRC tree (LE2's conversation lines name their streams directly; CanonExport).
    public static void ExportStream(string packagePath, ExportEntry export, string wavPath)
    {
        WwiseStream stream = ObjectBinary.From<WwiseStream>(export);
        byte[] wem = stream.IsPCCStored ? stream.EmbeddedData : null;
        if (wem == null)
        {
            string afc = Path.Combine(Path.GetDirectoryName(packagePath), stream.Filename + ".afc");
            if (!File.Exists(afc))
                throw new FileNotFoundException($"{stream.Filename}.afc is missing from the install.");
            using FileStream file = File.OpenRead(afc);
            file.Seek(stream.DataOffset, SeekOrigin.Begin);
            wem = new byte[stream.DataSize];
            file.ReadExactly(wem);
        }
        Decode(wem, wavPath);
    }

    // ---------------------------------------------------------------
    // Decoding
    // ---------------------------------------------------------------

    // vgmstream-cli: VGMSTREAM_CLI if set, else vgmstream/ beside this tool (the build copies it
    // there; vgmstream.ps1 fetches the pinned release).
    private static string Decoder()
    {
        string env = Environment.GetEnvironmentVariable("VGMSTREAM_CLI");
        if (!string.IsNullOrEmpty(env) && File.Exists(env))
            return env;
        string beside = Path.Combine(AppContext.BaseDirectory, "vgmstream", "vgmstream-cli.exe");
        if (File.Exists(beside))
            return beside;
        throw new FileNotFoundException("vgmstream-cli.exe is missing (expected in the extractor's vgmstream folder).");
    }

    private static void Decode(byte[] wem, string wavPath)
    {
        string input = Path.Combine(Path.GetTempPath(), $"lexexport_{Guid.NewGuid():N}.wem");
        File.WriteAllBytes(input, wem);
        try
        {
            OutputFiles.Write(wavPath, temporary =>
            {
                ProcessStartInfo start = new ProcessStartInfo(Decoder())
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                start.ArgumentList.Add("-o");
                start.ArgumentList.Add(temporary);
                start.ArgumentList.Add(input);
                using Process process = Process.Start(start);
                string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
                process.WaitForExit();
                if (process.ExitCode != 0 || !File.Exists(temporary))
                    throw new InvalidDataException($"vgmstream-cli failed on {Path.GetFileName(wavPath)}: {output.Trim()}");
            });
        }
        finally
        {
            File.Delete(input);
        }
    }
}
