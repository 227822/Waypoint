using System.Runtime.Loader;
using System.Text.Json;

namespace LocalExile.Client.Waypoint;

// Copy the test assembly to a disposable host. The invoker must load a fresh copy, not bind
// to the test runner's default context. Files communicate across that isolation boundary.
public static class LeceCacheBridge
{
    public static string Install(string root)
    {
        string host = Directory.CreateDirectory(WaypointExtenderManager.GetManagedHostDir(root)).FullName;
        string path = Path.Combine(host, "LocalExile.Client.Waypoint.dll");
        File.Copy(typeof(LeceCacheBridge).Assembly.Location, path, overwrite: true);
        return path;
    }

    public static string InvokeJson(string requestJson)
    {
        var context = AssemblyLoadContext.GetLoadContext(typeof(LeceCacheBridge).Assembly)!;
        if (!context.IsCollectible) throw new InvalidOperationException("Expected an isolated bridge.");
        using var doc = JsonDocument.Parse(requestJson);
        var request = doc.RootElement;
        string root = request.GetProperty("rootDirectory").GetString()!;
        string action = request.GetProperty("action").GetString()!;
        string cache = Path.Combine(request.GetProperty("modsDirectory").GetString()!, ".merged-cache");
        string map = Path.Combine(cache, "content-row-map.json");
        string ids = request.GetProperty("enabledModIds").GetRawText();
        File.AppendAllText(Path.Combine(root, "requests.jsonl"), requestJson + "\n");
        context.Unloading += _ =>
        {
            try { if (Directory.Exists(root)) File.AppendAllText(Path.Combine(root, "unloads"), action + "\n"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        };
        string responsePath = Path.Combine(root, action + ".response");
        if (File.Exists(responsePath))
        {
            string response = File.ReadAllText(responsePath);
            if (response == "throw") throw new InvalidOperationException("Synthetic LECE failure");
            return response;
        }

        switch (action)
        {
            case "validate-package":
                return """{"ok":true}""";
            case "check-cache":
                bool current = File.Exists(map) && File.ReadAllText(map) == ids;
                return JsonSerializer.Serialize(new { ok = true, isCurrent = current, hasMergedContent = true });
            case "rebuild-cache":
                Directory.CreateDirectory(cache);
                File.WriteAllText(map, ids);
                return $$"""{"ok":true,"rebuilt":true,"contentRowMapDigest":"digest","includedMods":{{ids}},"mergedTables":["Example"]}""";
            case "clean-cache":
                if (Directory.Exists(cache)) Directory.Delete(cache, true);
                return """{"ok":true,"cleaned":true}""";
            default:
                throw new InvalidOperationException(action);
        }
    }
}
