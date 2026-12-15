using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security;
using System.Text;
using LocalExile.Client.Waypoint;

namespace Launcher.Core.NativeMods;

/// <summary>Outcome of compiling and staging the LECE client half of a source mod under <c>Mods/Source/&lt;id&gt;/</c>.</summary>
public enum ClientBuildStatus
{
    /// <summary>The source mod does not declare <c>nativeClient</c> (server-only mod).</summary>
    NotDualSide,

    /// <summary>Client assembly (if declared) was compiled and the dual-side client package was staged for audit and deployment.</summary>
    Staged,

    /// <summary>Optional client half was skipped (e.g. LECE is not installed on disk, or <c>Client/</c> is a link).</summary>
    Skipped,

    /// <summary>Client half build failed (missing project, compiler/restore error, missing output assembly, or missing required LECE SDK).</summary>
    Failed,
}

/// <summary>Result of <see cref="NativeModsSourceBuilder.StageBuiltSourceClientAsync"/>. Dispose after deployment to clean temporary staging files.</summary>
public sealed record ClientSourceBuildResult(
    ClientBuildStatus Status,
    string ModId,
    string? StagedPackageDir,
    string? StagingWorkDir,
    string? Message,
    string? BuildOutput = null) : IDisposable
{
    public void Dispose()
    {
        if (string.IsNullOrWhiteSpace(StagingWorkDir)) return;
        try
        {
            if (Directory.Exists(StagingWorkDir))
                Directory.Delete(StagingWorkDir, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>
/// Compiles and stages the LECE client half of a source-installed dual-side mod (<c>Mods/Source/&lt;id&gt;/</c>)
/// against the locally installed <c>Client/nativemods-host/LocalExile.Client.Sdk.dll</c> (offline, without requiring
/// a separate LECE source checkout), producing a package directory ready for <see cref="NativeModsClientStore.AuditPackage"/>
/// and <see cref="NativeModsClientStore.DeployClientHalf"/>.
/// </summary>
public static class NativeModsSourceBuilder
{
    public const string SdkPackageId = "LocalExile.Client.Sdk";
    public const string SdkAssemblyFileName = "LocalExile.Client.Sdk.dll";
    public const string SdkXmlDocFileName = "LocalExile.Client.Sdk.xml";

    /// <summary>Returns the path to the installed LECE Client SDK assembly inside <c>Client/nativemods-host/</c>.</summary>
    public static string GetSdkAssemblyPath(string root) =>
        Path.Combine(WaypointExtenderManager.GetManagedHostDir(root), SdkAssemblyFileName);

    /// <summary>
    /// Resolves the SemVer version of the installed LECE Client SDK in <paramref name="root"/>,
    /// preferring <c>.extender-state.json</c> and falling back to <c>LocalExile.Client.Sdk.dll</c> assembly metadata.
    /// </summary>
    public static string ResolveInstalledSdkVersion(string root)
    {
        string? rawState = WaypointExtenderManager.ReadState(root)?.ExtenderVersion;
        if (!string.IsNullOrWhiteSpace(rawState)
            && !rawState.Equals("local", StringComparison.OrdinalIgnoreCase)
            && SemVer.TryParse(rawState, out var stateVer))
        {
            return stateVer.ToString();
        }

        string sdkDll = GetSdkAssemblyPath(root);
        if (File.Exists(sdkDll) && ModCatalog.Physical(sdkDll))
        {
            try
            {
                var info = FileVersionInfo.GetVersionInfo(sdkDll);
                foreach (string? candidate in new[] { info.ProductVersion, info.FileVersion })
                {
                    if (string.IsNullOrWhiteSpace(candidate)) continue;
                    string cleaned = candidate.Split('+', 2)[0].Trim();
                    if (SemVer.TryParse(cleaned, out var parsed))
                        return parsed.ToString();
                }

                if (AssemblyName.GetAssemblyName(sdkDll).Version is { } asmVer)
                    return $"{asmVer.Major}.{asmVer.Minor}.{Math.Max(0, asmVer.Build)}";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException) { }
        }

        return "1.0.0";
    }

    /// <summary>
    /// Creates a minimal local <c>LocalExile.Client.Sdk.&lt;version&gt;.nupkg</c> inside <paramref name="feedDir"/>
    /// wrapping <paramref name="sdkDllPath"/> (and its XML doc file if present) so <c>Client/*.csproj</c> builds offline
    /// against the exact installed LECE runtime SDK.
    /// </summary>
    public static string CreateSdkFeedPackage(string sdkDllPath, string version, string feedDir)
    {
        if (!File.Exists(sdkDllPath) || !ModCatalog.Physical(sdkDllPath))
            throw new FileNotFoundException("Installed LECE Client SDK assembly not found.", sdkDllPath);
        if (!SemVer.TryParse(version, out var parsedVer))
            throw new ArgumentException($"Invalid SDK SemVer version '{version}'.", nameof(version));

        string normalizedVersion = parsedVer.ToString();
        Directory.CreateDirectory(feedDir);
        string nupkgPath = Path.Combine(feedDir, $"{SdkPackageId}.{normalizedVersion}.nupkg");
        if (File.Exists(nupkgPath)) File.Delete(nupkgPath);

        string escapedVersion = SecurityElement.Escape(normalizedVersion) ?? normalizedVersion;
        string nuspec = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <package xmlns="http://schemas.microsoft.com/packaging/2012/06/nuspec.xsd">
              <metadata>
                <id>{SdkPackageId}</id>
                <version>{escapedVersion}</version>
                <authors>LocalExile Contributors</authors>
                <description>LocalExile Client Extender SDK</description>
                <dependencies>
                  <group targetFramework="net10.0" />
                </dependencies>
              </metadata>
            </package>
            """;

        using (var archive = ZipFile.Open(nupkgPath, ZipArchiveMode.Create))
        {
            var nuspecEntry = archive.CreateEntry($"{SdkPackageId}.nuspec", CompressionLevel.Fastest);
            using (var stream = nuspecEntry.Open())
            using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                writer.Write(nuspec);

            archive.CreateEntryFromFile(sdkDllPath, $"lib/net10.0/{SdkAssemblyFileName}", CompressionLevel.Fastest);

            string xmlPath = Path.Combine(Path.GetDirectoryName(sdkDllPath) ?? "", SdkXmlDocFileName);
            if (File.Exists(xmlPath) && ModCatalog.Physical(xmlPath))
                archive.CreateEntryFromFile(xmlPath, $"lib/net10.0/{SdkXmlDocFileName}", CompressionLevel.Fastest);
        }

        return nupkgPath;
    }

    /// <summary>Finds the single <c>Client/*.csproj</c> inside a source mod folder, or null when none exists.</summary>
    public static (string? ProjectPath, string? Error) FindClientProject(string sourceDir)
    {
        if (!Directory.Exists(sourceDir) || !ModCatalog.Physical(sourceDir))
            return (null, null);

        string? clientDir = Path.Combine(sourceDir, "Client");
        if (!Directory.Exists(clientDir))
        {
            clientDir = Directory.EnumerateDirectories(sourceDir)
                .FirstOrDefault(d => Path.GetFileName(d).Equals("Client", StringComparison.OrdinalIgnoreCase));
        }

        if (clientDir is null || !Directory.Exists(clientDir))
            return (null, null);
        if (!ModCatalog.Physical(clientDir))
            return (null, L.Text("Redirected mod paths are not supported."));

        string[] projects = Directory.EnumerateFiles(clientDir, "*.csproj", SearchOption.TopDirectoryOnly)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (projects.Length == 0) return (null, null);
        if (projects.Length > 1)
            return (null, L.Text("Multiple client projects found in {0}.", Path.GetRelativePath(sourceDir, clientDir)));
        if (!ModCatalog.Physical(projects[0]))
            return (null, L.Text("Redirected mod paths are not supported."));

        return (projects[0], null);
    }

    /// <summary>
    /// Compiles (when <c>nativeClient.assembly</c> is declared) and stages a source mod's LECE client half into a
    /// temporary package directory suitable for <see cref="NativeModsClientStore.AuditPackage"/> and
    /// <see cref="NativeModsClientStore.DeployClientHalf"/>.
    /// </summary>
    public static async Task<ClientSourceBuildResult> StageBuiltSourceClientAsync(
        string root,
        string modId,
        string? sourceDirOverride = null,
        Func<string, IReadOnlyList<string>, CancellationToken, Task<(int ExitCode, string Output)>>? runDotnet = null,
        CancellationToken stop = default)
    {
        if (!ModCatalog.ValidId(modId))
            return new(ClientBuildStatus.Failed, modId, null, null, L.Text("{0} is not a mod id Waypoint can use", modId));

        string sourceDir = string.IsNullOrWhiteSpace(sourceDirOverride)
            ? Path.Combine(root, "Mods", "Source", modId)
            : sourceDirOverride;
        if (!Directory.Exists(sourceDir) || !ModCatalog.Physical(sourceDir))
            return new(ClientBuildStatus.NotDualSide, modId, null, null, null);

        string manifestPath = Path.Combine(sourceDir, "mod.json");
        if (!File.Exists(manifestPath) || !ModCatalog.Physical(manifestPath))
            return new(ClientBuildStatus.NotDualSide, modId, null, null, null);

        DualModManifest manifest;
        try
        {
            manifest = DualModManifest.LoadFromFile(manifestPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            return new(ClientBuildStatus.Failed, modId, null, null, L.Text("Could not read mod.json for {0}: {1}", modId, ex.Message));
        }

        if (manifest.NativeClient is not { } nc)
            return new(ClientBuildStatus.NotDualSide, manifest.Id, null, null, null);

        if (ClientVersions.Layout(root) == ClientLayout.Link)
        {
            return nc.Required
                ? new(ClientBuildStatus.Failed, manifest.Id, null, null, L.Text("Cannot modify LECE in a linked Client folder."))
                : new(ClientBuildStatus.Skipped, manifest.Id, null, null, L.Text("Skipped LECE client half for {0}: Client folder is a link.", manifest.DisplayName));
        }

        string? clientProject = null;
        string? prebuiltAssembly = null;
        if (!string.IsNullOrWhiteSpace(nc.Assembly))
        {
            if (!DualModManifest.IsSafeAssemblyFileName(nc.Assembly))
                return new(ClientBuildStatus.Failed, manifest.Id, null, null, L.Text("Invalid client assembly name '{0}' in {1}.", nc.Assembly, manifest.DisplayName));

            var (proj, projError) = FindClientProject(sourceDir);
            if (projError is not null)
                return new(ClientBuildStatus.Failed, manifest.Id, null, null, projError);

            clientProject = proj;
            if (clientProject is null)
            {
                string rootAsm = Path.Combine(sourceDir, nc.Assembly);
                string nestedAsm = Path.Combine(sourceDir, "Client", nc.Assembly);
                prebuiltAssembly = File.Exists(rootAsm) && ModCatalog.Physical(rootAsm) ? rootAsm
                    : File.Exists(nestedAsm) && ModCatalog.Physical(nestedAsm) ? nestedAsm : null;
                if (prebuiltAssembly is null)
                {
                    return new(ClientBuildStatus.Failed, manifest.Id, null, null,
                        L.Text("{0} declares client assembly {1}, but no client project was found in Mods/Source/{2}/Client.",
                            manifest.DisplayName, nc.Assembly, manifest.Id));
                }
            }
        }

        string sdkDll = GetSdkAssemblyPath(root);
        if (clientProject is not null && (!File.Exists(sdkDll) || !ModCatalog.Physical(sdkDll)))
        {
            return nc.Required
                ? new(ClientBuildStatus.Failed, manifest.Id, null, null,
                    L.Text("{0} requires LECE (LocalExile Client Extender) to build its client half. Install LECE in Settings first.", manifest.DisplayName))
                : new(ClientBuildStatus.Skipped, manifest.Id, null, null,
                    L.Text("Built server half of {0}; LECE client half was skipped because LECE is not installed.", manifest.DisplayName));
        }

        string workDir = Path.Combine(ModRepository.DownloadsFolder, "lece-build-" + Guid.NewGuid().ToString("N"));
        string pkgDir = Path.Combine(workDir, "pkg");
        Directory.CreateDirectory(pkgDir);

        try
        {
            string? compiledAssembly = prebuiltAssembly;
            string? buildOutput = null;

            if (clientProject is not null)
            {
                string feedDir = Path.Combine(workDir, "feed");
                string packagesDir = Path.Combine(workDir, "packages");
                string objDir = Path.Combine(workDir, "obj");
                string outDir = Path.Combine(workDir, "out");
                string noNativeModsDir = Path.Combine(workDir, "no-native-mods");
                Directory.CreateDirectory(packagesDir);
                Directory.CreateDirectory(objDir);
                Directory.CreateDirectory(outDir);

                string sdkVersion = ResolveInstalledSdkVersion(root);
                CreateSdkFeedPackage(sdkDll, sdkVersion, feedDir);

                var args = new List<string>
                {
                    "build",
                    clientProject,
                    "-c", "Release",
                    "--nologo",
                    "-v", "minimal",
                    $"-p:NativeModsRoot={MsBuildDir(noNativeModsDir)}",
                    $"-p:ClientSdkFeed={MsBuildPath(feedDir)}",
                    $"-p:RestoreAdditionalProjectSources={MsBuildPath(feedDir)}",
                    $"-p:RestorePackagesPath={MsBuildPath(packagesDir)}",
                    "-p:RestoreIgnoreFailedSources=true",
                    "-p:NoWarn=NU1603",
                    $"-p:BaseIntermediateOutputPath={MsBuildDir(objDir)}",
                    $"-p:MSBuildProjectExtensionsPath={MsBuildDir(objDir)}",
                    $"-p:ModClientOutput={MsBuildDir(outDir)}",
                };

                string projDir = Path.GetDirectoryName(clientProject) ?? sourceDir;
                var (exitCode, output) = runDotnet is not null
                    ? await runDotnet(projDir, args, stop)
                    : await RunDotnetAsync(projDir, args, stop);
                buildOutput = output;

                if (exitCode != 0)
                {
                    TryDelete(workDir);
                    return new(ClientBuildStatus.Failed, manifest.Id, null, null,
                        L.Text("Failed to build LECE client half for {0}.", manifest.DisplayName),
                        buildOutput);
                }

                string expectedOut = Path.Combine(outDir, nc.Assembly!);
                string fallbackBin = Path.Combine(projDir, "bin", "Release", nc.Assembly!);
                string fallbackTfmBin = Path.Combine(projDir, "bin", "Release", "net10.0", nc.Assembly!);
                compiledAssembly = File.Exists(expectedOut) ? expectedOut
                    : File.Exists(fallbackBin) ? fallbackBin
                    : File.Exists(fallbackTfmBin) ? fallbackTfmBin : null;

                if (compiledAssembly is null)
                {
                    TryDelete(workDir);
                    return new(ClientBuildStatus.Failed, manifest.Id, null, null,
                        L.Text("Build of {0}'s LECE client project did not produce {1}.", manifest.DisplayName, nc.Assembly!),
                        buildOutput);
                }
            }

            // Stage unified mod.json, compiled client assembly, and client payloadDir/bundle into pkgDir.
            File.Copy(manifestPath, Path.Combine(pkgDir, "mod.json"), overwrite: true);

            if (compiledAssembly is not null && !string.IsNullOrWhiteSpace(nc.Assembly))
                File.Copy(compiledAssembly, Path.Combine(pkgDir, nc.Assembly), overwrite: true);

            string payloadDirRel = string.IsNullOrWhiteSpace(nc.PayloadDir) ? "client" : nc.PayloadDir;
            if (DualModPackageValidator.IsSafeRelativeVirtualPath(payloadDirRel))
            {
                string srcPayloadDir = Path.Combine(sourceDir, Path.Combine(payloadDirRel.Replace('\\', '/').Split('/')));
                if (Directory.Exists(srcPayloadDir)
                    && ModCatalog.Physical(srcPayloadDir)
                    && !IsClientProjectDirectory(srcPayloadDir, clientProject))
                {
                    string dstPayloadDir = Path.Combine(pkgDir, Path.Combine(payloadDirRel.Replace('\\', '/').Split('/')));
                    CopyPayloadDirectory(srcPayloadDir, dstPayloadDir);
                }
            }

            if (!string.IsNullOrWhiteSpace(nc.BundleFile) && DualModPackageValidator.IsSafeRelativeVirtualPath(nc.BundleFile))
            {
                string srcBundle = Path.Combine(sourceDir, Path.Combine(nc.BundleFile.Replace('\\', '/').Split('/')));
                if (File.Exists(srcBundle) && ModCatalog.Physical(srcBundle))
                {
                    string dstBundle = Path.Combine(pkgDir, Path.Combine(nc.BundleFile.Replace('\\', '/').Split('/')));
                    Directory.CreateDirectory(Path.GetDirectoryName(dstBundle)!);
                    File.Copy(srcBundle, dstBundle, overwrite: true);
                    string srcManifest = Path.Combine(sourceDir, "manifest.json");
                    if (File.Exists(srcManifest) && ModCatalog.Physical(srcManifest))
                        File.Copy(srcManifest, Path.Combine(pkgDir, "manifest.json"), overwrite: true);
                }
            }

            return new(ClientBuildStatus.Staged, manifest.Id, pkgDir, workDir, null, buildOutput);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            TryDelete(workDir);
            return new(ClientBuildStatus.Failed, manifest.Id, null, null,
                L.Text("Failed to build LECE client half for {0}: {1}", manifest.DisplayName, ex.Message));
        }
    }

    // On Windows, default payloadDir "client" resolves to the C# "Client/" project folder; never treat a .csproj directory as raw client assets.
    private static bool IsClientProjectDirectory(string candidateDir, string? clientProjectPath)
    {
        if (clientProjectPath is not null)
        {
            string? projDir = Path.GetDirectoryName(clientProjectPath);
            if (projDir is not null && Path.GetFullPath(candidateDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Equals(Path.GetFullPath(projDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return Directory.EnumerateFiles(candidateDir, "*.csproj", SearchOption.TopDirectoryOnly).Any();
    }

    private static void CopyPayloadDirectory(string sourceDir, string destinationDir)
    {
        foreach (string file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(sourceDir, file);
            string[] parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (parts.Any(p => p is "bin" or "obj" or ".git" or ".vs")) continue;
            if (!ModCatalog.Physical(file))
                throw new InvalidDataException(L.Text("{0} is a link; nothing was installed", rel));

            string dest = Path.Combine(destinationDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
        }
    }

    private static string MsBuildPath(string path) =>
        Path.GetFullPath(path).Replace('\\', '/').TrimEnd('/');

    private static string MsBuildDir(string path) =>
        MsBuildPath(path) + "/";

    private static async Task<(int ExitCode, string Output)> RunDotnetAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        CancellationToken stop)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment.Remove(GitHubTokenStore.EnvironmentVariableName);
        foreach (string arg in arguments)
            psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Could not start dotnet.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync(stop);
        var stderrTask = process.StandardError.ReadToEndAsync(stop);
        await process.WaitForExitAsync(stop);
        string stdout = await stdoutTask;
        string stderr = await stderrTask;
        string combined = string.IsNullOrWhiteSpace(stderr)
            ? stdout.Trim()
            : string.IsNullOrWhiteSpace(stdout)
                ? stderr.Trim()
                : stdout.TrimEnd() + "\n" + stderr.Trim();
        return (process.ExitCode, combined);
    }

    private static void TryDelete(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
