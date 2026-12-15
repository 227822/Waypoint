using System.Diagnostics;

namespace Waypoint;

enum LiveMode { All, Servers, Client, Restart, Stop, StopServers }

/// <summary>One run of scripts/dev/live.ps1. The launcher never starts a server or the client itself: every button is a
/// live.ps1 switch (Agents/GettingStarted.md, "Play"), so the script's checks and the patching-server argument apply.</summary>
/// <param name="NoHotReload">Starts the built Gateway instead of running it under `dotnet watch` on an older checkout
/// whose live.ps1 still has -NoHotReload (<see cref="Repo.HasServerHotReload"/>).</param>
sealed record LiveRequest(LiveMode Mode, string? Server = null, bool Walkmaps = false, bool NoBuild = false, bool NoExtract = false,
    bool NoHotReload = false)
{
    public static readonly string[] Servers = ["Gateway", "Auth", "Patch"];

    /// <summary>A restart of Auth or Patch leaves the running Gateway as it is.</summary>
    public bool StartsGateway => Mode is LiveMode.All or LiveMode.Servers || this is { Mode: LiveMode.Restart, Server: "Gateway" };

    /// <summary>Whether this run starts the game client.</summary>
    public bool LaunchesClient => Mode is LiveMode.All or LiveMode.Client;

    /// <summary>What the run changes in the environment it inherits. The network mode is the game's own setting: the Gateway
    /// serves whichever the client picks (LocalExile #684), so a run sets nothing for it.</summary>
    public IReadOnlyDictionary<string, string?>? Variables() =>
        Mode == LiveMode.Client ? Scripts.ClientOnlyEnvironment : null;

    /// <summary>The script's switches. -ClientOnly takes only -Walkmaps (the recorder beside the new client; a checkout's
    /// live.ps1 older than that refuses it, so the caller leaves it out there, <see cref="Repo.ClientOnlyTakesWalkmaps"/>)
    /// and skips the rest; -Stop takes only -Only. -NoHotReload is passed only when <paramref name="supportsNoHotReload"/>
    /// is true (current LocalExile's live.ps1 removed it).</summary>
    public IReadOnlyList<string> Arguments(bool supportsNoHotReload = true)
    {
        var args = new List<string>();
        switch (Mode)
        {
            case LiveMode.Client: return Walkmaps ? ["-ClientOnly", "-Walkmaps"] : ["-ClientOnly"];
            case LiveMode.Stop:
                args.Add("-Stop");
                if (Server is not null) args.AddRange(["-Only", CheckedServer]);
                return args;
            case LiveMode.StopServers: return ["-Stop", "-NoClient"];
            case LiveMode.Servers: args.Add("-NoClient"); break;
            case LiveMode.Restart: args.AddRange(["-Only", CheckedServer]); break;
        }
        if (Walkmaps) args.Add("-Walkmaps");
        if (NoBuild) args.Add("-NoBuild");
        if (NoExtract) args.Add("-NoExtract");
        // Only where a Gateway starts and the checkout's live.ps1 declares -NoHotReload.
        if (supportsNoHotReload && NoHotReload && (Mode != LiveMode.Restart || Server == "Gateway")) args.Add("-NoHotReload");
        return args;
    }

    string CheckedServer => Servers.Contains(Server) ? Server! : throw new ArgumentException($"not a live.ps1 server: {Server}");

    public string Describe() => $"live.ps1 {string.Join(' ', Arguments())}".TrimEnd();
}

/// <summary>Runs a PowerShell script of the repository and streams its output lines.</summary>
static class Scripts
{
    /// <summary>Runs <paramref name="script"/> with Windows PowerShell (the version live.ps1 is written for) and returns its
    /// exit code. Completion is the process's exit, not the end of its output: a server started by the script could still
    /// hold the pipe (live.ps1 starts them without inherited handles, and MSBuild's reused nodes are turned off here, the
    /// fix GettingStarted's troubleshooting names).</summary>
    public static async Task<int> RunAsync(string script, IReadOnlyList<string> arguments, Action<string> output,
        IReadOnlyDictionary<string, string?>? environment = null)
    {
#if WINDOWS
        var info = new ProcessStartInfo("powershell.exe")
#else
        var info = new ProcessStartInfo(Platform.PowerShell)
#endif
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Environment.CurrentDirectory,
        };
        foreach (string a in (string[])["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script]) info.ArgumentList.Add(a);
        foreach (string a in arguments) info.ArgumentList.Add(a);
        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        info.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        info.Environment.Remove(GitHubTokenStore.EnvironmentVariableName);
        if (environment is not null)
            foreach (var (key, value) in environment)
            {
                if (value is null) info.Environment.Remove(key);
                else info.Environment[key] = value;
            }

        using var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        var exited = new TaskCompletionSource();
        var outDone = new TaskCompletionSource();
        var errDone = new TaskCompletionSource();
        process.Exited += (_, _) => exited.TrySetResult();
        process.OutputDataReceived += (_, e) => { if (e.Data is null) outDone.TrySetResult(); else output(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is null) errDone.TrySetResult(); else output(e.Data); };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        await exited.Task;
        // The last lines, unless a child still holds the pipe.
        await Task.WhenAny(Task.WhenAll(outDone.Task, errDone.Task), Task.Delay(1000));
        return process.ExitCode;
    }

    public static async Task<int> RunAsync(LiveRequest request, Action<string> output, IReadOnlyDictionary<string, string?>? extraEnvironment = null)
    {
        string checkout = Environment.CurrentDirectory;
        string? hncFailure = null;
        int refused = 0;
        void Line(string line)
        {
            if (ClientExtractionFailure.IsHncFailure(line))
                Interlocked.CompareExchange(ref hncFailure, line, null);
            if (ClientExtractionFailure.IsBuildRefusal(line)) Interlocked.Exchange(ref refused, 1);
            output(line);
        }
        var environment = NativeModsLaunch.MergeEnvironment(request.Variables(), extraEnvironment);
        int code = await RunAsync(Repo.LiveEntry, request.Arguments(Repo.HasServerHotReload()), Line, environment);
        if (code != 0 && hncFailure is { } failure) output(ClientExtractionFailure.Describe(checkout, failure));
        // LocalExile's refusal ends in a stack trace: the last line says it in plain words.
        if (code != 0 && refused != 0) output(ClientExtractionFailure.Refused);
        return code;
    }

    /// <summary>What the control bridge sets for -ClientOnly (client_control.py, open): an unreachable proxy, so a client
    /// that tried the official services anyway gets nowhere, and no redirected client configuration.</summary>
    internal static readonly Dictionary<string, string?> ClientOnlyEnvironment = new()
    {
        ["HTTP_PROXY"] = "http://127.0.0.1:1",
        ["HTTPS_PROXY"] = "http://127.0.0.1:1",
        ["ALL_PROXY"] = "http://127.0.0.1:1",
        ["NO_PROXY"] = "localhost,127.0.0.1,::1",
        ["GGG_CONFIG_FILE_NAME"] = null,
    };
}
