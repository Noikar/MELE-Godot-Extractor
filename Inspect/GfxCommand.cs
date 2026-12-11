using System.IO.Compression;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;

namespace LexExport;

// Writes each GFxMovieInfo (a Scaleform menu) whose path contains a filter to <out>/<path>.swf,
// unpacked: a compressed movie ("CFX" / "CWS": zlib after the 8-byte header) is inflated, so its
// ActionScript strings (sound tags such as "OptionsMove", text ids, function names) can be
// searched as plain bytes. Used to find which LE menus play which GUI sounds.
public static class GfxCommand
{
    public static int Run(string package, string filter, string outDir)
    {
        using IMEPackage pcc = MEPackageHandler.OpenMEPackage(Program.ResolvePackage(package));
        Directory.CreateDirectory(outDir);
        foreach (ExportEntry export in pcc.Exports.Where(e => e.ClassName == "GFxMovieInfo"
            && e.InstancedFullPath.Contains(filter, StringComparison.OrdinalIgnoreCase)))
        {
            byte[] raw = export.GetProperties().GetProp<ImmutableByteArrayProperty>("RawData")?.Bytes;
            if (raw == null || raw.Length < 8)
                continue;
            byte[] movie = Unpack(raw);
            string path = Path.Combine(outDir, export.InstancedFullPath + ".swf");
            File.WriteAllBytes(path, movie);
            Console.WriteLine($"{export.InstancedFullPath}: {raw.Length} bytes, {movie.Length} unpacked");
        }
        return 0;
    }

    private static byte[] Unpack(byte[] raw)
    {
        bool compressed = raw[0] == (byte)'C';
        if (!compressed)
            return raw;
        using MemoryStream output = new MemoryStream();
        output.Write(raw, 0, 8);
        using (ZLibStream inflater = new ZLibStream(new MemoryStream(raw, 8, raw.Length - 8), CompressionMode.Decompress))
            inflater.CopyTo(output);
        return output.ToArray();
    }
}
