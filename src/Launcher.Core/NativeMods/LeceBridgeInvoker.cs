using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalExile.Client.Waypoint;

namespace Launcher.Core.NativeMods;

internal enum LeceBridgeAvailability { Available, NotInstalled, LegacyExtender, LinkedClient, LoadFailed }
internal enum CacheBridgeProbe { Present, Absent, InspectionFailed }

internal sealed record BridgeRequest(
    string Action,
    string RootDirectory,
    string ClientDirectory,
    string ModsDirectory,
    string StockClientDirectory,
    IReadOnlyList<string> EnabledModIds,
    bool IncludeStandaloneMods = true,
    string? PackageDirectory = null,
    string? ServerExportDirectory = null);

internal sealed record BridgeDiagnostic(string Severity, string Code, string Message, string? Path = null);
internal sealed record BridgeConflict(string Code, string Kind, string ModA, string ModB, string Resource, string Message);

internal sealed record BridgeResponse
{
    [JsonIgnore] public LeceBridgeAvailability Availability { get; init; } = LeceBridgeAvailability.Available;
    public required bool Ok { get; init; }
    public string? Error { get; init; }
    public bool Rebuilt { get; init; }
    public bool Cleaned { get; init; }
    public bool IsCurrent { get; init; }
    public bool MergedCachePresent { get; init; }
    public bool HasMergedContent { get; init; }
    public string? StockDatSourceKind { get; init; }
    public string? MergedCacheDirectory { get; init; }
    public string? ContentRowMapDigest { get; init; }
    public string? GameplayDigest { get; init; }
    public string? CosmeticDigest { get; init; }
    public string? AreaRowsDigest { get; init; }
    public IReadOnlyList<string> IncludedMods { get; init; } = [];
    public IReadOnlyList<string> MergedTables { get; init; } = [];
    public IReadOnlyList<string> GeneratedOverlays { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public IReadOnlyList<BridgeDiagnostic> Diagnostics { get; init; } = [];
    public IReadOnlyList<BridgeConflict> Conflicts { get; init; } = [];
}

/// <summary>Only strings cross the boundary between Waypoint and the installed LECE version.</summary>
internal sealed class LeceBridgeInvoker
{
    internal const string FileName = "LocalExile.Client.Waypoint.dll";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        RespectNullableAnnotations = true,
    };

    private readonly string _path;
    private readonly BridgeRequest _request;

    internal LeceBridgeInvoker(string root, IReadOnlyList<string> enabledModIds,
        string? stockClientDirectory = null, string? bridgePath = null)
    {
        root = Path.GetFullPath(root);
        string client = WaypointExtenderManager.GetClientDir(root);
        _path = bridgePath is null
            ? Path.Combine(WaypointExtenderManager.GetManagedHostDir(root), FileName)
            : Path.GetFullPath(bridgePath);
        _request = new("", root, client, WaypointModInstaller.GetClientModsRoot(root),
            Path.GetFullPath(stockClientDirectory ?? client), enabledModIds);
    }

    internal BridgeResponse ValidatePackage(string package) =>
        Invoke(_request with { Action = "validate-package", PackageDirectory = Path.GetFullPath(package) });

    internal BridgeResponse CheckCache() => Invoke(_request with { Action = "check-cache" });
    internal BridgeResponse RebuildCache() => Invoke(_request with { Action = "rebuild-cache" });
    internal BridgeResponse CleanCache() => Invoke(_request with { Action = "clean-cache" });

    private static BridgeResponse Legacy() => new()
    {
        Ok = false,
        Availability = LeceBridgeAvailability.LegacyExtender,
        Error = L.Text("Update LECE in Settings to validate client mods and build their game data."),
    };

    internal static bool IsLinkedClient(string root) =>
        ClientVersions.Layout(root) == ClientLayout.Link
        || !DualModPackageValidator.IsPhysicalPath(WaypointExtenderManager.GetClientDir(root))
        || !DualModPackageValidator.IsPhysicalPath(WaypointModInstaller.GetClientModsRoot(root));

    internal static BridgeResponse LinkedClient() => new()
    {
        Ok = false,
        Availability = LeceBridgeAvailability.LinkedClient,
        Error = L.Text("Cannot modify LECE in a linked Client folder."),
    };

    // Older distributions shipped the same DLL without the bridge. Inspect the exact
    // entry point used by Invoke without calling it or locking files during an upgrade.
    private static MethodInfo? EntryPoint(Assembly assembly)
    {
        var type = assembly.GetType("LocalExile.Client.Waypoint.LeceCacheBridge");
        var method = type?.GetMethod("InvokeJson", BindingFlags.Public | BindingFlags.Static, [typeof(string)]);
        return method?.ReturnType == typeof(string) && !method.ContainsGenericParameters ? method : null;
    }

    internal static (CacheBridgeProbe Status, string? Error) ProbeCacheBridge(string hostDirectory)
    {
        string path = Path.GetFullPath(Path.Combine(hostDirectory, FileName));
        if (!DualModPackageValidator.IsPhysicalPath(path))
            return (CacheBridgeProbe.InspectionFailed, L.Text("Cannot modify LECE in a linked Client folder."));
        if (!File.Exists(path))
            return (CacheBridgeProbe.Absent, null);
        BridgeContext? context = null;
        try
        {
            context = new BridgeContext(path, new AssemblyDependencyResolver(path));
            return EntryPoint(context.ReadAssembly(path)) is not null
                ? (CacheBridgeProbe.Present, null)
                : (CacheBridgeProbe.Absent, null);
        }
        catch (Exception ex)
        {
            // Keep transient read/load errors distinct from a confirmed legacy assembly.
            return (CacheBridgeProbe.InspectionFailed, ex.GetBaseException().Message);
        }
        finally
        {
            context?.Unload();
        }
    }

    internal static bool HasCacheBridge(string hostDirectory) =>
        ProbeCacheBridge(hostDirectory).Status == CacheBridgeProbe.Present;

    private BridgeResponse Invoke(BridgeRequest request)
    {
        if (IsLinkedClient(request.RootDirectory) || !DualModPackageValidator.IsPhysicalPath(_path))
            return LinkedClient();

        if (!File.Exists(_path))
        {
            if (File.Exists(Path.Combine(Path.GetDirectoryName(_path)!, "LocalExile.Client.Host.dll")))
                return Legacy();
            return new()
            {
                Ok = false,
                Availability = LeceBridgeAvailability.NotInstalled,
                Error = L.Text("Install LECE in Settings to validate client mods and build their game data."),
            };
        }

        BridgeContext? context = null;
        try
        {
            context = new BridgeContext(_path, new AssemblyDependencyResolver(_path));
            var method = EntryPoint(context.ReadAssembly(_path));
            if (method is null)
                return Legacy();

            string json = JsonSerializer.Serialize(request, Json);
            string? result = (string?)method.Invoke(null, [json]);
            var response = JsonSerializer.Deserialize<BridgeResponse>(result ?? "", Json);
            if (response is null
                || response.IncludedMods.Any(m => m is null)
                || response.MergedTables.Any(t => t is null)
                || response.GeneratedOverlays.Any(o => o is null)
                || response.Warnings.Any(w => w is null)
                || response.Diagnostics.Any(d => d is null || d.Severity is null || d.Code is null || d.Message is null)
                || response.Conflicts.Any(c => c is null || c.Code is null || c.Kind is null || c.ModA is null || c.ModB is null || c.Resource is null || c.Message is null))
                throw new JsonException("Invalid LECE response.");
            return response;
        }
        catch (Exception ex)
        {
            return new()
            {
                Ok = false,
                Availability = LeceBridgeAvailability.LoadFailed,
                Error = L.Text("LECE could not process the client mods. {0}", ex.GetBaseException().Message),
            };
        }
        finally
        {
            context?.Unload();
        }
    }

    private sealed class BridgeContext(string path, AssemblyDependencyResolver resolver) : AssemblyLoadContext(isCollectible: true)
    {
        private readonly string _directory = Path.GetDirectoryName(path)!;

        // Unload is asynchronous. Reading from streams releases the Windows file handles immediately,
        // so the same launcher process can replace the host before the next collection.
        internal Assembly ReadAssembly(string file)
        {
            using var stream = File.OpenRead(file);
            return LoadFromStream(stream);
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName) =>
            resolver.ResolveUnmanagedDllToPath(unmanagedDllName) is { } file
                ? LoadUnmanagedDllFromPath(file)
                : IntPtr.Zero;

        private static bool IsSharedRuntimeAssembly(string name) =>
            name is "System" or "mscorlib" or "netstandard" or "WindowsBase"
                or "Microsoft.CSharp" or "Microsoft.VisualBasic" or "Microsoft.VisualBasic.Core"
            || name.StartsWith("System.", StringComparison.Ordinal)
            || name.StartsWith("Microsoft.Win32.", StringComparison.Ordinal);

        protected override Assembly? Load(AssemblyName name)
        {
            // Self-contained host bundles include their own framework. Share the launcher's runtime.
            if (name.Name is not { } simple
                || IsSharedRuntimeAssembly(simple)
                || simple is "." or ".."
                || simple.IndexOfAny(['/', '\\', ':']) >= 0)
                return null;

            // Some distributions include only the host's deps.json, not the bridge's.
            if (resolver.ResolveAssemblyToPath(name) is { } resolved)
                return File.Exists(resolved) && DualModPackageValidator.IsPhysicalPath(resolved) ? ReadAssembly(resolved) : null;

            string sibling = Path.Combine(_directory, simple + ".dll");
            return File.Exists(sibling) && DualModPackageValidator.IsPhysicalPath(sibling) ? ReadAssembly(sibling) : null;
        }
    }
}
