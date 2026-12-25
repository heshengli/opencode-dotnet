using System.Text.RegularExpressions;

namespace OpenCodeNet.Util;

/// <summary>
/// npm package spec parsing, cache key derivation and local package management
/// (upstream npm.ts, npm-config.ts).
/// </summary>
public static partial class NpmUtil
{
    public sealed class InstallFailedException : Exception
    {
        public IReadOnlyList<string>? Add { get; }
        public string Dir { get; }
        public string? Stderr { get; }

        public InstallFailedException(string dir, IReadOnlyList<string>? add, string? stderr, Exception? cause = null)
            : base(BuildMessage(dir, add, stderr, cause), cause)
        {
            Dir = dir;
            Add = add;
            Stderr = stderr;
        }

        private static string BuildMessage(string dir, IReadOnlyList<string>? add, string? stderr, Exception? cause)
        {
            var summary = $"Failed to install {(add is { Count: > 0 } ? string.Join(", ", add) : dir)}";
            var detail = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim() : "";
            if (detail.Length > 0) return $"{summary}: {cause?.Message}\n{detail}";
            return cause is not null ? $"{summary}: {cause.Message}" : summary;
        }
    }

    public sealed record PackageInfo(string Directory, string Name, string? Version = null, string? Revision = null);

    private static readonly HashSet<char> WindowsIllegal = ['<', '>', ':', '"', '|', '?', '*'];

    public static string Sanitize(string pkg)
    {
        if (!OperatingSystem.IsWindows()) return pkg;
        var sb = new System.Text.StringBuilder(pkg.Length);
        foreach (var c in pkg)
            sb.Append(WindowsIllegal.Contains(c) || c < 32 ? '_' : c);
        return sb.ToString();
    }

    private abstract record Target;
    private sealed record RegistryTarget(string Name, string Spec, bool Mutable, bool Follows) : Target;
    private sealed record GitTarget(string Slug, bool Mutable, bool Follows, string? Ref) : Target;

    /// <summary>Parses a supported npm package spec (registry name/version/range/tag, or Git URL).</summary>
    private static Target? Parse(string pkg)
    {
        var git = GitSpecPattern().Match(pkg);
        if (git.Success)
        {
            var committish = git.Groups[3].Success ? git.Groups[3].Value : null;
            var mutable = !IsCommit(committish);
            return new GitTarget(GitSlug(pkg), mutable, !string.IsNullOrEmpty(git.Groups[4].Value),
                mutable ? committish : null);
        }
        var registry = RegistrySpecPattern().Match(pkg);
        if (!registry.Success) return null;
        var scope = registry.Groups[1].Success ? registry.Groups[1].Value : "";
        var name = scope + registry.Groups[2].Value;
        var rawSpec = registry.Groups[3].Success ? registry.Groups[3].Value : "";
        // npm parses a bare name as the range `*`; only a written `@latest` or range follows.
        var isVersion = VersionPattern().IsMatch(rawSpec);
        var isRange = RangePattern().IsMatch(rawSpec);
        var isTag = !isVersion && !isRange && rawSpec.Length > 0;
        if (isTag && rawSpec != "latest" && !TagPattern().IsMatch(rawSpec)) return null;
        return new RegistryTarget(name,
            rawSpec.Length == 0 ? "latest" : rawSpec,
            !isVersion,
            rawSpec.Length > 0 && (isRange || (isTag && rawSpec == "latest")));
    }

    public static bool IsRegistryPackage(string pkg) => Parse(pkg) is RegistryTarget;
    public static bool IsInstallablePackage(string pkg) => Parse(pkg) is not null;

    /// <summary>What `pkg` installs: a registry package name, a local absolute path, or npm's Git/URL saveSpec.</summary>
    public static string? Installs(string pkg)
    {
        var target = Parse(pkg);
        if (target is RegistryTarget registry) return registry.Name;
        if (target is GitTarget) return pkg;
        if (LocalPathPattern().IsMatch(pkg)) return Path.GetFullPath(pkg);
        return null;
    }

    public static string CacheKey(string pkg)
    {
        var target = Parse(pkg);
        if (target is GitTarget git)
            return $"git-{git.Slug}-{Hash.Sha256(pkg)[..12]}";
        if (target is RegistryTarget registry)
            return Sanitize($"{registry.Name}@{registry.Spec}");
        return Sanitize(pkg);
    }

    /// <summary>Whether newer versions should install automatically for this spec (upstream npm.ts follows).</summary>
    public static bool Follows(string pkg) => Parse(pkg) switch
    {
        RegistryTarget r => r.Follows,
        GitTarget g => g.Follows,
        _ => false,
    };

    public static string GitSlug(string pkg)
    {
        var target = pkg.Split('#')[0];
        try { target = Uri.UnescapeDataString(target); }
        catch (UriFormatException) { }
        return target.Replace(".git", "", StringComparison.OrdinalIgnoreCase)
            .Split(['/', '\\', ':']).LastOrDefault() is { } last
            ? NonSlugChars().Replace(last, "-").Trim('-') is { Length: > 0 } slug ? slug : "repository"
            : "repository";
    }

    private static bool IsCommit(string? value) =>
        value is not null && Hex40().IsMatch(value);

    [GeneratedRegex(@"^(?:git(?:\+[a-z]+)?://|github:|gitlab:|bitbucket:|git@)(.+?)(?:#(.+))?$", RegexOptions.IgnoreCase)]
    private static partial Regex GitSpecPattern();

    [GeneratedRegex(@"^(@[a-z0-9._-]+/)?([a-z0-9._-]+)(?:@(.+))?$", RegexOptions.IgnoreCase)]
    private static partial Regex RegistrySpecPattern();

    [GeneratedRegex(@"^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?$")]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^(?:[\^~><=]|(\d+\.x)|(\*)|(\d+\.\d+\.x))")]
    private static partial Regex RangePattern();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]*$", RegexOptions.IgnoreCase)]
    private static partial Regex TagPattern();

    [GeneratedRegex(@"^(?:\.|/|[a-z]:[\\/]|~\\)", RegexOptions.IgnoreCase)]
    private static partial Regex LocalPathPattern();

    [GeneratedRegex(@"[^a-zA-Z0-9._-]+")]
    private static partial Regex NonSlugChars();

    [GeneratedRegex(@"^[0-9a-f]{40}$", RegexOptions.IgnoreCase)]
    private static partial Regex Hex40();

    /// <summary>Registry base URL from npm config / <c>NPM_CONFIG_REGISTRY</c> (upstream npm-config.ts registry).</summary>
    public static string Registry(string? dir = null)
    {
        var registry = Environment.GetEnvironmentVariable("NPM_CONFIG_REGISTRY");
        if (string.IsNullOrEmpty(registry) && dir is not null)
        {
            var npmrc = Path.Combine(dir, ".npmrc");
            if (File.Exists(npmrc))
                foreach (var line in File.ReadAllLines(npmrc))
                    if (line.Trim() is { } trimmed && trimmed.StartsWith("registry=", StringComparison.Ordinal))
                        registry = trimmed["registry=".Length..].Trim();
        }
        if (string.IsNullOrEmpty(registry)) registry = "https://registry.npmjs.org";
        return registry!.TrimEnd('/');
    }

    /// <summary>
    /// Installs or resolves a package into a local directory using the `npm` CLI (held under a cross-process lock).
    /// </summary>
    public static async Task<PackageInfo> AddAsync(string pkg, string directory, CancellationToken cancellationToken = default)
    {
        if (!IsInstallablePackage(pkg))
            throw new InstallFailedException(directory, [pkg], $"Unsupported package spec: {pkg}");
        Directory.CreateDirectory(directory);
        var key = CacheKey(pkg);
        await FileLock.WithLockAsync(key, (Func<Task>)(async () =>
        {
            var (code, stdout, stderr) = await RunNpmAsync(directory, cancellationToken, "install", "--no-audit",
                "--no-fund", "--save-exact", pkg);
            if (code != 0)
                throw new InstallFailedException(directory, [pkg], stderr, new Exception(stdout));
        }), new FileLock.Options { Dir = Path.Combine(directory, ".locks") });

        var manifest = Path.Combine(directory, "package.json");
        var name = Installs(pkg) ?? pkg;
        string? version = null;
        if (File.Exists(manifest))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(manifest, cancellationToken));
                if (doc.RootElement.TryGetProperty("version", out var v)) version = v.GetString();
                if (doc.RootElement.TryGetProperty("name", out var n) && n.ValueKind == System.Text.Json.JsonValueKind.String)
                    name = n.GetString() ?? name;
            }
            catch (System.Text.Json.JsonException) { }
        }
        return new PackageInfo(directory, name, version);
    }

    private static async Task<(int Code, string Stdout, string Stderr)> RunNpmAsync(
        string dir, CancellationToken ct, params string[] args)
    {
        try
        {
            var result = await AppProcess.RunAsync("npm", args, new AppProcess.RunOptions
            {
                WorkingDirectory = dir,
                CancellationToken = ct,
                Timeout = TimeSpan.FromMinutes(5),
            });
            return (result.ExitCode, result.StdoutText, result.StderrText);
        }
        catch (AppProcess.AppProcessException ex)
        {
            return (ex.ExitCode ?? -1, "", ex.Stderr ?? ex.Message);
        }
    }
}
