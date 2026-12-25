namespace OpenCodeNet.Util;

/// <summary>
/// XDG base directories and global application paths (upstream global-roots.ts, global.ts).
/// </summary>
public static class GlobalPaths
{
    public const string App = "opencode";

    public static string Home =>
        Environment.GetEnvironmentVariable("OPENCODE_TEST_HOME") ??
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>The XDG base directories that root opencode's global paths.</summary>
    public static XdgRoots Roots(string app = App)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME") ??
                   (home.Length > 0 ? System.IO.Path.Combine(home, ".local", "share") : Path.GetTempPath());
        var cache = Environment.GetEnvironmentVariable("XDG_CACHE_HOME") ??
                    (home.Length > 0 ? System.IO.Path.Combine(home, ".cache") : Path.GetTempPath());
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") ??
                     (home.Length > 0 ? System.IO.Path.Combine(home, ".config") : Path.GetTempPath());
        var state = Environment.GetEnvironmentVariable("XDG_STATE_HOME") ??
                    (home.Length > 0 ? System.IO.Path.Combine(home, ".local", "state") : Path.GetTempPath());
        return new XdgRoots(
            System.IO.Path.Combine(data, app),
            System.IO.Path.Combine(cache, app),
            System.IO.Path.Combine(config, app),
            System.IO.Path.Combine(state, app),
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), app));
    }

    public static GlobalPathSet Default()
    {
        var roots = Roots();
        return new GlobalPathSet(
            Home,
            roots.Data,
            roots.Cache,
            roots.Config,
            roots.State,
            roots.Tmp,
            System.IO.Path.Combine(roots.Cache, "bin"),
            System.IO.Path.Combine(roots.Data, "log"),
            System.IO.Path.Combine(roots.Data, "repos"));
    }

    /// <summary>Binds the file lock root to the global state directory and creates all global directories.</summary>
    public static GlobalPathSet Acquire(GlobalPathSet? input = null)
    {
        var paths = input ?? Default();
        var config = Environment.GetEnvironmentVariable("OPENCODE_CONFIG_DIR") ?? paths.Config;
        paths = paths with { Config = config };
        FileLock.SetGlobal(new FileLock.FlockGlobal(paths.State));
        foreach (var dir in new[]
                 {
                     paths.Data, paths.Config, paths.State, paths.Log,
                     paths.Bin, paths.Repos, paths.Tmp,
                 })
            Directory.CreateDirectory(dir);
        // Canonicalize tmp (realpath equivalent) for path comparisons.
        var canonicalTmp = Path.GetFullPath(paths.Tmp);
        return paths with { Tmp = input?.Tmp ?? canonicalTmp };
    }
}

public sealed record XdgRoots(string Data, string Cache, string Config, string State, string Tmp);

public sealed record GlobalPathSet(
    string Home,
    string Data,
    string Cache,
    string Config,
    string State,
    string Tmp,
    string Bin,
    string Log,
    string Repos);
