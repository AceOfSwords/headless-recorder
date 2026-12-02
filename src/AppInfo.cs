using System.Reflection;

namespace Recorder;

/// <summary>
/// The product's one name, matching the repository: headless-recorder. It names the exe, its
/// config, its data folder (log, downloaded FFmpeg), the singleton mutex and the Run key.
///
/// It used to be plain "recorder", and an install from then has state under that name. Each
/// piece is moved over once, by the first run of the renamed exe, so an update keeps the
/// user's settings, their downloaded FFmpeg and "Start with Windows".
/// </summary>
internal static class AppInfo
{
    public const string Name = "headless-recorder";
    private const string LegacyName = "recorder";

    /// <summary>
    /// The release this exe was built as, like "0.2.0". The release workflow sets it from the
    /// git tag; a local build says "0.0.0-dev". The commit hash the SDK appends after a '+'
    /// is cut to seven characters, enough to find the commit.
    /// </summary>
    public static string Version { get; } = ReadVersion();

    private static string ReadVersion()
    {
        var v = typeof(AppInfo).Assembly
                    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                    ?.InformationalVersion ?? "unknown";
        int plus = v.IndexOf('+');
        return plus >= 0 && v.Length > plus + 8 ? v[..(plus + 8)] : v;
    }

    public static string DataDir => Path.Combine(LocalAppData, Name);
    public static string ConfigFileName => Name + ".yaml";
    public const string SingletonMutex = @"Local\" + Name + "-tray-singleton";
    /// <summary>Passed by Restart as administrator to the copy it starts.</summary>
    public const string RestartedArg = "--restarted";
    public const string LegacySingletonMutex = @"Local\" + LegacyName + "-tray-singleton";

    private static string LocalAppData =>
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>
    /// Moves the old data folder and the old config beside the exe to their new names, if the
    /// new ones do not exist yet. Runs before anything is logged, because the log lives in the
    /// folder being moved, so it returns what it did for the caller to log afterwards.
    /// Never throws: a failed move leaves the old state where it was and starts fresh.
    /// </summary>
    public static List<string> MigrateLegacyFiles(string cfgPath)
    {
        var done = new List<string>();

        var oldDir = Path.Combine(LocalAppData, LegacyName);
        try
        {
            if (Directory.Exists(oldDir) && !Directory.Exists(DataDir))
            {
                Directory.Move(oldDir, DataDir);
                var oldLog = Path.Combine(DataDir, LegacyName + ".log");
                if (File.Exists(oldLog)) File.Move(oldLog, Path.Combine(DataDir, Name + ".log"));
                done.Add($"moved {oldDir} to {DataDir}");
            }
        }
        catch (Exception ex) { done.Add($"could not move {oldDir}: {ex.Message.Split('\n')[0]}"); }

        // Only the default config beside the exe; a --config path is the caller's own.
        var oldCfg = Path.Combine(AppContext.BaseDirectory, LegacyName + ".yaml");
        try
        {
            if (string.Equals(Path.GetFullPath(cfgPath), Path.GetFullPath(Config.DefaultPath),
                              StringComparison.OrdinalIgnoreCase) &&
                !File.Exists(cfgPath) && File.Exists(oldCfg))
            {
                File.Move(oldCfg, cfgPath);
                done.Add($"renamed {oldCfg} to {Path.GetFileName(cfgPath)}");
            }
        }
        catch (Exception ex) { done.Add($"could not rename {oldCfg}: {ex.Message.Split('\n')[0]}"); }

        return done;
    }
}
