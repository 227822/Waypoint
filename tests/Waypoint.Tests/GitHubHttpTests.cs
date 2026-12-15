using System.Net;
using System.Net.Http.Headers;
using Waypoint;

namespace Waypoint.Tests;

public sealed class GitHubHttpTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "waypoint-gh-http-" + Guid.NewGuid().ToString("N"));

    sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(reply(request));
        }
    }

    [Fact]
    public async Task Token_is_only_sent_to_https_api_github_com()
    {
        var authSeen = new List<(string Url, string? Auth)>();
        var stub = new StubHandler(req =>
        {
            authSeen.Add((req.RequestUri!.AbsoluteUri, req.Headers.Authorization?.ToString()));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        });
        var cache = new GitHubApiCache(Path.Combine(_root, "cache"));
        using var client = GitHubHttp.CreateClient("Waypoint/test", inner: stub, readToken: () => "ghp_0123456789abcdef0123456789abcdef", rateLimit: new(), cache: cache);

        foreach (string url in new[]
        {
            "https://api.github.com/repos/LocalExile/LocalExile-Mods",
            "https://raw.githubusercontent.com/LocalExile/LocalExile-Mods/main/mods.json",
            "https://github.com/LocalExile/LocalExile-Mods/releases/download/zoom-v1.0.0/zoom-1.0.0.zip",
            "https://codeload.github.com/LocalExile/LocalExile-Mods/zip/refs/heads/main",
            "http://api.github.com/repos/LocalExile/LocalExile-Mods",
            "https://api.github.com:8443/repos/LocalExile/LocalExile-Mods",
        })
        {
            using var _ = await client.GetAsync(url);
        }

        Assert.Equal("Bearer ghp_0123456789abcdef0123456789abcdef", authSeen[0].Auth);
        Assert.Null(authSeen[1].Auth);
        Assert.Null(authSeen[2].Auth);
        Assert.Null(authSeen[3].Auth);
        Assert.Null(authSeen[4].Auth);
        Assert.Null(authSeen[5].Auth);
    }

    [Fact]
    public async Task Rate_limit_403_and_429_set_cooldown_and_short_circuit_while_plain_403_does_not()
    {
        var now = new DateTimeOffset(2026, 12, 15, 20, 0, 0, TimeSpan.Zero);
        var reset = now.AddMinutes(25);
        int calls = 0;
        var stub = new StubHandler(_ =>
        {
            calls++;
            var res = new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""{"message":"API rate limit exceeded"}"""),
            };
            res.Headers.Add("X-RateLimit-Limit", "60");
            res.Headers.Add("X-RateLimit-Remaining", "0");
            res.Headers.Add("X-RateLimit-Reset", reset.ToUnixTimeSeconds().ToString());
            return res;
        });
        var tracker = new GitHubRateLimit();
        var handler = new GitHubHttpHandler(stub, () => null, tracker, cache: null, clock: () => now);
        using var client = new HttpClient(handler);

        var ex = await Assert.ThrowsAsync<GitHubRateLimitException>(() => client.GetAsync("https://api.github.com/repos/a/b"));
        Assert.Equal(reset, ex.ResetUtc);
        Assert.False(ex.Authenticated);
        Assert.False(ex.Secondary);
        Assert.Equal(1, calls);
        Assert.True(tracker.IsBlocked(now));

        // Second request during active cooldown is short-circuited without hitting the network.
        await Assert.ThrowsAsync<GitHubRateLimitException>(() => client.GetAsync("https://api.github.com/repos/c/d"));
        Assert.Equal(1, calls);

        // Reset (e.g. saving a PAT) clears the cooldown immediately.
        tracker.Reset();
        Assert.False(tracker.IsBlocked(now));

        // A plain 403 with remaining > 0 and no rate-limit message is returned as a normal 403.
        var plainStub = new StubHandler(_ =>
        {
            var res = new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""{"message":"Resource not accessible"}"""),
            };
            res.Headers.Add("X-RateLimit-Limit", "60");
            res.Headers.Add("X-RateLimit-Remaining", "55");
            return res;
        });
        using var plainClient = new HttpClient(new GitHubHttpHandler(plainStub, () => null, new GitHubRateLimit(), cache: null, clock: () => now));
        using var plainResponse = await plainClient.GetAsync("https://api.github.com/repos/private/repo");
        Assert.Equal(HttpStatusCode.Forbidden, plainResponse.StatusCode);
    }

    [Fact]
    public async Task Conditional_etag_304_serves_cached_body_and_preserves_link_header()
    {
        var now = new DateTimeOffset(2026, 12, 15, 20, 0, 0, TimeSpan.Zero);
        int networkCalls = 0;
        var stub = new StubHandler(req =>
        {
            networkCalls++;
            if (req.Headers.IfNoneMatch.Any(t => t.Tag == "\"v1\""))
                return new HttpResponseMessage(HttpStatusCode.NotModified);
            var res = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""[{"id":1}]""", System.Text.Encoding.UTF8, "application/json"),
            };
            res.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
            res.Headers.Add("Link", "<https://api.github.com/repos/a/b/releases?page=2>; rel=\"next\"");
            return res;
        });
        var cache = new GitHubApiCache(Path.Combine(_root, "etag-cache"));
        using var client = new HttpClient(new GitHubHttpHandler(stub, () => null, new GitHubRateLimit(), cache, () => now));

        using (var first = await client.GetAsync("https://api.github.com/repos/a/b/releases?per_page=100"))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            Assert.Equal("""[{"id":1}]""", await first.Content.ReadAsStringAsync());
            Assert.True(first.Headers.TryGetValues("Link", out var links) && links.Single().Contains("rel=\"next\""));
        }
        Assert.Equal(1, networkCalls);

        // Second call sends If-None-Match, receives 304, and transparently replays 200 OK + Link header.
        using (var second = await client.GetAsync("https://api.github.com/repos/a/b/releases?per_page=100"))
        {
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
            Assert.Equal("""[{"id":1}]""", await second.Content.ReadAsStringAsync());
            Assert.True(second.Headers.TryGetValues("Link", out var links) && links.Single().Contains("rel=\"next\""));
        }
        Assert.Equal(2, networkCalls);

        // With CacheMaxAgeKey still fresh, serves directly from disk cache with zero network calls.
        using var freshReq = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/a/b/releases?per_page=100");
        freshReq.Options.Set(GitHubHttpHandler.CacheMaxAgeKey, TimeSpan.FromMinutes(10));
        using (var third = await client.SendAsync(freshReq))
        {
            Assert.Equal(HttpStatusCode.OK, third.StatusCode);
            Assert.Equal("""[{"id":1}]""", await third.Content.ReadAsStringAsync());
        }
        Assert.Equal(2, networkCalls);

        // BypassCacheKey skips both the max-age fast path and conditional If-None-Match injection.
        using var bypassReq = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/a/b/releases?per_page=100");
        bypassReq.Options.Set(GitHubHttpHandler.BypassCacheKey, true);
        using (var fourth = await client.SendAsync(bypassReq))
        {
            Assert.Equal(HttpStatusCode.OK, fourth.StatusCode);
            Assert.Empty(stub.Requests[^1].Headers.IfNoneMatch);
        }
        Assert.Equal(3, networkCalls);

        // Corrupting the cached .body on disk is detected via SHA-256 mismatch and heals on the next GET.
        string bodyFile = Directory.GetFiles(Path.Combine(_root, "etag-cache"), "*.body").Single();
        File.WriteAllText(bodyFile, "CORRUPTED");
        Assert.Null(cache.TryRead("https://api.github.com/repos/a/b/releases?per_page=100"));
        using (var healed = await client.GetAsync("https://api.github.com/repos/a/b/releases?per_page=100"))
        {
            Assert.Equal(HttpStatusCode.OK, healed.StatusCode);
            Assert.Equal("""[{"id":1}]""", await healed.Content.ReadAsStringAsync());
            Assert.Empty(stub.Requests[^1].Headers.IfNoneMatch);
        }
        Assert.NotNull(cache.TryRead("https://api.github.com/repos/a/b/releases?per_page=100"));
    }

    [Fact]
    public async Task Secondary_429_without_remaining_header_preserves_quota_and_secondary_flag()
    {
        var now = new DateTimeOffset(2026, 12, 15, 20, 0, 0, TimeSpan.Zero);
        int step = 0;
        var stub = new StubHandler(_ =>
        {
            step++;
            if (step == 1)
            {
                var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
                ok.Headers.Add("X-RateLimit-Limit", "5000");
                ok.Headers.Add("X-RateLimit-Remaining", "4990");
                ok.Headers.Add("X-RateLimit-Reset", now.AddMinutes(40).ToUnixTimeSeconds().ToString());
                return ok;
            }
            var throttled = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"message":"You have exceeded a secondary rate limit."}"""),
            };
            throttled.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(45));
            return throttled;
        });
        var tracker = new GitHubRateLimit();
        using var client = new HttpClient(new GitHubHttpHandler(stub, () => "ghp_0123456789abcdef0123456789abcdef", tracker, cache: null, clock: () => now));

        using var first = await client.GetAsync("https://api.github.com/repos/a/b");
        Assert.Equal(4990, tracker.Current!.Remaining);

        var ex1 = await Assert.ThrowsAsync<GitHubRateLimitException>(() => client.GetAsync("https://api.github.com/repos/a/c"));
        Assert.True(ex1.Secondary);
        Assert.Equal(4990, tracker.Current!.Remaining);
        Assert.True(tracker.Current.Secondary);

        // Short-circuited retry during cooldown preserves Secondary == true without hitting the network.
        var ex2 = await Assert.ThrowsAsync<GitHubRateLimitException>(() => client.GetAsync("https://api.github.com/repos/a/d"));
        Assert.True(ex2.Secondary);
        Assert.Equal(2, step);
    }

    [Fact]
    public async Task Rate_limit_check_parses_quota_and_reports_invalid_tokens()
    {
        var reset = new DateTimeOffset(2026, 12, 15, 21, 0, 0, TimeSpan.Zero);
        var okStub = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($$"""{"resources":{"core":{"limit":5000,"remaining":4995,"reset":{{reset.ToUnixTimeSeconds()}} } } }"""),
        });
        var tracker = new GitHubRateLimit();
        using (var client = GitHubHttp.CreateClient("Waypoint/test", inner: okStub, readToken: () => "ghp_0123456789abcdef0123456789abcdef", rateLimit: tracker, cache: null))
        {
            var check = await GitHubHttp.CheckRateLimitAsync(client, authenticated: true, tracker);
            Assert.True(check.Ok);
            Assert.False(check.InvalidToken);
            Assert.Equal(5000, check.Snapshot!.Limit);
            Assert.Equal(4995, check.Snapshot.Remaining);
            Assert.True(check.Snapshot.Authenticated);
        }

        var unauthStub = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        using (var badClient = GitHubHttp.CreateClient("Waypoint/test", inner: unauthStub, readToken: () => "ghp_badtoken0123456789abcdef", rateLimit: new(), cache: null))
        {
            var check = await GitHubHttp.CheckRateLimitAsync(badClient, authenticated: true, new GitHubRateLimit());
            Assert.False(check.Ok);
            Assert.True(check.InvalidToken);
        }
    }

    [Fact]
    public void Token_store_round_trips_validates_and_diagnostics_redact_github_tokens()
    {
        string? previousOverride = GitHubTokenStore.PathOverride;
        string path = Path.Combine(_root, "github-token.dat");
        GitHubTokenStore.PathOverride = path;
        try
        {
            Assert.Throws<ArgumentException>(() => GitHubTokenStore.Save("has spaces inside"));
            Assert.Throws<ArgumentException>(() => GitHubTokenStore.Save("short"));

            string sample = "github_pat_11AAABBBCCC0123456789_abcdefghijklmnopqrstuvwxyz";
            GitHubTokenStore.Save("Bearer " + sample);
            Assert.True(GitHubTokenStore.HasSavedToken);
            Assert.Equal(sample, GitHubTokenStore.ReadSaved());

            string redacted = DiagnosticReport.Redact($"failed with {sample} and ghp_ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789");
            Assert.DoesNotContain(sample, redacted);
            Assert.DoesNotContain("ghp_ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789", redacted);

            GitHubTokenStore.Clear();
            Assert.False(GitHubTokenStore.HasSavedToken);
            Assert.Null(GitHubTokenStore.ReadSaved());
        }
        finally
        {
            GitHubTokenStore.PathOverride = previousOverride;
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
