using System.Security.Principal;
using System.Text.Json.Nodes;

namespace ProtonVPN.FastPatch.Native;

internal sealed record CopyItem(string Relative, string Destination, string Hash, Func<Stream> Open, bool Existed);
internal sealed record CopyPlan(List<CopyItem> Changed, int Unchanged);

internal static class FixtureGuard
{
    public const string Marker = ".fastpatch-fixture";
    public static void Assert(string root)
    {
        // This preview intentionally never writes to an installed VPN, nor runs an elevated worker.
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows fixture testing only.");
        using var identity = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("Fixture mode must run without elevation.");
        string temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!root.StartsWith(temp + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(root).StartsWith("fastpatch-fixture-", StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Fixture must be a fastpatch-fixture-* directory under the current user's temp directory.");
        Paths.CheckAncestors(root);
        if (!File.Exists(Paths.Under(root, Marker))) throw new UnauthorizedAccessException("Fixture marker missing.");
    }
}

internal static class PatchEngine
{
    public static CopyPlan Plan(Payload payload, string root) => PlanCore(payload, root, allowSharedRead: false);

    public static bool TryPlanPreflight(Payload payload, string root, out CopyPlan? plan)
    {
        try
        {
            plan = PlanCore(payload, root, allowSharedRead: true);
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            throw;
        }
        catch (IOException)
        {
            plan = null;
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            plan = null;
            return false;
        }
    }

    private static CopyPlan PlanCore(Payload payload, string root, bool allowSharedRead)
    {
        Paths.CheckAncestors(root);
        string version = Paths.Under(root, "v" + payload.Version);
        if (!Directory.Exists(version)) throw new DirectoryNotFoundException(version);
        var changed = new List<CopyItem>();
        int unchanged = 0;
        var versionEntries = new JsonArray();
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string relative, string hash, long size, Func<Stream> open, bool versionFile)
        {
            if (!destinations.Add(relative)) throw new InvalidDataException($"Duplicate destination: {relative}");
            string destination = Paths.Under(root, relative);
            bool existed = File.Exists(destination);
            if (Directory.Exists(destination)) throw new IOException($"Destination is a directory: {relative}");
            bool identical = false;
            if (existed)
            {
                try { identical = Hashing.Equal(allowSharedRead ? Hashing.FileShared(destination) : Hashing.File(destination), hash); }
                catch (IOException ex) { throw new IOException($"Cannot read {relative}. {RestartManager.Describe(destination)}", ex); }
            }
            if (identical) unchanged++;
            else changed.Add(new(relative, destination, hash, open, existed));
            if (versionFile)
                versionEntries.Add((JsonNode)new JsonObject { ["path"] = relative[(payload.Version.Length + 2)..], ["size"] = size, ["sha256"] = hash.ToLowerInvariant() });
        }
        foreach (var f in payload.Files.Where(x => x.Scope != "tool"))
        {
            bool isVersion = f.Scope == "version";
            Add(isVersion ? $"v{payload.Version}/{f.Path}" : f.Path, f.Hash, f.Size, f.Entry.Open, isVersion);
        }
        foreach (var overlay in DependencyOverlay.Overlays(payload))
        {
            string name = DependencyOverlay.FileName(overlay);
            string baseline = allowSharedRead ? ReadAllTextShared(Paths.Under(version, name)) : File.ReadAllText(Paths.Under(version, name));
            byte[] bytes = DependencyOverlay.Merge(baseline, overlay);
            Add($"v{payload.Version}/{name}", Hashing.Bytes(bytes), bytes.Length, () => new MemoryStream(bytes, writable: false), true);
        }
        var manifest = new JsonObject
        {
            ["schemaVersion"] = 1, ["targetVersion"] = payload.Version, ["buildMode"] = payload.BuildMode,
            ["sourceCommit"] = payload.Manifest["sourceCommit"]!.DeepClone(),
            ["sourceRef"] = payload.Manifest["sourceRef"]?.DeepClone() ?? "",
            ["workflowRunId"] = payload.Manifest["workflowRunId"]?.DeepClone() ?? "",
            ["builtAtUtc"] = payload.Manifest["builtAtUtc"]?.DeepClone() ?? "",
            ["files"] = versionEntries
        };
        byte[] manifestBytes = System.Text.Encoding.UTF8.GetBytes(manifest.ToJsonString());
        Add($"v{payload.Version}/patch-manifest.json", Hashing.Bytes(manifestBytes), manifestBytes.Length,
            () => new MemoryStream(manifestBytes, writable: false), false);
        return new(changed, unchanged);
    }

    private static string ReadAllTextShared(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public static void Apply(CopyPlan plan, string root, Action<int>? afterCopy = null)
    {
        FixtureGuard.Assert(root);
        // All changed existing destinations must be writable before any mutation.
        foreach (var item in plan.Changed.Where(x => x.Existed))
        {
            Paths.CheckAncestors(item.Destination);
            using var stream = File.Open(item.Destination, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        if (plan.Changed.Count == 0) return;
        string backup = Paths.Under(root, ".fastpatch-rollback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(backup);
        var originalHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var attempted = new List<CopyItem>();
        var createdDirectories = new List<string>();
        void CreateParents(string path)
        {
            if (Directory.Exists(path)) return;
            CreateParents(Path.GetDirectoryName(path)!);
            Directory.CreateDirectory(path);
            createdDirectories.Add(path);
        }
        try
        {
            foreach (var item in plan.Changed.Where(x => x.Existed))
            {
                string snapshot = Paths.Under(backup, item.Relative);
                Directory.CreateDirectory(Path.GetDirectoryName(snapshot)!);
                File.Copy(item.Destination, snapshot);
                string hash = Hashing.File(snapshot);
                if (!Hashing.Equal(hash, Hashing.File(item.Destination))) throw new IOException("Snapshot verification failed.");
                originalHashes[item.Relative] = hash;
            }
            foreach (var item in plan.Changed)
            {
                Paths.CheckAncestors(item.Destination);
                CreateParents(Path.GetDirectoryName(item.Destination)!);
                // Prepare and verify a sibling file before replacing the destination.
                string temporary = item.Destination + ".fastpatch-" + Guid.NewGuid().ToString("N");
                try
                {
                    using (var source = item.Open())
                    using (var output = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        source.CopyTo(output);
                        output.Flush(flushToDisk: true);
                    }
                    if (!Hashing.Equal(Hashing.File(temporary), item.Hash)) throw new IOException($"Staged hash mismatch: {item.Relative}");
                    attempted.Add(item);
                    File.Move(temporary, item.Destination, overwrite: item.Existed);
                    if (!Hashing.Equal(Hashing.File(item.Destination), item.Hash)) throw new IOException($"Installed hash mismatch: {item.Relative}");
                    afterCopy?.Invoke(attempted.Count);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
        }
        catch (Exception original)
        {
            try
            {
                foreach (var item in attempted.AsEnumerable().Reverse())
                {
                    if (item.Existed)
                    {
                        string snapshot = Paths.Under(backup, item.Relative);
                        if (!Hashing.Equal(Hashing.File(snapshot), originalHashes[item.Relative])) throw new IOException("Rollback snapshot hash mismatch.");
                        File.Copy(snapshot, item.Destination, overwrite: true);
                        if (!Hashing.Equal(Hashing.File(item.Destination), originalHashes[item.Relative])) throw new IOException("Rollback verification failed.");
                    }
                    else File.Delete(item.Destination);
                }
                foreach (string directory in createdDirectories.AsEnumerable().Reverse())
                    if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
            }
            catch (Exception rollback) { throw new IOException($"Transaction failed; rollback also failed. Snapshot: {backup}. {rollback.Message}", original); }
            Directory.Delete(backup, recursive: true);
            throw;
        }
        // Retain the verified snapshot for inspection; never purge older backups in preview mode.
        Console.WriteLine($"Fixture backup retained: {backup}");
    }
}
