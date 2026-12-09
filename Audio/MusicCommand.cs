using System.Text.Json;
using System.Text.Json.Nodes;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Sound.ISACT;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.Classes;

namespace LexExport;

// Exports Mass Effect 1's area music by MusicID (the names its BioMusicVolumes carry, e.g.
// "Wards"), following the game's own chain:
//
//   Engine.pcc  BIOG_2DA_Music_X.Music_Music   MusicID -> default SoundCue, fade times
//   Music.pcc   SoundCue -> (SoundNodeLooping) -> SoundNodeWave "<bank>:<event>"
//   Engine.pcc  BioSoundNodeWaveStreamingData <bank>   the bank's ISACT index (ICB): the
//               event's sound track names its sample by buffer index
//   Content/Packages/ISACT/<bank>.isb          the sample itself, an Ogg Vorbis stream
//
// Writes <out>/<musicid>.ogg (lowercase) per ID, as-is (a sound queue: <musicid>_2.ogg and on too,
// listed as "queue"), and adds to <out>/music.json describing each
// (file, loop, fade_in, fade_out, volume: the cue's VolumeMultiplier, and silence_min/silence_max:
// the pause between plays, when the sound event has one; see Silence). An ID whose default cue is
// MUSIC_NONE gets an entry with only its fades and no file: its volumes silence the area music.
public static class MusicCommand
{
    public static int Run(string outDir, string[] musicIds)
    {
        string cooked = Path.GetDirectoryName(Program.ResolvePackage("ME1/Engine.pcc"))!;
        string isactDir = Path.Combine(Path.GetDirectoryName(cooked)!, "Content", "Packages", "ISACT");
        Directory.CreateDirectory(outDir);

        using IMEPackage engine = MEPackageHandler.OpenMEPackage(Path.Combine(cooked, "Engine.pcc"));
        using IMEPackage music = MEPackageHandler.OpenMEPackage(Path.Combine(cooked, "Music.pcc"));
        ExportEntry tableExport = engine.Exports.FirstOrDefault(e => e.InstancedFullPath == "BIOG_2DA_Music_X.Music_Music");
        if (tableExport == null)
        {
            Console.Error.WriteLine("No music table (BIOG_2DA_Music_X.Music_Music) in Engine.pcc.");
            return 1;
        }
        Bio2DA table = new Bio2DA(tableExport);

        JsonObject tracks = new JsonObject();
        int failures = 0;
        foreach (string id in musicIds)
        {
            try
            {
                tracks[id.ToLowerInvariant()] = Export(id, table, engine, music, isactDir, outDir);
            }
            catch (InvalidDataException ex)
            {
                Console.Error.WriteLine($"{id}: {ex.Message}");
                failures++;
            }
        }
        Merge(outDir, tracks);
        return failures == 0 ? 0 : 1;
    }

    // LE2/LE3 interactive music (Wwise): each "<id>=<WwiseEvent path>@<package>" as <id>.wav,
    // through WwiseExport.ExportMusic, into the same music.json (LE3's menu theme, me3_title).
    public static int RunWwise(string outDir, string[] specs)
    {
        JsonObject tracks = new JsonObject();
        int failures = 0;
        foreach (string spec in specs)
        {
            string[] parts = spec.Split('=', 2);
            string[] source = parts.Length == 2 ? parts[1].Split('@', 2) : [];
            if (source.Length != 2)
            {
                Console.Error.WriteLine($"{spec}: expected <id>=<WwiseEvent or WwiseStream path>@<package>");
                failures++;
                continue;
            }
            try
            {
                tracks[parts[0].ToLowerInvariant()] = WwiseExport.ExportMusic(Program.ResolvePackage(source[1]), source[0], outDir, parts[0].ToLowerInvariant());
            }
            catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException)
            {
                Console.Error.WriteLine($"{parts[0]}: {ex.Message}");
                failures++;
            }
        }
        Merge(outDir, tracks);
        return failures == 0 ? 0 : 1;
    }

    // Merged into the folder's existing music.json, so levels can be exported one at a time.
    private static void Merge(string outDir, JsonObject tracks)
    {
        Directory.CreateDirectory(outDir);
        OutputFiles.Update(Path.Combine(outDir, "music.json"), existing =>
        {
            JsonObject manifest = existing != null ? JsonNode.Parse(existing) as JsonObject ?? new JsonObject() : new JsonObject();
            foreach ((string id, JsonNode track) in tracks.ToList())
            {
                tracks.Remove(id);
                manifest[id] = track;
            }
            return manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        });
    }

    private static JsonObject Export(string id, Bio2DA table, IMEPackage engine, IMEPackage music, string isactDir, string outDir)
    {
        if (!table.TryGetRowIndexByName(id, out int row))
            throw new InvalidDataException("not in the music table");
        string Cell(string column) => table[row, column]?.DisplayableValue ?? "";
        float Number(string column) => float.TryParse(Cell(column), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out float v) ? v : 0f;

        // "music.mus_wards_5": the cue, by name, in Music.pcc.
        string cueName = Cell("SoundCue");
        if (cueName is "" or "MUSIC_NONE")
        {
            // A volume that silences the area music (Flux, Chora's Den: their clubs play their
            // own as AmbientSounds). No file, but its fades still say how the music leaves.
            Console.WriteLine($"{id}: no music (MUSIC_NONE), fades {Number("FadeInTime")}/{Number("FadeOutTime")} s");
            return new JsonObject { ["fade_in"] = Number("FadeInTime"), ["fade_out"] = Number("FadeOutTime") };
        }
        cueName = cueName[(cueName.LastIndexOf('.') + 1)..];
        ExportEntry cue = music.Exports.FirstOrDefault(e => e.ClassName == "SoundCue" && e.ObjectName.Instanced.Equals(cueName, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException($"no SoundCue {cueName} in Music.pcc");
        float volume = cue.GetProperties().GetProp<FloatProperty>("VolumeMultiplier")?.Value ?? 1f;

        // Down the cue's node tree to its wave, noting a looping node on the way.
        bool loop = false;
        ExportEntry node = music.GetUExport(cue.GetProperties().GetProp<ObjectProperty>("FirstNode")?.Value ?? 0);
        while (node != null && node.ClassName != "SoundNodeWave")
        {
            loop |= node.ClassName == "SoundNodeLooping";
            int child = node.GetProperties().GetProp<ArrayProperty<ObjectProperty>>("ChildNodes")?.FirstOrDefault()?.Value ?? 0;
            node = music.TryGetUExport(child, out ExportEntry next) ? next : null;
        }
        if (node == null)
            throw new InvalidDataException($"{cueName} has no SoundNodeWave");

        // "music_bank:mus_wards_5": the ISACT bank and the sound event in it.
        string[] parts = node.ObjectName.Instanced.Split(':');
        if (parts.Length != 2)
            throw new InvalidDataException($"wave {node.ObjectName.Instanced} isn't a streamed ISACT sound");
        string bankName = parts[0], eventName = parts[1];
        float duration = node.GetProperties().GetProp<FloatProperty>("Duration")?.Value ?? 0f;

        ExportEntry streaming = engine.Exports.FirstOrDefault(e => e.ClassName == "BioSoundNodeWaveStreamingData"
            && e.ObjectName.Instanced.Equals(bankName, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException($"no streaming data for bank {bankName}");
        ISACTBankPair pair = ObjectBinary.From<BioSoundNodeWaveStreamingData>(streaming).BankPair;
        BankChunk soundEvent = EventChunk(pair, eventName);
        List<string> sampleTitles = SampleTitles(pair, soundEvent, eventName);
        (float silenceMin, float silenceMax) = Silence(soundEvent);

        // The samples' data, from the bank file: <id>.ogg, then <id>_2.ogg, ... for a queue's.
        string isbPath = Path.Combine(isactDir, bankName + ".isb");
        if (!File.Exists(isbPath))
            throw new InvalidDataException($"no bank file {isbPath}");
        JsonArray files = new JsonArray();
        using (FileStream stream = File.OpenRead(isbPath))
        {
            ISACTBank bank = new ISACTBank(stream);
            List<BankChunk> chunks = bank.GetAllBankChunks().ToList();
            foreach (string sampleTitle in sampleTitles)
            {
                BankChunk sample = chunks.FirstOrDefault(c => c.SubChunks != null
                    && c.SubChunks.OfType<TitleBankChunk>().Any(t => t.Value.Equals(sampleTitle, StringComparison.OrdinalIgnoreCase))
                    && c.SubChunks.Any(s => s is DataBankChunk))
                    ?? throw new InvalidDataException($"no sample {sampleTitle} in {bankName}.isb");
                CompressionInfoBankChunk.ISACTCompressionFormat? format = sample.SubChunks.OfType<CompressionInfoBankChunk>().FirstOrDefault()?.CurrentFormat;
                if (format != CompressionInfoBankChunk.ISACTCompressionFormat.OGGVORBIS)
                    throw new InvalidDataException($"sample {sampleTitle} is {format}, not Ogg Vorbis");
                byte[] data = sample.SubChunks.First(s => s is DataBankChunk).RawData;
                int sampleMs = sample.SubChunks.OfType<SampleInfoBankChunk>().FirstOrDefault()?.TimeLength ?? 0;
                string file = files.Count == 0 ? id.ToLowerInvariant() + ".ogg" : $"{id.ToLowerInvariant()}_{files.Count + 1}.ogg";
                OutputFiles.WriteAllBytes(Path.Combine(outDir, file), data);
                files.Add((JsonNode)file);
                Console.WriteLine($"{id}: {cueName} -> {bankName}:{eventName} -> {sampleTitle} ({sampleMs / 1000f:0.#} s), {data.Length / 1024} KB");
            }
        }

        Console.WriteLine($"{id}: wave says {duration:0.#} s, loop {loop}, fades {Number("FadeInTime")}/{Number("FadeOutTime")} s, "
            + $"volume {volume}, silence {silenceMin:0.#}-{silenceMax:0.#} s");
        JsonObject track = new JsonObject
        {
            ["file"] = files[0].GetValue<string>(),
            ["loop"] = loop,
            ["fade_in"] = Number("FadeInTime"),
            ["fade_out"] = Number("FadeOutTime"),
            ["volume"] = volume,
        };
        // A queue's samples play one after another, back to back (Vigil: two 88 s loops that
        // together last the wave's 175.9 s).
        if (files.Count > 1)
            track["queue"] = files;
        if (silenceMax > 0f)
        {
            track["silence_min"] = silenceMin;
            track["silence_max"] = silenceMax;
        }
        return track;
    }

    // The sound event's chunk in the bank's index (the ICB half of the streaming data).
    internal static BankChunk SoundEvent(ISACTBankPair pair, string eventName) =>
        pair.ICBBank?.GetAllBankChunks().FirstOrDefault(c => c.SubChunks != null
            && c.SubChunks.OfType<TitleBankChunk>().Any(t => t.Value.Equals(eventName, StringComparison.OrdinalIgnoreCase))
            && c.SubChunks.Any(s => s is SoundEventSoundTracksFour))
        ?? throw new InvalidDataException($"no sound event {eventName} in the bank index");

    // A music cue's chunk in the bank's index: a sound event (tracks) or a sound queue (Vigil's
    // mus_los_vigil, which has a "qcnt" list of samples instead of tracks).
    private static BankChunk EventChunk(ISACTBankPair pair, string eventName) =>
        pair.ICBBank?.GetAllBankChunks().FirstOrDefault(c => c.SubChunks != null
            && c.SubChunks.OfType<TitleBankChunk>().Any(t => t.Value.Equals(eventName, StringComparison.OrdinalIgnoreCase))
            && c.SubChunks.Any(s => s is SoundEventSoundTracksFour || s.ChunkName == "qcnt"))
        ?? throw new InvalidDataException($"no sound event or queue {eventName} in the bank index");

    // The samples a cue plays, in order: a sound event's first track's, or each sample a queue
    // lists. A queue's "qcnt" is 8-byte entries, "samp" + the sample's index (u16) + a flag (u16);
    // an index with no sample in the bank is skipped (mus_los_vigil lists 162, 34, and 148, and
    // music_bank has no sample 34: 162 and 148 together last its wave's 175.9 s).
    private static List<string> SampleTitles(ISACTBankPair pair, BankChunk chunk, string eventName)
    {
        if (chunk.SubChunks.Any(s => s is SoundEventSoundTracksFour))
            return [SampleTitle(pair, chunk, eventName)];
        byte[] queue = chunk.SubChunks.First(s => s.ChunkName == "qcnt").RawData ?? [];
        List<string> titles = [];
        for (int at = 0; at + 8 <= queue.Length; at += 8)
        {
            if (System.Text.Encoding.ASCII.GetString(queue, at, 4) != "samp")
                throw new InvalidDataException($"queue {eventName} lists something other than samples");
            int index = BitConverter.ToUInt16(queue, at + 4);
            BankChunk sample = pair.ISBBank?.GetAllBankChunks().FirstOrDefault(c => c.SubChunks != null
                && c.SubChunks.OfType<IntBankChunk>().Any(i => i.ChunkName == "indx" && i.Value == index)
                && c.SubChunks.Any(s => s is SampleOffsetBankChunk));
            if (sample == null)
            {
                Console.WriteLine($"  {eventName}: queue entry {index} has no sample, skipped");
                continue;
            }
            titles.Add(sample.SubChunks.OfType<TitleBankChunk>().First().Value);
        }
        if (titles.Count == 0)
            throw new InvalidDataException($"queue {eventName} has no samples");
        return titles;
    }

    // The pause, in seconds, ISACT plays between a looping event's plays: (0, 0) when it has none.
    // LEX doesn't parse the event's 20-byte "silt" chunk; read across all of ME1's music events it
    // is five ints: the silence's slot in the event's playlist (always track count + 1, so it comes
    // after the tracks in USE_EVS_ORDER), its chance (100 / slots), the minimum and maximum length
    // in ms, and an enabled flag. The samples carry no loop points, and their fades are baked in,
    // so this pause is the whole of how ME1 loops its area music (the Wards: 102 s, then 15-30 s).
    private static (float Min, float Max) Silence(BankChunk soundEvent)
    {
        byte[] raw = soundEvent.SubChunks.FirstOrDefault(c => c.ChunkName == "silt")?.RawData;
        if (raw == null || raw.Length < 20 || BitConverter.ToInt32(raw, 16) == 0)
            return (0f, 0f);
        return (BitConverter.ToInt32(raw, 8) / 1000f, BitConverter.ToInt32(raw, 12) / 1000f);
    }

    // The sample a bank's sound event plays: its sound track's buffer index (low 16 bits) is a
    // sample's resource index in the bank's own index (the ISB half of the streaming data).
    internal static string SampleTitle(ISACTBankPair pair, BankChunk soundEvent, string eventName)
    {
        List<ISACTSoundTrack> tracks = soundEvent.SubChunks.OfType<SoundEventSoundTracksFour>().First().SoundTracks;
        if (tracks.Count == 0)
            throw new InvalidDataException($"sound event {eventName} has no tracks");
        // The high half flags a streamed sample (0x1003B is sample 59).
        uint buffer = tracks[0].BufferIndex & 0xFFFF;

        BankChunk sample = pair.ISBBank?.GetAllBankChunks().FirstOrDefault(c => c.SubChunks != null
            && c.SubChunks.OfType<IntBankChunk>().Any(i => i.ChunkName == "indx" && i.Value == buffer)
            && c.SubChunks.Any(s => s is SampleOffsetBankChunk))
            ?? throw new InvalidDataException($"no sample with index {buffer} for {eventName}");
        return sample.SubChunks.OfType<TitleBankChunk>().First().Value;
    }
}
