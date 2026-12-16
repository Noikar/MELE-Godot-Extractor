using System.Runtime.InteropServices;
using System.Text;

namespace LexExport;

// Running under Wine or Proton (a Steam Deck, Linux): what differs from Windows.
public static class Wine
{
    // Wine's ntdll exports wine_get_version; Windows' never does.
    public static readonly bool IsRunning = Detect();

    private static bool Detect()
    {
        try
        {
            return NativeLibrary.TryLoad("ntdll.dll", out IntPtr ntdll) && NativeLibrary.TryGetExport(ntdll, "wine_get_version", out _);
        }
        catch (Exception)
        {
            return false;
        }
    }

    // A Linux path as Wine sees it: the whole Linux file system is drive Z:.
    public static string WindowsPath(string unixPath) =>
        "Z:" + unixPath.Replace('/', '\\');

    // The shader analysis reads D3DDisassemble's text, laid out as Microsoft's compiler writes it.
    // Wine's built-in d3dcompiler_47 disassembles another way, so load the Microsoft copy shipped
    // beside us by its full path before anything asks for the DLL by name; later loads by name get
    // this module. Says so when Wine handed back its own DLL anyway.
    public static void UseShippedShaderCompiler(string folder)
    {
        string shipped = Path.Combine(folder, "d3dcompiler_47.dll");
        if (!File.Exists(shipped))
        {
            Console.Error.WriteLine($"Wine: {shipped} is missing; shader translation will use Wine's own d3dcompiler_47.");
            return;
        }
        try
        {
            IntPtr module = NativeLibrary.Load(shipped);
            StringBuilder loaded = new StringBuilder(1024);
            GetModuleFileName(module, loaded, loaded.Capacity);
            if (!string.Equals(Path.GetFullPath(loaded.ToString()), Path.GetFullPath(shipped), StringComparison.OrdinalIgnoreCase))
                Console.Error.WriteLine($"Wine: loaded {loaded} instead of {shipped}; set WINEDLLOVERRIDES=d3dcompiler_47=n,b.");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Wine: couldn't load {shipped}: {ex.Message}");
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetModuleFileName(IntPtr module, StringBuilder fileName, int size);
}
