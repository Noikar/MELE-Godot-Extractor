using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace LexExport;

// Finds Legendary Edition installs: every Steam library (from libraryfolders.vdf), plus the
// EA app / Origin registry entry. Prints "FOUND <path>" per valid install, best guess first.
public static class LocateCommand
{
    private const string SteamFolder = "Mass Effect Legendary Edition";

    public static int Run()
    {
        List<string> found = Installs();
        foreach (string root in found)
            Console.WriteLine($"FOUND {root}");
        if (found.Count == 0)
            Console.WriteLine("NONE");
        return 0;
    }

    // Every valid install, best guess first.
    public static List<string> Installs()
    {
        List<string> found = new List<string>();
        void Consider(string root)
        {
            if (string.IsNullOrEmpty(root) || !IsInstall(root))
                return;
            // The registry's path ends in a separator and Steam's doesn't; one install, one line.
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (!found.Contains(full, StringComparer.OrdinalIgnoreCase))
                found.Add(full);
        }

        foreach (string library in SteamLibraries())
            Consider(Path.Combine(library, "steamapps", "common", SteamFolder));

        // EA app and Origin both write BioWare's key; check the 32-bit view too.
        foreach (string key in new[] { @"SOFTWARE\BioWare\Mass Effect Legendary Edition", @"SOFTWARE\WOW6432Node\BioWare\Mass Effect Legendary Edition" })
            Consider(Registry.LocalMachine.OpenSubKey(key)?.GetValue("Install Dir") as string);

        // Under Proton the registry above is the prefix's own, which knows nothing of the Linux
        // Steam that installed the game: read that Steam's libraries through drive Z: instead.
        if (Wine.IsRunning)
        {
            foreach (string library in LinuxSteamLibraries())
                Consider(Path.Combine(library, "steamapps", "common", SteamFolder));
        }

        return found;
    }

    // An install has the cooked packages of all three games where the manifest expects them.
    public static bool IsInstall(string root) =>
        new[] { "ME1", "ME2", "ME3" }.All(game => Directory.Exists(Path.Combine(root, "Game", game, "BioGame", "CookedPCConsole")));

    private static IEnumerable<string> SteamLibraries()
    {
        string steam = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam")?.GetValue("SteamPath") as string
            ?? Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam")?.GetValue("InstallPath") as string;
        if (steam == null)
            yield break;

        yield return steam;
        string vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
        if (!File.Exists(vdf))
            yield break;
        foreach (string library in VdfLibraries(vdf))
            yield return library;
    }

    // Each library is a "path" "<drive>:\\<folder>" pair; backslashes are escaped. A Linux
    // Steam writes Linux paths ("/run/media/deck/SD"), which Wine reaches through drive Z:.
    private static IEnumerable<string> VdfLibraries(string vdf)
    {
        foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
        {
            string library = m.Groups[1].Value.Replace(@"\\", @"\");
            yield return library.StartsWith('/') ? Wine.WindowsPath(library) : library;
        }
    }

    // A Linux Steam's libraries, seen from inside Wine. Proton names the Steam that launched us
    // (STEAM_COMPAT_CLIENT_INSTALL_PATH, set for non-Steam games added to Steam too); else the
    // usual Steam folders under every home. Its libraryfolders.vdf lists the rest, an SD card's
    // included; where it can't be read, an SD card's library root is tried directly (SteamOS
    // mounts cards at /run/media/<card>, or /run/media/<user>/<card> since SteamOS 3.5).
    private static IEnumerable<string> LinuxSteamLibraries()
    {
        List<string> steams = new List<string>();
        string launcher = Environment.GetEnvironmentVariable("STEAM_COMPAT_CLIENT_INSTALL_PATH");
        if (!string.IsNullOrEmpty(launcher))
            steams.Add(Wine.WindowsPath(launcher));
        foreach (string home in SafeDirectories(Wine.WindowsPath("/home")))
        {
            steams.Add(Path.Combine(home, ".local", "share", "Steam"));
            steams.Add(Path.Combine(home, ".steam", "steam"));
        }

        foreach (string steam in steams)
        {
            yield return steam;
            string vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdf))
                continue;
            foreach (string library in VdfLibraries(vdf))
                yield return library;
        }

        foreach (string mount in SafeDirectories(Wine.WindowsPath("/run/media")))
        {
            yield return mount;
            foreach (string card in SafeDirectories(mount))
                yield return card;
        }
    }

    // A folder's subfolders, or none when it's missing or can't be listed.
    private static string[] SafeDirectories(string folder)
    {
        try
        {
            return Directory.Exists(folder) ? Directory.GetDirectories(folder) : [];
        }
        catch (Exception)
        {
            return [];
        }
    }
}
