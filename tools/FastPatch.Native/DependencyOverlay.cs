using System.Text.Json.Nodes;

namespace ProtonVPN.FastPatch.Native;

internal static class DependencyOverlay
{
    private const string Key = "ProtonVPN.FastPatch.Runtime/1.0.0";
    private static readonly string[] Kinds = ["runtime", "native", "resources"];
    public static IEnumerable<JsonObject> Overlays(Payload payload) =>
        payload.Manifest["dependencyManifestOverlays"] is JsonArray overlays
            ? overlays.Select(x => x!.AsObject()) : [];
    public static string FileName(JsonObject overlay) => Payload.Required(overlay, "graph") switch
    {
        "client" => "ProtonVPN.Client.deps.json",
        "service" => "ProtonVPNService.deps.json",
        _ => throw new InvalidDataException("Unknown dependency graph.")
    };
    public static void Validate(Payload payload)
    {
        var paths = payload.Files.Where(x => x.Scope == "version").Select(x => x.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var graphs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var overlay in Overlays(payload))
        {
            string file = FileName(overlay);
            if (!graphs.Add(file) || paths.Contains(file)) throw new InvalidDataException($"Duplicate dependency graph: {file}");
            _ = Payload.Required(overlay, "runtimeTarget");
            var assets = overlay["assets"]!.AsObject();
            foreach (var kind in Kinds)
            {
                if (assets[kind] is not JsonObject group) continue;
                foreach (var asset in group)
                {
                    string path = Paths.Relative(asset.Key);
                    if (!paths.Contains(path) || (kind != "resources" && path.Contains('/')) ||
                        (kind == "resources" && path.Split('/').Length != 2) ||
                        Paths.IsReserved(path) || (Path.GetFileName(path).StartsWith("ProtonVPN", StringComparison.OrdinalIgnoreCase)) ||
                        new[] { "hostfxr.dll", "hostpolicy.dll", "coreclr.dll" }.Contains(path, StringComparer.OrdinalIgnoreCase))
                        throw new InvalidDataException($"Unsafe or undeclared dependency asset: {path}");
                    _ = asset.Value!.AsObject();
                }
            }
        }
    }

    public static byte[] Merge(string baseline, JsonObject overlay)
    {
        var document = JsonNode.Parse(baseline)!.AsObject();
        string targetName = document["runtimeTarget"]!["name"]!.GetValue<string>();
        if (targetName.Split('/')[0] != Payload.Required(overlay, "runtimeTarget").Split('/')[0])
            throw new InvalidDataException("Installed dependency framework differs.");
        var target = document["targets"]![targetName]!.AsObject();
        var replacements = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entry = new JsonObject();
        var overlayAssets = overlay["assets"] as JsonObject;
        foreach (string kind in Kinds)
        {
            if (overlayAssets?[kind] is not JsonObject sourceGroup) continue;
            var group = new JsonObject();
            foreach (var asset in sourceGroup)
            {
                string path = Paths.Relative(asset.Key);
                replacements.Add(kind + "/" + path);
                group[path] = asset.Value!.DeepClone();
            }
            if (group.Count > 0) entry[kind] = group;
        }
        if (entry.Count == 0 && target[Key] is null)
            return System.Text.Encoding.UTF8.GetBytes(baseline);
        foreach (var library in target.ToArray())
        foreach (string kind in Kinds.Append("runtimeTargets"))
        {
            if (library.Value?[kind] is not JsonObject group) continue;
            foreach (var asset in group.ToArray())
            {
                string actualKind = kind == "runtimeTargets" ? asset.Value?["assetType"]?.GetValue<string>() ?? "" : kind;
                string[] parts = asset.Key.Replace('\\', '/').Split('/');
                string destination = actualKind == "resources" ? string.Join('/', parts.TakeLast(2)) : parts[^1];
                if (replacements.Contains(actualKind + "/" + destination)) group.Remove(asset.Key);
            }
        }
        // Preserve older app-local overlay assets that were not replaced by this patch.
        if (target[Key] is JsonObject existing)
            foreach (string kind in Kinds)
                if (existing[kind] is JsonObject oldGroup)
                    foreach (var asset in oldGroup)
                    {
                        if (entry[kind] is not JsonObject newGroup) { newGroup = new JsonObject(); entry[kind] = newGroup; }
                        if (!newGroup.ContainsKey(asset.Key)) newGroup[asset.Key] = asset.Value!.DeepClone();
                    }
        target[Key] = entry;
        document["libraries"]!.AsObject()[Key] = new JsonObject { ["type"] = "project", ["serviceable"] = false, ["sha512"] = "" };
        return System.Text.Encoding.UTF8.GetBytes(document.ToJsonString());
    }
}
