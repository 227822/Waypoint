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
        string modsDir = request.GetProperty("modsDirectory").GetString()!;
        string cache = Path.Combine(modsDir, ".merged-cache");
        string map = Path.Combine(cache, "content-row-map.json");
        string ids = request.GetProperty("enabledModIds").GetRawText();
        string Stamp()
        {
            var sb = new System.Text.StringBuilder(ids);
            foreach (var item in request.GetProperty("enabledModIds").EnumerateArray())
            {
                string id = item.GetString()!;
                string manifest = Path.Combine(modsDir, id, "mod.json");
                if (File.Exists(manifest)) sb.Append('\n').Append(id).Append('=').Append(File.ReadAllText(manifest));
            }
            return sb.ToString();
        }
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
                bool current = File.Exists(map) && File.ReadAllText(map) == Stamp();
                return JsonSerializer.Serialize(new { ok = true, isCurrent = current, hasMergedContent = true });
            case "rebuild-cache":
                Directory.CreateDirectory(cache);
                File.WriteAllText(map, Stamp());
                return $$"""{"ok":true,"rebuilt":true,"contentRowMapDigest":"digest","includedMods":{{ids}},"mergedTables":["Example"]}""";
            case "clean-cache":
                if (Directory.Exists(cache)) Directory.Delete(cache, true);
                return """{"ok":true,"cleaned":true}""";
            default:
                throw new InvalidOperationException(action);
        }
    }
}
