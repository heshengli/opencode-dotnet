using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace OpenCodeNet.PluginBrowser;

/// <summary>Address classification values (upstream AddressClass union).</summary>
public static class AddressClass
{
    public const string Public = "public";
    public const string Loopback = "loopback";
    public const string Private = "private";
    public const string Metadata = "metadata";
    public const string Reserved = "reserved";
}

public sealed record ResolvedAddress(string Address, int Family);

public delegate Task<IReadOnlyList<ResolvedAddress>> Resolver(string host, CancellationToken ct = default);

public sealed record PolicyDecision(bool Allowed, string AddressClass, string? Reason);

public sealed class EgressDeniedError(string message) : Exception(message)
{
    public string Code => "POLICY_DENIED";
}

public sealed record TunnelTarget(string Host, int Port);

public sealed record PinStore(
    Dictionary<string, string> PublicPins,
    Dictionary<string, string> LocalPins,
    int MaxPublicPins = EgressPolicy.DefaultMaxPublicPins,
    int MaxLocalPins = EgressPolicy.DefaultMaxLocalPins);

public sealed record AttachmentPolicyOptions(
    Func<IReadOnlySet<int>>? ReservedLocalPorts = null,
    bool? AllowPrivateLan = null,
    PinStore? PinStore = null,
    string? HostsFilePath = null,
    Resolver? Resolve = null);

/// <summary>
/// Port of packages/plugin-browser/src/egress-policy.ts: SSRF / metadata / DNS rebinding protection
/// for browser attachment tunnels.
/// </summary>
public static partial class EgressPolicy
{
    public const int DefaultMaxPublicPins = 65_536;
    public const int DefaultMaxLocalPins = 4_096;
    private const int MaxHostsFileBytes = 1024 * 1024;

    public static readonly IReadOnlySet<int> BlockedManagementPorts = new HashSet<int>
    {
        22, 23, 25, 111, 135, 137, 138, 139, 445, 2375, 2376, 6443, 10250,
    };

    private static readonly HashSet<string> MetadataHosts = new(StringComparer.Ordinal)
    {
        "metadata", "metadata.google.internal", "metadata.goog", "instance-data",
        "instance-data.ec2.internal", "metadata.azure.internal", "metadata.packet.net",
        "metadata.platformequinix.com",
    };

    private static readonly ConcurrentDictionary<string, Task<IReadOnlySet<string>>> InFlightHostsLoads = new();
    private static readonly ConcurrentDictionary<string, HostsCacheEntry> HostsCache = new();

    public static PinStore CreatePinStore(int? maxPublicPins = null, int? maxLocalPins = null) =>
        new([], [], maxPublicPins ?? DefaultMaxPublicPins, maxLocalPins ?? DefaultMaxLocalPins);

    public static bool ReadAllowPrivateLanEnv(IReadOnlyDictionary<string, string?>? env = null)
    {
        var value = (env ?? Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(e => e.Key.ToString()!, e => e.Value?.ToString()))
            .TryGetValue("OPENCODE_BROWSER_ALLOW_PRIVATE_LAN", out var raw)
            ? raw?.Trim().ToLowerInvariant()
            : null;
        return value is "1" or "true" or "yes";
    }

    public static string DefaultHostsFilePath()
    {
        if (OperatingSystem.IsWindows())
        {
            var root = Environment.GetEnvironmentVariable("SystemRoot") ??
                       Environment.GetEnvironmentVariable("windir") ?? @"C:\Windows";
            return Path.Combine(root, "System32", "drivers", "etc", "hosts");
        }
        return "/etc/hosts";
    }

    public static AttachmentPolicy MakePolicy(AttachmentPolicyOptions? options = null)
    {
        var granted = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        var allowPrivateLan = options?.AllowPrivateLan ?? ReadAllowPrivateLanEnv();
        var reservedLocalPorts = options?.ReservedLocalPorts ?? (() => new HashSet<int>());
        var pinStore = options?.PinStore ?? CreatePinStore();
        var hostsFilePath = options?.HostsFilePath ?? DefaultHostsFilePath();
        var resolve = options?.Resolve ?? DefaultResolve;

        bool IsReservedPort(int port) => BlockedManagementPorts.Contains(port) || reservedLocalPorts().Contains(port);
        bool IsGranted(string host, int port) =>
            granted.TryGetValue(NormalizeHost(host), out var ports) && ports.Contains(port);
        string? LookupPin(string normalized) =>
            pinStore.PublicPins.TryGetValue(normalized, out var pub) ? pub :
            pinStore.LocalPins.TryGetValue(normalized, out var loc) ? loc : null;

        PolicyDecision EvaluateAddressInternal(string host, int port, string address, IReadOnlySet<string>? hostsLoopback = null)
        {
            var normalized = NormalizeHost(host);
            if (string.IsNullOrEmpty(normalized) || IsMetadataHost(normalized))
                return new PolicyDecision(false, AddressClass.Metadata, "Target blocked by egress policy: metadata target.");
            var cls = ClassifyIp(address);
            if (cls == AddressClass.Metadata || cls == AddressClass.Reserved)
                return new PolicyDecision(false, cls, "Target blocked by egress policy: reserved target address.");

            // RFC 6761: .localhost may ONLY resolve to direct loopback addresses.
            if (IsReservedLocalhostDomain(normalized) && !IsDirectLoopbackAddress(address))
                return new PolicyDecision(false, cls, "Target blocked by egress policy: .localhost must resolve to loopback.");

            if (cls == AddressClass.Loopback)
            {
                if (IsReservedPort(port))
                    return new PolicyDecision(false, cls, "Target blocked by egress policy: protected local port.");
                var hostsAuthorized = IsDirectLoopbackAddress(address) && (hostsLoopback?.Contains(normalized) ?? false);
                if (IsLoopbackHostName(normalized) || IsGranted(normalized, port) || hostsAuthorized)
                    return new PolicyDecision(true, cls, null);
                return new PolicyDecision(false, cls, "Target blocked by egress policy: loopback target is not authorized.");
            }
            if (cls == AddressClass.Private)
            {
                if (IsReservedPort(port))
                    return new PolicyDecision(false, cls, "Target blocked by egress policy: protected private port.");
                if (allowPrivateLan || IsGranted(normalized, port))
                    return new PolicyDecision(true, cls, null);
                return new PolicyDecision(false, cls, "Target blocked by egress policy: private network target is not authorized.");
            }
            return new PolicyDecision(true, AddressClass.Public, null);
        }

        return new AttachmentPolicy(
            grant: (host, port, extraPorts) =>
            {
                var normalized = NormalizeHost(host);
                if (string.IsNullOrEmpty(normalized) || IsMetadataHost(normalized))
                    throw new EgressDeniedError($"Cannot grant reserved metadata host: {host}");
                var literal = ParseIpLiteral(normalized);
                if (literal is not null)
                {
                    var cls = ClassifyIp(literal.Address);
                    if (cls == AddressClass.Metadata || cls == AddressClass.Reserved)
                        throw new EgressDeniedError($"Cannot grant reserved address: {host}");
                }
                var ports = new[] { port }.Concat(extraPorts).ToArray();
                foreach (var candidate in ports)
                {
                    if (candidate < 1 || candidate > 65_535)
                        throw new EgressDeniedError($"Invalid port in grant: {candidate}");
                    if (IsReservedPort(candidate))
                        throw new EgressDeniedError($"Cannot grant protected management port {candidate}.");
                }
                if (!granted.TryGetValue(normalized, out var existing))
                    granted[normalized] = existing = [];
                foreach (var candidate in ports) existing.Add(candidate);
            },
            evaluateAddress: (host, port, address) => EvaluateAddressInternal(host, port, address),
            resolveTarget: async (target, ct) =>
            {
                var normalized = NormalizeHost(target.Host);
                if (string.IsNullOrEmpty(normalized))
                    throw new EgressDeniedError("Target blocked by egress policy: empty target host.");
                if (IsMetadataHost(normalized))
                    throw new EgressDeniedError("Target blocked by egress policy: metadata target.");
                var literal = ParseIpLiteral(normalized);
                var resolved = literal is not null
                    ? new[] { literal }
                    : await resolve(normalized, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (resolved.Count == 0)
                    throw new InvalidOperationException($"Could not resolve target host: {normalized}");

                var needsHostsCheck = literal is null && !IsLoopbackHostName(normalized) &&
                    resolved.Any(c => IsDirectLoopbackAddress(c.Address));
                var hostsLoopback = needsHostsCheck ? await LoadHostsLoopbackSet(hostsFilePath).ConfigureAwait(false) : null;
                ct.ThrowIfCancellationRequested();

                string? uniformClass = null;
                foreach (var candidate in resolved)
                {
                    var decision = EvaluateAddressInternal(normalized, target.Port, candidate.Address, hostsLoopback);
                    if (!decision.Allowed) throw new EgressDeniedError(decision.Reason!);
                    if (decision.AddressClass is not (AddressClass.Public or AddressClass.Loopback or AddressClass.Private))
                        throw new EgressDeniedError("Target blocked by egress policy: reserved target address.");
                    if (uniformClass is null) uniformClass = decision.AddressClass;
                    else if (uniformClass != decision.AddressClass)
                        throw new EgressDeniedError("Target blocked by egress policy: mixed address classes.");
                }

                if (literal is null && !IsLoopbackHostName(normalized))
                {
                    var pinned = LookupPin(normalized);
                    if (pinned is null)
                    {
                        if (uniformClass == AddressClass.Public)
                        {
                            if (pinStore.PublicPins.Count >= pinStore.MaxPublicPins)
                                throw new EgressDeniedError("Target blocked by egress policy: DNS pin capacity exceeded.");
                            pinStore.PublicPins[normalized] = AddressClass.Public;
                        }
                        else
                        {
                            if (pinStore.LocalPins.Count >= pinStore.MaxLocalPins)
                                throw new EgressDeniedError("Target blocked by egress policy: local DNS pin capacity exceeded.");
                            pinStore.LocalPins[normalized] = uniformClass!;
                        }
                    }
                    else if (pinned != uniformClass)
                        throw new EgressDeniedError("Target blocked by egress policy: DNS address class changed.");
                }
                return resolved;
            });
    }

    public static string NormalizeHost(string host) =>
        Brackets().Replace(host.Trim(), "").TrimEnd('.').ToLowerInvariant();

    public static bool IsMetadataHost(string host)
    {
        var normalized = NormalizeHost(host);
        return MetadataHosts.Contains(normalized) ||
               normalized.EndsWith(".metadata.google.internal", StringComparison.Ordinal);
    }

    private static bool IsReservedLocalhostDomain(string normalized) =>
        normalized == "localhost" || normalized.EndsWith(".localhost", StringComparison.Ordinal);

    public static bool IsLoopbackHostName(string host)
    {
        var normalized = NormalizeHost(host);
        if (IsReservedLocalhostDomain(normalized)) return true;
        var literal = ParseIpLiteral(normalized);
        return literal is not null && IsDirectLoopbackAddress(literal.Address);
    }

    public static bool IsDirectLoopbackAddress(string input)
    {
        var trimmed = input.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Contains('%')) return false;
        if (TryParseIpv4(trimmed, out var v4)) return (v4 >>> 24) == 127;
        if (TryParseIpv6Groups(trimmed, out var groups) && groups is not null)
        {
            var hi = groups[0] | groups[1] | groups[2] | groups[3] | groups[4] | groups[5] | groups[6];
            if (hi == 0 && groups[7] == 1) return true;
            if (groups[0] == 0 && groups[1] == 0 && groups[2] == 0 && groups[3] == 0 &&
                groups[4] == 0 && groups[5] == 0xffff)
                return (groups[6] >>> 8) == 127;
        }
        return false;
    }

    public static IReadOnlySet<string> ParseHostsLoopbackEntries(string content)
    {
        var stripped = content.Length > 0 && content[0] == '\uFEFF' ? content[1..] : content;
        var loopbackHosts = new HashSet<string>(StringComparer.Ordinal);
        var nonLoopbackHosts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawLine in stripped.Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            var comment = rawLine.IndexOf('#');
            var line = (comment >= 0 ? rawLine[..comment] : rawLine).Trim();
            if (line.Length == 0) continue;
            var tokens = Regex.Split(line, @"\s+");
            if (tokens.Length < 2) continue;
            var isLoopback = IsDirectLoopbackAddress(tokens[0]);
            for (var i = 1; i < tokens.Length; i++)
            {
                var alias = NormalizeHost(tokens[i]);
                if (string.IsNullOrEmpty(alias) || IsMetadataHost(alias) || ParseIpLiteral(alias) is not null)
                    continue;
                if (isLoopback) loopbackHosts.Add(alias);
                else nonLoopbackHosts.Add(alias);
            }
        }
        foreach (var conflicted in nonLoopbackHosts) loopbackHosts.Remove(conflicted);
        return loopbackHosts;
    }

    public static Task<IReadOnlySet<string>> LoadHostsLoopbackSet(string? hostsPath = null)
    {
        var path = hostsPath ?? DefaultHostsFilePath();
        return InFlightHostsLoads.GetOrAdd(path, p => LoadHostsLoopbackUncached(p)
            .ContinueWith(t =>
            {
                InFlightHostsLoads.TryRemove(p, out _);
                return t.GetAwaiter().GetResult();
            }, TaskScheduler.Default));
    }

    private static async Task<IReadOnlySet<string>> LoadHostsLoopbackUncached(string hostsPath)
    {
        try
        {
            var info = new FileInfo(hostsPath);
            if (!info.Exists || info.Length > MaxHostsFileBytes)
            {
                HostsCache.TryRemove(hostsPath, out _);
                return new HashSet<string>(StringComparer.Ordinal);
            }
            var stamp = $"{info.Length}:{info.LastWriteTimeUtc.Ticks}";
            if (HostsCache.TryGetValue(hostsPath, out var cached) && cached.Stamp == stamp)
                return cached.Hosts;
            var content = await File.ReadAllTextAsync(hostsPath).ConfigureAwait(false);
            var hosts = ParseHostsLoopbackEntries(content);
            if (HostsCache.Count >= 16) HostsCache.Clear();
            HostsCache[hostsPath] = new HostsCacheEntry(stamp, hosts);
            return hosts;
        }
        catch
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    public static ResolvedAddress? ParseIpLiteral(string host)
    {
        var normalized = NormalizeHost(host);
        if (string.IsNullOrEmpty(normalized)) return null;
        var zoneIndex = normalized.IndexOf('%');
        var bare = zoneIndex >= 0 ? normalized[..zoneIndex] : normalized;
        if (IPAddress.TryParse(bare, out var ip))
            return new ResolvedAddress(ip.ToString(), ip.AddressFamily == AddressFamily.InterNetworkV6 ? 6 : 4);
        // Catch non-standard IPv4 forms (2130706433, 0x7f000001, 0177.0.0.1, 127.1) via WHATWG canonicalization.
        if (!bare.Contains(':') && NonStandardIpv4Candidate().IsMatch(bare))
        {
            var canonical = CanonicalizeIpv4(bare);
            if (canonical is not null) return new ResolvedAddress(canonical, 4);
        }
        return null;
    }

    public static string ClassifyIp(string input)
    {
        var zoneIndex = input.IndexOf('%');
        var address = (zoneIndex >= 0 ? input[..zoneIndex] : input).Trim().ToLowerInvariant();
        if (TryParseIpv4(address, out var v4)) return ClassifyIpv4(v4);
        if (TryParseIpv6Groups(address, out var groups) && groups is not null) return ClassifyIpv6(groups);
        return AddressClass.Reserved;
    }

    /// <summary>WHATWG URL IPv4 parser: decimal, octal, hex and shorthand forms.</summary>
    private static string? CanonicalizeIpv4(string input)
    {
        var parts = input.Split('.');
        if (parts.Length is < 1 or > 4) return null;
        var numbers = new uint[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!TryParseWhatwgNumber(parts[i], out numbers[i])) return null;
            var limit = i == parts.Length - 1
                ? 1UL << (8 * (5 - parts.Length))
                : 256UL;
            if (numbers[i] >= limit) return null;
        }
        uint ipv4 = 0;
        var shift = 24;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            ipv4 |= numbers[i] << shift;
            shift -= 8;
        }
        ipv4 |= numbers[^1];
        return $"{(ipv4 >>> 24) & 0xff}.{(ipv4 >>> 16) & 0xff}.{(ipv4 >>> 8) & 0xff}.{ipv4 & 0xff}";
    }

    private static bool TryParseWhatwgNumber(string text, out uint value)
    {
        value = 0;
        if (text.Length == 0) return false;
        int radix = 10;
        var start = 0;
        if (text.Length >= 2 && text[0] == '0' && (text[1] == 'x' || text[1] == 'X'))
        {
            radix = 16;
            start = 2;
        }
        else if (text.Length >= 2 && text[0] == '0')
        {
            radix = 8;
            start = 1;
        }
        if (start >= text.Length) { value = 0; return true; }
        ulong acc = 0;
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            int digit = c >= '0' && c <= '9' ? c - '0' :
                c >= 'a' && c <= 'f' ? c - 'a' + 10 :
                c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1;
            if (digit < 0 || digit >= radix) return false;
            acc = acc * (ulong)radix + (ulong)digit;
            if (acc > uint.MaxValue) return false;
        }
        value = (uint)acc;
        return true;
    }

    /// <summary>Strict dotted-quad IPv4 check, matching Node's net.isIP (uv_inet_pton).</summary>
    private static bool TryParseIpv4(string address, out uint value)
    {
        value = 0;
        var parts = address.Split('.');
        if (parts.Length != 4) return false;
        uint acc = 0;
        foreach (var part in parts)
        {
            if (part.Length is 0 or > 3) return false;
            if (part.Length > 1 && part[0] == '0') return false;
            foreach (var c in part)
                if (c is < '0' or > '9') return false;
            var n = int.Parse(part);
            if (n > 255) return false;
            acc = (acc << 8) | (uint)n;
        }
        value = acc;
        return true;
    }

    private static bool TryParseIpv6Groups(string address, out ushort[]? groups)
    {
        groups = null;
        if (!IPAddress.TryParse(address, out var ip) || ip.AddressFamily != AddressFamily.InterNetworkV6)
            return false;
        var bytes = ip.GetAddressBytes();
        if (bytes.Length != 16) return false;
        var result = new ushort[8];
        for (var i = 0; i < 8; i++)
            result[i] = (ushort)((bytes[i * 2] << 8) | bytes[i * 2 + 1]);
        groups = result;
        return true;
    }

    private static string ClassifyIpv4(uint ip)
    {
        var a = (ip >>> 24) & 0xff;
        var b = (ip >>> 16) & 0xff;
        var c = (ip >>> 8) & 0xff;
        var d = ip & 0xff;
        if (a == 0 || a >= 224) return AddressClass.Reserved;
        if (a == 127) return AddressClass.Loopback;
        if (a == 169 && b == 254) return AddressClass.Metadata;
        if (a == 100 && b == 100 && c == 100 && d == 200) return AddressClass.Metadata;
        if (a == 10) return AddressClass.Private;
        if (a == 172 && b >= 16 && b <= 31) return AddressClass.Private;
        if (a == 192 && b == 168) return AddressClass.Private;
        if (a == 100 && b >= 64 && b <= 127) return AddressClass.Private;
        return AddressClass.Public;
    }

    private static string ClassifyIpv6(ushort[] groups)
    {
        var allZero = true;
        for (var i = 0; i < 8; i++)
            if (groups[i] != 0) { allZero = false; break; }
        if (allZero) return AddressClass.Reserved;
        if (groups[0] == 0 && groups[1] == 0 && groups[2] == 0 && groups[3] == 0 &&
            groups[4] == 0 && groups[5] == 0 && groups[6] == 0 && groups[7] == 1)
            return AddressClass.Loopback;
        if ((groups[0] & 0xff00) == 0xff00) return AddressClass.Reserved;
        if (groups[0] == 0x0100 && groups[1] == 0 && groups[2] == 0 && groups[3] == 0) return AddressClass.Reserved;
        if (groups[0] == 0x0064 && groups[1] == 0xff9b && groups[2] == 1) return AddressClass.Reserved;
        if ((groups[0] & 0xffc0) == 0xfe80 || (groups[0] & 0xffc0) == 0xfec0) return AddressClass.Metadata;
        if (groups[0] == 0xfd00 && groups[1] == 0x0ec2 && groups[2] == 0 && groups[3] == 0 &&
            groups[4] == 0 && groups[5] == 0 && groups[6] == 0 && groups[7] == 0x0254)
            return AddressClass.Metadata;
        var isMapped = groups[0] == 0 && groups[1] == 0 && groups[2] == 0 && groups[3] == 0 &&
            ((groups[4] == 0 && groups[5] == 0xffff) || (groups[4] == 0xffff && groups[5] == 0));
        var isNat64 = groups[0] == 0x0064 && groups[1] == 0xff9b && groups[2] == 0 &&
            groups[3] == 0 && groups[4] == 0 && groups[5] == 0;
        if (isMapped || isNat64)
        {
            var embedded = ((uint)groups[6] << 16) | groups[7];
            return ClassifyIpv4(embedded);
        }
        if (groups[0] == 0x2002)
        {
            var embedded = ((uint)groups[1] << 16) | groups[2];
            return ClassifyIpv4(embedded);
        }
        if ((groups[0] & 0xfe00) == 0xfc00) return AddressClass.Private;
        return AddressClass.Public;
    }

    private static async Task<IReadOnlyList<ResolvedAddress>> DefaultResolve(string host, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        return addresses
            .Where(a => a.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
            .Select(a => new ResolvedAddress(a.ToString(), a.AddressFamily == AddressFamily.InterNetworkV6 ? 6 : 4))
            .ToArray();
    }

    private sealed record HostsCacheEntry(string Stamp, IReadOnlySet<string> Hosts);

    [GeneratedRegex(@"^\[|\]$")]
    private static partial Regex Brackets();

    [GeneratedRegex(@"^[0-9a-fx.]+$", RegexOptions.IgnoreCase)]
    private static partial Regex NonStandardIpv4Candidate();
}

public sealed class AttachmentPolicy(
    Action<string, int, int[]> grant,
    Func<string, int, string, PolicyDecision> evaluateAddress,
    Func<TunnelTarget, CancellationToken, Task<IReadOnlyList<ResolvedAddress>>> resolveTarget)
{
    public void Grant(string host, int port, params int[] extraPorts) => grant(host, port, extraPorts);

    public PolicyDecision EvaluateAddress(string host, int port, string address) =>
        evaluateAddress(host, port, address);

    public Task<IReadOnlyList<ResolvedAddress>> ResolveTarget(TunnelTarget target, CancellationToken ct = default) =>
        resolveTarget(target, ct);

    /// <summary>
    /// Connects only to verified IPs returned by ResolveTarget, with a bounded timeout.
    /// </summary>
    public async Task<TcpClient> ConnectAsync(TunnelTarget target, CancellationToken ct = default, int timeoutMs = 10_000)
    {
        var verified = await resolveTarget(target, ct).ConfigureAwait(false);
        using var timeout = new CancellationTokenSource(timeoutMs);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var client = new TcpClient(AddressFamily.InterNetworkV6) { Client = { NoDelay = true } };
        foreach (var candidate in verified)
        {
            try
            {
                await client.ConnectAsync(candidate.Address, target.Port, linked.Token).ConfigureAwait(false);
                return client;
            }
            catch (SocketException) when (!linked.IsCancellationRequested)
            {
                // try next verified address
            }
        }
        client.Dispose();
        throw new SocketException((int)SocketError.ConnectionRefused);
    }
}
