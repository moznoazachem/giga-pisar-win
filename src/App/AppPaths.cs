// Where the app keeps settings, models and logs.
//
// Normal install: settings in %APPDATA%\GigaPisar, everything else (models, log,
// last take) in %LOCALAPPDATA%\GigaPisar. Portable build: a "portable.flag" file
// next to GigaPisar.exe puts settings, models, log and the Brain into the app
// folder, so the whole thing can live on a USB stick or in any user folder.

namespace GigaPisar.App;

public static class AppPaths
{
    public const string PortableFlag = "portable.flag";

    /// <summary>The folder the executable runs from (no trailing slash).</summary>
    public static string BaseDir => TrimDir(AppContext.BaseDirectory);

    /// <summary>A "portable.flag" next to the executable turns on portable storage.</summary>
    public static bool IsPortable { get; } = File.Exists(Path.Combine(BaseDir, PortableFlag));

    public static string DefaultAppDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GigaPisar");
    public static string DefaultLocalDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GigaPisar");

    public static string AppDataDir => ResolveAppDataDir(BaseDir, IsPortable);
    public static string LocalDataDir => ResolveLocalDataDir(BaseDir, IsPortable);

    public static string SettingsPath => Path.Combine(AppDataDir, "settings.json");
    public static string LogPath => Path.Combine(LocalDataDir, "pisar.log");
    public static string LastTakePath => Path.Combine(LocalDataDir, "last.wav");

    /// <summary>Pure resolver (also used by tests): portable keeps settings beside the exe.</summary>
    public static string ResolveAppDataDir(string baseDir, bool portable) =>
        portable ? TrimDir(baseDir) : DefaultAppDataDir;

    /// <summary>Pure resolver (also used by tests): portable keeps models and logs beside the exe.</summary>
    public static string ResolveLocalDataDir(string baseDir, bool portable) =>
        portable ? TrimDir(baseDir) : DefaultLocalDataDir;

    public static string TrimDir(string path) =>
        path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
