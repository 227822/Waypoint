using System.Net;
using System.Net.Http.Headers;
using Waypoint;

namespace Waypoint.Tests;

[CollectionDefinition("GitHub HTTP", DisableParallelization = true)]
public sealed class GitHubHttpCollection;

[Collection("GitHub HTTP")]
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

        // Cooldown expires cleanly once clock passes reset, and unauth cooldown does not block authenticated requests.
        var authSwitchStub = new StubHandler(req =>
        {
            if (req.Headers.Authorization is null)
            {
                var r = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"message":"API rate limit exceeded"}""") };
                r.Headers.Add("X-RateLimit-Remaining", "0");
                r.Headers.Add("X-RateLimit-Reset", reset.ToUnixTimeSeconds().ToString());
                return r;
            }
            var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            ok.Headers.Add("X-RateLimit-Limit", "5000");
            ok.Headers.Add("X-RateLimit-Remaining", "4999");
            return ok;
        });
        string? currentToken = null;
        var isoTracker = new GitHubRateLimit();
        var clockNow = now;
        using var isoClient = new HttpClient(new GitHubHttpHandler(authSwitchStub, () => currentToken, isoTracker, cache: null, clock: () => clockNow));
        await Assert.ThrowsAsync<GitHubRateLimitException>(() => isoClient.GetAsync("https://api.github.com/repos/a/b"));
        Assert.True(isoTracker.IsBlockedFor(authenticated: false, clockNow));
        Assert.False(isoTracker.IsBlockedFor(authenticated: true, clockNow));

        // Switching to a token bypasses the unauthenticated cooldown.
        currentToken = "ghp_0123456789abcdef0123456789abcdef";
        using (var authRes = await isoClient.GetAsync("https://api.github.com/repos/a/b"))
            Assert.Equal(HttpStatusCode.OK, authRes.StatusCode);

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
        Assert.Contains("Resource not accessible", await plainResponse.Content.ReadAsStringAsync());

        // Direct authenticated 401 throws HttpRequestException(Unauthorized), while unauthenticated 401 returns normally.
        var unauth401Stub = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        using var auth401Client = new HttpClient(new GitHubHttpHandler(unauth401Stub, () => "ghp_badtoken0123456789abcdef", new GitHubRateLimit(), cache: null, clock: () => now));
        var ex401 = await Assert.ThrowsAsync<HttpRequestException>(() => auth401Client.GetAsync("https://api.github.com/repos/a/b"));
        Assert.Equal(HttpStatusCode.Unauthorized, ex401.StatusCode);
        using var anon401Client = new HttpClient(new GitHubHttpHandler(unauth401Stub, () => null, new GitHubRateLimit(), cache: null, clock: () => now));
        using var anon401Res = await anon401Client.GetAsync("https://api.github.com/repos/a/b");
        Assert.Equal(HttpStatusCode.Unauthorized, anon401Res.StatusCode);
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

        // Once the clock advances past CacheMaxAgeKey, the handler revalidates over the network and refreshes FetchedUtc on 304.
        now = now.AddMinutes(11);
        using var staleReq = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/a/b/releases?per_page=100");
        staleReq.Options.Set(GitHubHttpHandler.CacheMaxAgeKey, TimeSpan.FromMinutes(10));
        using (var revalidated = await client.SendAsync(staleReq))
            Assert.Equal(HttpStatusCode.OK, revalidated.StatusCode);
        Assert.Equal(3, networkCalls);

        // BypassCacheKey skips max-age, conditional headers, AND disk cache writes.
        using var bypassReq = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/a/b/releases?per_page=100");
        bypassReq.Options.Set(GitHubHttpHandler.BypassCacheKey, true);
        using (var fourth = await client.SendAsync(bypassReq))
        {
            Assert.Equal(HttpStatusCode.OK, fourth.StatusCode);
            Assert.Empty(stub.Requests[^1].Headers.IfNoneMatch);
        }
        Assert.Equal(4, networkCalls);

        // Passing cache: null genuinely disables caching without writing or reading disk.
        var noCacheStub = new StubHandler(_ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"ok":true}""") };
            r.Headers.ETag = new EntityTagHeaderValue("\"nc1\"");
            return r;
        });
        using var noCacheClient = new HttpClient(new GitHubHttpHandler(noCacheStub, () => null, new GitHubRateLimit(), cache: null, clock: () => now));
        using (var nc1 = await noCacheClient.GetAsync("https://api.github.com/repos/a/nocache")) Assert.Equal(HttpStatusCode.OK, nc1.StatusCode);
        using (var nc2 = await noCacheClient.GetAsync("https://api.github.com/repos/a/nocache")) Assert.Equal(HttpStatusCode.OK, nc2.StatusCode);
        Assert.Empty(noCacheStub.Requests[^1].Headers.IfNoneMatch);

        // Authenticated private repo metadata is never persisted to disk cache.
        var privStub = new StubHandler(_ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":9,"private":true}""") };
            r.Headers.ETag = new EntityTagHeaderValue("\"priv\"");
            return r;
        });
        using var privClient = new HttpClient(new GitHubHttpHandler(privStub, () => "ghp_0123456789abcdef0123456789abcdef", new GitHubRateLimit(), cache, () => now));
        using (var pr = await privClient.GetAsync("https://api.github.com/repos/secret/repo")) Assert.Equal(HttpStatusCode.OK, pr.StatusCode);
        Assert.Null(cache.TryRead("https://api.github.com/repos/secret/repo"));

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
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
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

        // A /rate_limit check during an active secondary cooldown must NOT wipe the secondary cooldown.
        var rlStub = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($$"""{"resources":{"core":{"limit":5000,"remaining":4990,"reset":{{now.AddMinutes(40).ToUnixTimeSeconds()}} } } }"""),
        });
        using var rlClient = new HttpClient(new GitHubHttpHandler(rlStub, () => "ghp_0123456789abcdef0123456789abcdef", tracker, cache: null, clock: () => now));
        var rlCheck = await GitHubHttp.CheckRateLimitAsync(rlClient, authenticated: true, tracker);
        Assert.True(rlCheck.Ok);
        Assert.True(tracker.Current!.Secondary);
        Assert.True(tracker.Current.IsBlocked(now));

        // Secondary 403 without Retry-After uses short 60s backoff instead of the primary hourly X-RateLimit-Reset.
        var secNoRetryStub = new StubHandler(_ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"message":"You have exceeded a secondary rate limit."}""") };
            r.Headers.Add("X-RateLimit-Limit", "5000");
            r.Headers.Add("X-RateLimit-Remaining", "4980");
            r.Headers.Add("X-RateLimit-Reset", now.AddMinutes(55).ToUnixTimeSeconds().ToString());
            return r;
        });
        var secTracker = new GitHubRateLimit();
        using var secClient = new HttpClient(new GitHubHttpHandler(secNoRetryStub, () => "ghp_0123456789abcdef0123456789abcdef", secTracker, cache: null, clock: () => now));
        var secEx = await Assert.ThrowsAsync<GitHubRateLimitException>(() => secClient.GetAsync("https://api.github.com/repos/a/e"));
        Assert.True(secEx.Secondary);
        Assert.Equal(now.AddSeconds(60), secEx.ResetUtc);
        Assert.Equal(now.AddMinutes(55), secTracker.Current!.ResetUtc);
        Assert.Equal(4980, secTracker.Current.Remaining);

        // Stale observations from before tracker.Reset() (auth generation change) are discarded.
        long staleGen = secTracker.Generation;
        // Out-of-order shorter secondary cooldown must not shorten an existing longer secondary cooldown.
        var longerUntil = now.AddSeconds(180);
        secTracker.Record(5000, 4980, now.AddMinutes(55), longerUntil, authenticated: true, now, secondary: true, generation: staleGen);
        secTracker.Record(5000, 4980, now.AddMinutes(55), now.AddSeconds(30), authenticated: true, now, secondary: true, generation: staleGen);
        Assert.Equal(longerUntil, secTracker.Current!.BlockedUntilUtc);

        secTracker.Reset();
        secTracker.Record(60, 0, now.AddMinutes(30), now.AddMinutes(30), authenticated: false, now, secondary: false, generation: staleGen);
        Assert.Null(secTracker.Current);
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
            Assert.True(GitHubTokenStore.HasTokenFile);
            Assert.Equal(sample, GitHubTokenStore.ReadSaved());

            // On Windows, verify on-disk DPAPI encryption (never plaintext or PLAIN1:) and rejection of PLAIN1: files.
            string onDisk = File.ReadAllText(path);
            if (OperatingSystem.IsWindows())
            {
                Assert.StartsWith("DPAPI1:", onDisk);
                Assert.DoesNotContain(sample, onDisk);
                Assert.DoesNotContain(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(sample)), onDisk);
            }

            string redacted = DiagnosticReport.Redact($"failed with {sample} and ghp_ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789 WAYPOINT_GITHUB_TOKEN=custom_opaque_value_12345");
            Assert.DoesNotContain(sample, redacted);
            Assert.DoesNotContain("ghp_ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789", redacted);
            Assert.DoesNotContain("custom_opaque_value_12345", redacted);

            if (OperatingSystem.IsWindows())
            {
                File.WriteAllText(path, "PLAIN1:" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(sample)));
                Assert.Null(GitHubTokenStore.ReadSaved());
                Assert.False(GitHubTokenStore.HasSavedToken);
                Assert.True(GitHubTokenStore.HasTokenFile);
            }

            GitHubTokenStore.Clear();
            Assert.False(GitHubTokenStore.HasSavedToken);
            Assert.False(GitHubTokenStore.HasTokenFile);
            Assert.Null(GitHubTokenStore.ReadSaved());
        }
        finally
        {
            GitHubTokenStore.PathOverride = previousOverride;
        }
    }

    [Fact]
    public void Environment_token_capture_strips_process_env_and_release_parsers_guard_drafts_and_urls()
    {
        string? prevEnv = Environment.GetEnvironmentVariable(GitHubTokenStore.EnvironmentVariableName);
        try
        {
            GitHubTokenStore.ResetEnvironmentCaptureForTests();
            Environment.SetEnvironmentVariable(GitHubTokenStore.EnvironmentVariableName, "ghp_envtoken0123456789abcdefghij");
            GitHubTokenStore.CaptureEnvironmentToken();
            Assert.Null(Environment.GetEnvironmentVariable(GitHubTokenStore.EnvironmentVariableName));
            Assert.Equal("ghp_envtoken0123456789abcdefghij", GitHubTokenStore.ReadEnvironment());
        }
        finally
        {
            GitHubTokenStore.ResetEnvironmentCaptureForTests();
            Environment.SetEnvironmentVariable(GitHubTokenStore.EnvironmentVariableName, prevEnv);
        }

        // Maintainer PATs can see draft LocalExile releases with published_at: null; parser must skip them cleanly.
        var releases = LocalExileReleases.ParseReleases("""
            [
              {"tag_name":"v0.9.0-beta","draft":true,"published_at":null,"assets":[]},
              {"tag_name":"v0.8.0-beta","draft":false,"published_at":"2026-12-10T10:00:00Z","assets":[]}
            ]
            """);
        Assert.Equal("v0.8.0-beta", Assert.Single(releases).Tag);

        // Self-update download URLs must belong to LocalExile/Waypoint on github.com.
        Assert.True(Updates.IsTrustedDownloadUrl("https://github.com/LocalExile/Waypoint/releases/download/v1.0.0/Waypoint.exe"));
        Assert.False(Updates.IsTrustedDownloadUrl("https://evil.example/LocalExile/Waypoint/releases/download/v1.0.0/Waypoint.exe"));
        Assert.False(Updates.IsTrustedDownloadUrl("https://github.com/other/Waypoint/releases/download/v1.0.0/Waypoint.exe"));
        Assert.False(Updates.IsTrustedDownloadUrl("http://github.com/LocalExile/Waypoint/releases/download/v1.0.0/Waypoint.exe"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
