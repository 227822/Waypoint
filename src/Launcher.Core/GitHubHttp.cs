using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Launcher.Core;

/// <summary>Snapshot of GitHub REST API rate-limit state observed from <c>api.github.com</c> headers.</summary>
public sealed record GitHubRateLimitSnapshot(
    int? Limit,
    int? Remaining,
    DateTimeOffset? ResetUtc,
    DateTimeOffset? BlockedUntilUtc,
    bool Authenticated,
    DateTimeOffset UpdatedUtc,
    bool Secondary = false)
{
    public bool IsBlocked(DateTimeOffset now) => BlockedUntilUtc is { } until && until > now;
}

/// <summary>Result of explicitly checking <c>https://api.github.com/rate_limit</c>.</summary>
public sealed record GitHubRateLimitCheck(
    bool Ok,
    bool InvalidToken,
    GitHubRateLimitSnapshot? Snapshot,
    string? Error = null);

/// <summary>Thrown when GitHub rejects a request due to a primary (60/hr or 5000/hr) or secondary rate limit.</summary>
public sealed class GitHubRateLimitException : HttpRequestException
{
    public DateTimeOffset? ResetUtc { get; }
    public bool Authenticated { get; }
    public bool Secondary { get; }

    public GitHubRateLimitException(DateTimeOffset? resetUtc, bool authenticated, bool secondary, HttpStatusCode status = HttpStatusCode.Forbidden)
        : base(FormatMessage(resetUtc, authenticated, secondary), null, status)
    {
        ResetUtc = resetUtc;
        Authenticated = authenticated;
        Secondary = secondary;
    }

    public static string FormatMessage(DateTimeOffset? resetUtc, bool authenticated, bool secondary)
    {
        if (secondary)
        {
            return resetUtc is { } retry
                ? L.Text("GitHub temporarily throttled requests (retry after {0:t}). Wait a moment before trying again.", retry.ToLocalTime())
                : L.Text("GitHub temporarily throttled requests. Wait a moment before trying again.");
        }
        if (authenticated)
        {
            return resetUtc is { } reset
                ? L.Text("GitHub API rate limit reached (resets at {0:t}). Try again later.", reset.ToLocalTime())
                : L.Text("GitHub API rate limit reached. Try again later.");
        }
        return resetUtc is { } unauthReset
            ? L.Text("GitHub API rate limit reached (resets at {0:t}). Add a GitHub token in Settings → Advanced → GitHub to raise the limit.", unauthReset.ToLocalTime())
            : L.Text("GitHub API rate limit reached. Try again later, or add a GitHub token in Settings → Advanced → GitHub to raise the limit.");
    }
}

/// <summary>Tracks GitHub REST API rate-limit headers and active cooldown across Waypoint.</summary>
public sealed class GitHubRateLimit
{
    public static GitHubRateLimit Shared { get; } = new();

    readonly object _gate = new();
    GitHubRateLimitSnapshot? _current;

    public event Action? Changed;

    public GitHubRateLimitSnapshot? Current
    {
        get { lock (_gate) return _current; }
    }

    public bool IsBlocked(DateTimeOffset? now = null)
    {
        var current = Current;
        return current is not null && current.IsBlocked(now ?? DateTimeOffset.UtcNow);
    }

    public bool IsBlockedFor(bool authenticated, DateTimeOffset? now = null)
    {
        var current = Current;
        return current is not null && current.Authenticated == authenticated && current.IsBlocked(now ?? DateTimeOffset.UtcNow);
    }

    public DateTimeOffset? BlockedUntilUtc(DateTimeOffset? now = null)
    {
        var current = Current;
        return current is not null && current.IsBlocked(now ?? DateTimeOffset.UtcNow) ? current.BlockedUntilUtc : null;
    }

    public void Reset()
    {
        lock (_gate) _current = null;
        Changed?.Invoke();
    }

    internal void Record(int? limit, int? remaining, DateTimeOffset? resetUtc, DateTimeOffset? blockedUntilUtc, bool authenticated, DateTimeOffset now, bool secondary = false)
    {
        lock (_gate)
        {
            var prev = _current;
            _current = new GitHubRateLimitSnapshot(
                limit ?? prev?.Limit,
                remaining ?? prev?.Remaining,
                resetUtc ?? prev?.ResetUtc,
                blockedUntilUtc,
                authenticated,
                now,
                secondary);
        }
        Changed?.Invoke();
    }

    /// <summary>Inspects a response from <c>api.github.com</c>. Returns a <see cref="GitHubRateLimitException"/> when rate-limited.</summary>
    public async Task<GitHubRateLimitException?> ObserveAsync(HttpResponseMessage response, bool authenticated, CancellationToken stop = default, DateTimeOffset? nowOverride = null)
    {
        var now = nowOverride ?? DateTimeOffset.UtcNow;
        int? limit = ReadInt(response, "X-RateLimit-Limit");
        int? remaining = ReadInt(response, "X-RateLimit-Remaining");
        DateTimeOffset? resetUtc = ReadUnixSeconds(response, "X-RateLimit-Reset");
        DateTimeOffset? retryAfterUtc = ReadRetryAfter(response, now);

        bool secondary = false;
        bool rateLimited = false;
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            rateLimited = true;
            secondary = remaining is null or > 0;
        }
        else if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            if (remaining == 0)
            {
                rateLimited = true;
            }
            else if (retryAfterUtc is not null)
            {
                rateLimited = true;
                secondary = true;
            }
            else if (response.ReasonPhrase?.Contains("rate limit", StringComparison.OrdinalIgnoreCase) == true)
            {
                rateLimited = true;
                secondary = response.ReasonPhrase.Contains("secondary", StringComparison.OrdinalIgnoreCase);
            }
            else if (response.Content.Headers.ContentLength is null or <= 65536)
            {
                try
                {
                    await response.Content.LoadIntoBufferAsync(65536, stop).ConfigureAwait(false);
                    string body = await response.Content.ReadAsStringAsync(stop).ConfigureAwait(false);
                    if (body.Contains("rate limit", StringComparison.OrdinalIgnoreCase))
                    {
                        rateLimited = true;
                        secondary = body.Contains("secondary rate limit", StringComparison.OrdinalIgnoreCase);
                    }
                }
                catch (Exception e) when (!stop.IsCancellationRequested && e is IOException or HttpRequestException or OperationCanceledException) { }
            }
        }

        if (rateLimited)
        {
            var candidate = retryAfterUtc ?? resetUtc ?? now.AddSeconds(60);
            if (candidate < now.AddSeconds(5)) candidate = now.AddSeconds(60);
            if (candidate > now.AddHours(2)) candidate = now.AddHours(2);
            // Preserve previously observed remaining quota on secondary throttling when GitHub omits X-RateLimit-Remaining.
            int? recordedRemaining = secondary ? remaining : remaining ?? 0;
            Record(limit, recordedRemaining, resetUtc ?? candidate, candidate, authenticated, now, secondary);
            return new GitHubRateLimitException(candidate, authenticated, secondary, response.StatusCode);
        }

        if (limit is not null || remaining is not null || resetUtc is not null)
        {
            DateTimeOffset? blocked = remaining == 0 && resetUtc is { } until && until > now
                ? (until > now.AddHours(2) ? now.AddHours(2) : until)
                : null;
            Record(limit, remaining, resetUtc, blocked, authenticated, now, secondary: false);
        }
        return null;
    }

    static int? ReadInt(HttpResponseMessage response, string header) =>
        response.Headers.TryGetValues(header, out var values) && int.TryParse(values.FirstOrDefault(), out int n) && n >= 0 ? n : null;

    static DateTimeOffset? ReadUnixSeconds(HttpResponseMessage response, string header) =>
        response.Headers.TryGetValues(header, out var values) && long.TryParse(values.FirstOrDefault(), out long seconds) && seconds > 0
            ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;

    static DateTimeOffset? ReadRetryAfter(HttpResponseMessage response, DateTimeOffset now)
    {
        if (response.Headers.RetryAfter is not { } retry) return null;
        if (retry.Delta is { } delta && delta > TimeSpan.Zero) return now + delta;
        if (retry.Date is { } date) return date;
        return null;
    }
}

/// <summary>
/// Private storage for an optional GitHub Personal Access Token (PAT) in Waypoint's user settings directory — never in
/// <c>settings.json</c> and never in a LocalExile checkout. On Windows the token is encrypted with DPAPI (CurrentUser);
/// on Linux it is written atomically with <c>0600</c> permissions.
/// </summary>
public static class GitHubTokenStore
{
    const string FileName = "github-token.dat";
    const string DpapiPrefix = "DPAPI1:";
    const string PlainPrefix = "PLAIN1:";
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Waypoint.GitHubToken.v1");

    /// <summary>Optional test override for the token file path.</summary>
    internal static string? PathOverride { get; set; }

    public static string TokenPath
    {
        get
        {
            if (PathOverride is { Length: > 0 } custom) return custom;
            string? envHome = Environment.GetEnvironmentVariable("WAYPOINT_HOME");
            string home = envHome is { Length: > 0 } && Folders.Unusable(envHome) is null
                ? envHome : DataLocation.Current.Home;
            return Path.Combine(home, FileName);
        }
    }

    /// <summary>Returns the saved token, or the <c>WAYPOINT_GITHUB_TOKEN</c> environment variable when none is saved; null when unconfigured.</summary>
    public static string? Read() => ReadSaved() ?? ReadEnvironment();

    /// <summary>True when a token is saved on disk (as opposed to coming only from the environment).</summary>
    public static bool HasSavedToken => ReadSaved() is { Length: > 0 };

    /// <summary>True when <c>WAYPOINT_GITHUB_TOKEN</c> supplies the active token.</summary>
    public static bool UsingEnvironmentToken => !HasSavedToken && ReadEnvironment() is { Length: > 0 };

    public static string? ReadEnvironment()
    {
        string? raw = Environment.GetEnvironmentVariable("WAYPOINT_GITHUB_TOKEN");
        return Sanitize(raw);
    }

    public static string? ReadSaved()
    {
        string path = TokenPath;
        try
        {
            if (!File.Exists(path) || !ModCatalog.Physical(path) || new FileInfo(path).Length > 16384) return null;
            string content = File.ReadAllText(path, Encoding.UTF8).Trim();
            if (content.StartsWith(DpapiPrefix, StringComparison.Ordinal))
            {
                if (!OperatingSystem.IsWindows()) return null;
                byte[] encrypted = Convert.FromBase64String(content[DpapiPrefix.Length..]);
                byte[] plain = WindowsDpapi.Unprotect(encrypted, Entropy);
                try { return Sanitize(Encoding.UTF8.GetString(plain)); }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
            if (content.StartsWith(PlainPrefix, StringComparison.Ordinal))
            {
                byte[] plain = Convert.FromBase64String(content[PlainPrefix.Length..]);
                try { return Sanitize(Encoding.UTF8.GetString(plain)); }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or CryptographicException)
        {
            return null;
        }
    }

    /// <summary>Validates and saves a token, or clears it when empty. Throws <see cref="ArgumentException"/> for malformed values.</summary>
    public static void Save(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            Clear();
            return;
        }
        string? cleaned = Sanitize(token);
        if (cleaned is null)
            throw new ArgumentException(L.Text("That does not look like a valid GitHub token. Paste only the token itself, with no spaces or line breaks."));

        string path = TokenPath;
        if (!ModCatalog.Physical(path)) throw new IOException(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] bytes = Encoding.UTF8.GetBytes(cleaned);
        string payload;
        try
        {
            payload = OperatingSystem.IsWindows()
                ? DpapiPrefix + Convert.ToBase64String(WindowsDpapi.Protect(bytes, Entropy))
                : PlainPrefix + Convert.ToBase64String(bytes);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }

        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (OperatingSystem.IsWindows())
            {
                File.WriteAllText(temp, payload, new UTF8Encoding(false));
            }
            else
            {
                // Create directly with 0600 so the token file is never world- or group-readable.
                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                };
                using var stream = new FileStream(temp, options);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                writer.Write(payload);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        GitHubRateLimit.Shared.Reset();
    }

    public static void Clear()
    {
        string path = TokenPath;
        try { if (File.Exists(path) && ModCatalog.Physical(path)) File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        GitHubRateLimit.Shared.Reset();
    }

    internal static string? Sanitize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim();
        if (trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) trimmed = trimmed[7..].Trim();
        else if (trimmed.StartsWith("token ", StringComparison.OrdinalIgnoreCase)) trimmed = trimmed[6..].Trim();
        if (trimmed.Length is < 10 or > 512) return null;
        foreach (char c in trimmed)
            if (c <= ' ' || c >= 0x7f) return null;
        return trimmed;
    }

    static class WindowsDpapi
    {
        const uint CryptProtectUiForbidden = 0x01;

        [StructLayout(LayoutKind.Sequential)]
        struct DataBlob
        {
            public int Size;
            public IntPtr Data;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool CryptProtectData(ref DataBlob dataIn, string? description, ref DataBlob optionalEntropy,
            IntPtr reserved, IntPtr promptStruct, uint flags, out DataBlob dataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, ref DataBlob optionalEntropy,
            IntPtr reserved, IntPtr promptStruct, uint flags, out DataBlob dataOut);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr LocalFree(IntPtr hMem);

        public static byte[] Protect(byte[] plain, byte[] entropy) => Run(plain, entropy, protect: true);
        public static byte[] Unprotect(byte[] cipher, byte[] entropy) => Run(cipher, entropy, protect: false);

        static byte[] Run(byte[] input, byte[] entropy, bool protect)
        {
            var inBlob = ToBlob(input);
            var entropyBlob = ToBlob(entropy);
            DataBlob outBlob = default;
            try
            {
                bool ok = protect
                    ? CryptProtectData(ref inBlob, "Waypoint GitHub token", ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob)
                    : CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob);
                if (!ok || outBlob.Data == IntPtr.Zero || outBlob.Size < 0)
                    throw new CryptographicException(Marshal.GetLastWin32Error());
                byte[] output = new byte[outBlob.Size];
                if (outBlob.Size > 0) Marshal.Copy(outBlob.Data, output, 0, outBlob.Size);
                return output;
            }
            finally
            {
                FreeHGlobal(ref inBlob);
                FreeHGlobal(ref entropyBlob);
                if (outBlob.Data != IntPtr.Zero)
                {
                    if (outBlob.Size > 0)
                    {
                        byte[] zeros = new byte[outBlob.Size];
                        Marshal.Copy(zeros, 0, outBlob.Data, zeros.Length);
                    }
                    LocalFree(outBlob.Data);
                }
            }
        }

        static DataBlob ToBlob(byte[] bytes)
        {
            IntPtr ptr = Marshal.AllocHGlobal(Math.Max(1, bytes.Length));
            if (bytes.Length > 0) Marshal.Copy(bytes, 0, ptr, bytes.Length);
            return new DataBlob { Size = bytes.Length, Data = ptr };
        }

        static void FreeHGlobal(ref DataBlob blob)
        {
            if (blob.Data == IntPtr.Zero) return;
            if (blob.Size > 0)
            {
                byte[] zeros = new byte[blob.Size];
                Marshal.Copy(zeros, 0, blob.Data, zeros.Length);
            }
            Marshal.FreeHGlobal(blob.Data);
            blob.Data = IntPtr.Zero;
            blob.Size = 0;
        }
    }
}

/// <summary>Disk-backed HTTP ETag and response body cache for public GitHub API and static snapshot GETs.</summary>
public sealed class GitHubApiCache
{
    const long MaxCachedBytes = 10L * 1024 * 1024;
    static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    readonly Func<string> _directory;
    readonly ConcurrentDictionary<string, object> _locks = new(StringComparer.Ordinal);

    public static GitHubApiCache Shared { get; } = new(() => Path.Combine(SettingsStore.DataDirectory, "github-cache"));

    public GitHubApiCache(string directory) : this(() => directory) { }
    public GitHubApiCache(Func<string> directory) => _directory = directory;

    public sealed record Entry(string Url, string? ETag, string? LastModified, DateTimeOffset FetchedUtc,
        string? ContentType, string[]? Links, byte[] Body, string? BodySha256 = null);

    sealed record Meta(string Url, string? ETag, string? LastModified, DateTimeOffset FetchedUtc,
        string? ContentType, string[]? Links, string? BodySha256 = null);

    public Entry? TryRead(string url)
    {
        var (key, metaPath, bodyPath) = Paths(url);
        lock (_locks.GetOrAdd(key, static _ => new object()))
        {
            try
            {
                if (!File.Exists(metaPath) || !File.Exists(bodyPath)) return null;
                if (!ModCatalog.Physical(metaPath) || !ModCatalog.Physical(bodyPath)) return null;
                var bodyInfo = new FileInfo(bodyPath);
                if (bodyInfo.Length > MaxCachedBytes || new FileInfo(metaPath).Length > 32768) return null;
                var meta = JsonSerializer.Deserialize<Meta>(File.ReadAllText(metaPath, Encoding.UTF8));
                if (meta is null || !string.Equals(meta.Url, url, StringComparison.Ordinal)) return null;
                if (meta.BodySha256 is not { Length: 64 } expectedHash || !expectedHash.All(Uri.IsHexDigit)) return null;
                byte[] body = File.ReadAllBytes(bodyPath);
                string actualHash = Convert.ToHexStringLower(SHA256.HashData(body));
                if (!actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase)) return null;
                return new Entry(meta.Url, meta.ETag, meta.LastModified, meta.FetchedUtc, meta.ContentType, meta.Links, body, actualHash);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                return null;
            }
        }
    }

    public void Touch(string url, Entry existing, DateTimeOffset fetchedUtc, string? newEtag = null, string? newLastModified = null)
    {
        var (key, metaPath, _) = Paths(url);
        lock (_locks.GetOrAdd(key, static _ => new object()))
        {
            try
            {
                string bodySha256 = existing.BodySha256 ?? Convert.ToHexStringLower(SHA256.HashData(existing.Body));
                var meta = new Meta(existing.Url, newEtag ?? existing.ETag, newLastModified ?? existing.LastModified,
                    fetchedUtc, existing.ContentType, existing.Links, bodySha256);
                WriteAtomic(metaPath, JsonSerializer.SerializeToUtf8Bytes(meta, JsonOptions));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public void Write(string url, string? etag, string? lastModified, DateTimeOffset fetchedUtc,
        string? contentType, string[]? links, byte[] body)
    {
        if (body.Length > MaxCachedBytes) return;
        var (key, metaPath, bodyPath) = Paths(url);
        lock (_locks.GetOrAdd(key, static _ => new object()))
        {
            try
            {
                if (!ModCatalog.Physical(metaPath) || !ModCatalog.Physical(bodyPath)) return;
                Directory.CreateDirectory(Path.GetDirectoryName(metaPath)!);
                string bodySha256 = Convert.ToHexStringLower(SHA256.HashData(body));
                WriteAtomic(bodyPath, body);
                var meta = new Meta(url, etag, lastModified, fetchedUtc, contentType, links, bodySha256);
                WriteAtomic(metaPath, JsonSerializer.SerializeToUtf8Bytes(meta, JsonOptions));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    (string Key, string MetaPath, string BodyPath) Paths(string url)
    {
        string key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url)));
        string dir = _directory();
        return (key, Path.Combine(dir, key + ".meta.json"), Path.Combine(dir, key + ".body"));
    }

    static void WriteAtomic(string path, byte[] bytes)
    {
        if (!ModCatalog.Physical(path)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}

/// <summary>
/// Delegating handler wrapping every Waypoint GitHub request: attaches optional PAT strictly to <c>https://api.github.com</c>,
/// sends conditional <c>If-None-Match</c> / serves <c>304 Not Modified</c> from <see cref="GitHubApiCache"/>, tracks
/// <see cref="GitHubRateLimit"/>, and short-circuits during active cooldowns.
/// </summary>
public sealed class GitHubHttpHandler : DelegatingHandler
{
    public static readonly HttpRequestOptionsKey<TimeSpan> CacheMaxAgeKey = new("Waypoint.GitHub.CacheMaxAge");
    public static readonly HttpRequestOptionsKey<bool> BypassCacheKey = new("Waypoint.GitHub.BypassCache");
    public static readonly HttpRequestOptionsKey<bool> BypassRateLimitKey = new("Waypoint.GitHub.BypassRateLimit");

    const long MaxCacheableResponseBytes = 10L * 1024 * 1024;

    readonly Func<string?> _readToken;
    readonly GitHubRateLimit _rateLimit;
    readonly GitHubApiCache? _cache;
    readonly Func<DateTimeOffset> _clock;

    public GitHubHttpHandler(
        HttpMessageHandler? inner = null,
        Func<string?>? readToken = null,
        GitHubRateLimit? rateLimit = null,
        GitHubApiCache? cache = null,
        Func<DateTimeOffset>? clock = null)
        : base(inner ?? new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
    {
        _readToken = readToken ?? GitHubTokenStore.Read;
        _rateLimit = rateLimit ?? GitHubRateLimit.Shared;
        _cache = cache ?? GitHubApiCache.Shared;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public static bool IsApiHost(Uri? uri) =>
        uri is not null
        && uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
        && uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase)
        && uri.IsDefaultPort;

    static bool IsRawSnapshotHost(Uri? uri) =>
        uri is not null
        && uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
        && uri.Host.Equals("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
        && (uri.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri;
        bool isApi = IsApiHost(uri);
        bool isRateLimitEndpoint = isApi && string.Equals(uri!.AbsolutePath.TrimEnd('/'), "/rate_limit", StringComparison.OrdinalIgnoreCase);
        bool bypassCache = isRateLimitEndpoint || (request.Options.TryGetValue(BypassCacheKey, out bool bc) && bc);
        bool bypassRateLimit = isRateLimitEndpoint || (request.Options.TryGetValue(BypassRateLimitKey, out bool br) && br);
        bool isOctetStream = request.Headers.Accept.Any(a => string.Equals(a.MediaType, "application/octet-stream", StringComparison.OrdinalIgnoreCase));
        bool cacheable = _cache is not null && request.Method == HttpMethod.Get && !isOctetStream && !isRateLimitEndpoint && (isApi || IsRawSnapshotHost(uri));
        string url = uri?.AbsoluteUri ?? "";
        var now = _clock();

        GitHubApiCache.Entry? cached = cacheable && !bypassCache ? _cache!.TryRead(url) : null;
        if (!bypassCache && cached is not null && request.Options.TryGetValue(CacheMaxAgeKey, out var maxAge) && maxAge > TimeSpan.Zero)
        {
            var age = now - cached.FetchedUtc;
            if (age >= TimeSpan.Zero && age < maxAge)
                return BuildCachedResponse(request, cached);
        }

        string? token = isApi ? _readToken() : null;
        bool authenticated = !string.IsNullOrEmpty(token);
        if (isApi && !bypassRateLimit && _rateLimit.Current is { } current && current.Authenticated == authenticated && current.IsBlocked(now))
        {
            // Do not hammer api.github.com while the primary/secondary rate-limit window is still active.
            throw new GitHubRateLimitException(current.BlockedUntilUtc, authenticated, secondary: current.Secondary);
        }

        if (authenticated && request.Headers.Authorization is null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        bool injectedConditional = false;
        if (!bypassCache && cacheable && cached is not null && request.Headers.IfNoneMatch.Count == 0 && request.Headers.IfModifiedSince is null)
        {
            if (cached.ETag is { Length: > 0 } etag && EntityTagHeaderValue.TryParse(etag, out var parsedEtag))
            {
                request.Headers.IfNoneMatch.Add(parsedEtag);
                injectedConditional = true;
            }
            else if (cached.LastModified is { Length: > 0 } lm && DateTimeOffset.TryParse(lm, out var parsedDate))
            {
                request.Headers.IfModifiedSince = parsedDate;
                injectedConditional = true;
            }
        }

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (isApi)
        {
            if (authenticated && response.StatusCode == HttpStatusCode.Unauthorized)
            {
                response.Dispose();
                throw new HttpRequestException(
                    L.Text("Your saved GitHub token was rejected (401 Unauthorized). Check or clear it in Settings → Advanced → GitHub."),
                    null, HttpStatusCode.Unauthorized);
            }
            if (await _rateLimit.ObserveAsync(response, authenticated, cancellationToken, now).ConfigureAwait(false) is { } limitError)
            {
                response.Dispose();
                throw limitError;
            }
        }

        if (injectedConditional && response.StatusCode == HttpStatusCode.NotModified && cached is not null)
        {
            string? newEtag = response.Headers.ETag?.ToString();
            string? newLastModified = response.Content.Headers.LastModified?.ToString("R");
            _cache!.Touch(url, cached, now, newEtag, newLastModified);
            response.Dispose();
            return BuildCachedResponse(request, cached with { ETag = newEtag ?? cached.ETag, LastModified = newLastModified ?? cached.LastModified });
        }

        if (cacheable && response.StatusCode == HttpStatusCode.OK
            && response.Content.Headers.ContentLength is null or <= MaxCacheableResponseBytes)
        {
            string? etag = response.Headers.ETag?.ToString();
            string? lastModified = response.Content.Headers.LastModified?.ToString("R");
            if (etag is not null || lastModified is not null || IsRawSnapshotHost(uri))
            {
                await response.Content.LoadIntoBufferAsync(MaxCacheableResponseBytes, cancellationToken).ConfigureAwait(false);
                byte[] body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                if (body.Length <= MaxCacheableResponseBytes)
                {
                    string[]? links = response.Headers.TryGetValues("Link", out var linkValues) ? linkValues.ToArray() : null;
                    string? contentType = response.Content.Headers.ContentType?.ToString();
                    _cache!.Write(url, etag, lastModified, now, contentType, links, body);
                }
                // Replace content with a fresh ByteArrayContent so callers always read cleanly from offset 0.
                var oldContent = response.Content;
                var fresh = new ByteArrayContent(body);
                if (oldContent.Headers.ContentType is { } ctHeader) fresh.Headers.ContentType = ctHeader;
                if (oldContent.Headers.LastModified is { } lmHeader) fresh.Headers.LastModified = lmHeader;
                response.Content = fresh;
                oldContent.Dispose();
            }
        }

        return response;
    }

    static HttpResponseMessage BuildCachedResponse(HttpRequestMessage request, GitHubApiCache.Entry entry)
    {
        var message = new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = new ByteArrayContent(entry.Body),
        };
        if (entry.ContentType is { Length: > 0 } ct && MediaTypeHeaderValue.TryParse(ct, out var parsed))
            message.Content.Headers.ContentType = parsed;
        if (entry.LastModified is { Length: > 0 } lm && DateTimeOffset.TryParse(lm, out var parsedLm))
            message.Content.Headers.LastModified = parsedLm;
        if (entry.ETag is { Length: > 0 } etag && EntityTagHeaderValue.TryParse(etag, out var parsedEtag))
            message.Headers.ETag = parsedEtag;
        if (entry.Links is { Length: > 0 } links)
            foreach (string link in links) message.Headers.TryAddWithoutValidation("Link", link);
        return message;
    }
}

/// <summary>Factory and diagnostic helpers for Waypoint's shared GitHub HTTP pipeline.</summary>
public static class GitHubHttp
{
    public const string RateLimitUrl = "https://api.github.com/rate_limit";

    public static HttpClient CreateClient(string userAgent, TimeSpan? timeout = null, HttpMessageHandler? inner = null,
        Func<string?>? readToken = null, GitHubRateLimit? rateLimit = null, GitHubApiCache? cache = null)
    {
        var handler = new GitHubHttpHandler(inner, readToken, rateLimit, cache);
        var client = new HttpClient(handler, disposeHandler: true) { Timeout = timeout ?? TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    /// <summary>Tests a specific token (or unauthenticated access when null/empty) against <c>/rate_limit</c> without saving it.</summary>
    public static async Task<GitHubRateLimitCheck> TestTokenAsync(string userAgent, string? token, bool updateSharedTracker = false, CancellationToken stop = default)
    {
        string? cleaned = string.IsNullOrWhiteSpace(token) ? null : GitHubTokenStore.Sanitize(token);
        if (!string.IsNullOrWhiteSpace(token) && cleaned is null)
            return new GitHubRateLimitCheck(false, InvalidToken: true, null,
                L.Text("That does not look like a valid GitHub token. Paste only the token itself, with no spaces or line breaks."));
        var tracker = updateSharedTracker ? GitHubRateLimit.Shared : new GitHubRateLimit();
        using var client = CreateClient(userAgent, TimeSpan.FromSeconds(15), readToken: () => cleaned, rateLimit: tracker, cache: null);
        return await CheckRateLimitAsync(client, authenticated: cleaned is not null, tracker, stop).ConfigureAwait(false);
    }

    /// <summary>Queries <c>/rate_limit</c> (which does not consume GitHub API quota) to validate a token and inspect remaining quota.</summary>
    public static async Task<GitHubRateLimitCheck> CheckRateLimitAsync(HttpClient client, bool authenticated, GitHubRateLimit? tracker = null, CancellationToken stop = default)
    {
        tracker ??= GitHubRateLimit.Shared;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, RateLimitUrl);
            request.Options.Set(GitHubHttpHandler.BypassCacheKey, true);
            request.Options.Set(GitHubHttpHandler.BypassRateLimitKey, true);
            using var response = await client.SendAsync(request, stop).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                return new GitHubRateLimitCheck(false, InvalidToken: true, null,
                    L.Text("GitHub rejected this token (401 Unauthorized). Check that it was pasted completely and has not expired."));
            response.EnsureSuccessStatusCode();
            string json = await response.Content.ReadAsStringAsync(stop).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("resources", out var resources) && resources.TryGetProperty("core", out var core))
            {
                int? limit = core.TryGetProperty("limit", out var l) && l.TryGetInt32(out int lv) ? lv : null;
                int? remaining = core.TryGetProperty("remaining", out var r) && r.TryGetInt32(out int rv) ? rv : null;
                DateTimeOffset? reset = core.TryGetProperty("reset", out var rs) && rs.TryGetInt64(out long rsv) && rsv > 0
                    ? DateTimeOffset.FromUnixTimeSeconds(rsv) : null;
                var now = DateTimeOffset.UtcNow;
                DateTimeOffset? blocked = remaining == 0 && reset is { } until && until > now ? until : null;
                tracker.Record(limit, remaining, reset, blocked, authenticated, now);
                return new GitHubRateLimitCheck(true, false, tracker.Current);
            }
            return new GitHubRateLimitCheck(true, false, tracker.Current);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            return new GitHubRateLimitCheck(false, InvalidToken: true, null,
                L.Text("GitHub rejected this token (401 Unauthorized). Check that it was pasted completely and has not expired."));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            return new GitHubRateLimitCheck(false, false, tracker.Current, ex.Message);
        }
    }
}
