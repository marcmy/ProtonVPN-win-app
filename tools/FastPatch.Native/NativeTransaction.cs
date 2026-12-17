using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace ProtonVPN.FastPatch.Native;

// Durable, administrator-owned write-ahead journal. No destination is modified
// until all rollback bytes and the complete journal have been flushed.
internal sealed class NativeTransaction
{
    private readonly string root, stateRoot, journalPath;
    private JsonObject journal;
    public string Version => Payload.Required(journal, "version");
    public bool ClientWasRunning => journal["client"]!.GetValue<bool>();
    public bool Committed => Payload.Required(journal, "phase") == "committed";
    public string[] RunningServices => journal["services"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
    private string Snapshot => Paths.Under(stateRoot, "backup-" + Payload.Required(journal, "id"));

    private NativeTransaction(string root, string stateRoot, JsonObject journal)
    {
        this.root = root;
        this.stateRoot = stateRoot;
        journalPath = Paths.Under(stateRoot, "pending.json");
        this.journal = journal;
        Validate();
    }

    public static NativeTransaction? Open(string root, string stateRoot)
    {
        string file = Paths.Under(stateRoot, "pending.json");
        if (!File.Exists(file)) return null;
        ProtectedPaths.Check(file);
        return new(root, stateRoot, JsonNode.Parse(File.ReadAllText(file))!.AsObject());
    }

    public static NativeTransaction Begin(string root, string stateRoot, string version, string[] services, bool client)
    {
        if (Open(root, stateRoot) != null) throw new IOException("A pending native transaction must be recovered first.");
        var value = new JsonObject
        {
            ["id"] = Guid.NewGuid().ToString("N"), ["version"] = version, ["phase"] = "preparing",
            ["client"] = client, ["services"] = new JsonArray(services.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
            ["entries"] = new JsonArray(), ["directories"] = new JsonArray()
        };
        var tx = new NativeTransaction(root, stateRoot, value);
        ProtectedPaths.CreatePrivateDirectory(tx.Snapshot);
        tx.Save();
        return tx;
    }

    private void Validate()
    {
        if (!Guid.TryParseExact(Payload.Required(journal, "id"), "N", out _) ||
            !System.Text.RegularExpressions.Regex.IsMatch(Version, @"^\d+\.\d+\.\d+(\.\d+)?$") ||
            Payload.Required(journal, "phase") is not ("preparing" or "applying" or "committed"))
            throw new InvalidDataException("Invalid native recovery journal.");
        if (RunningServices.Any(s => s != VpnServices.Main && s != VpnServices.WireGuard))
            throw new InvalidDataException("Invalid service in journal.");
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in journal["entries"]!.AsArray())
        {
            var entry = node!.AsObject();
            string relative = Paths.Relative(Payload.Required(entry, "path"));
            if (!unique.Add(relative) || !Allowed(relative, false)) throw new InvalidDataException("Invalid recovery path.");
            _ = ReadHash(entry, "new");
            if (entry["old"] != null) _ = ReadHash(entry, "old");
        }
        foreach (var node in journal["directories"]!.AsArray())
            if (!Allowed(Paths.Relative(node!.GetValue<string>()), true))
                throw new InvalidDataException("Invalid recovery directory.");
    }
    private bool Allowed(string relative, bool directory)
    {
        if (!directory && relative.Equals("ProtonVPN.Launcher.exe", StringComparison.OrdinalIgnoreCase)) return true;
        string prefix = "v" + Version + "/";
        if (!relative.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        string tail = relative[prefix.Length..];
        return !tail.Split('/')[0].Equals("ServiceData", StringComparison.OrdinalIgnoreCase)
            && !tail.Split('/')[0].Equals("Tools", StringComparison.OrdinalIgnoreCase);
    }
    private static string ReadHash(JsonObject entry, string key)
    {
        string hash = Payload.Required(entry, key);
        if (hash.Length != 64 || !hash.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid journal hash.");
        return hash;
    }

    private void Save()
    {
        Validate();
        ProtectedPaths.CheckPrivate(stateRoot);
        string temp = Paths.Under(stateRoot, "journal-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            WriteBytes(temp, Encoding.UTF8.GetBytes(journal.ToJsonString()));
            if (File.Exists(journalPath)) ProtectedPaths.Check(journalPath);
            MoveDurable(temp, journalPath);
            ProtectedPaths.Check(journalPath);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    private static void MoveDurable(string source, string destination)
    {
        if (!MoveFileExW(source, destination, 0x1 | 0x8))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Publish recovery journal");
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string existing, string destination, uint flags);

    private static void WriteBytes(string path, byte[] data)
    {
        using var file = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(data);
        file.Flush(true);
    }

    public void Prepare(CopyPlan plan)
    {
        if (Payload.Required(journal, "phase") != "preparing") throw new InvalidOperationException("Transaction already prepared.");
        var entries = new JsonArray();
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in plan.Changed)
        {
            if (!Allowed(item.Relative, false)) throw new IOException($"Invalid transaction path: {item.Relative}");
            ProtectedPaths.CheckTreePath(root, item.Destination);
            if (item.Existed != File.Exists(item.Destination)) throw new IOException("Destination existence changed during planning.");
            string? old = null;
            if (item.Existed)
            {
                try
                {
                    using var input = File.Open(item.Destination, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException ex) { throw new IOException($"Locked destination: {item.Relative}. {RestartManager.Describe(item.Destination)}", ex); }
                string snapshot = Paths.Under(Snapshot, item.Relative);
                Directory.CreateDirectory(Path.GetDirectoryName(snapshot)!);
                using (var input = File.Open(item.Destination, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var output = File.Open(snapshot, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    input.CopyTo(output);
                    output.Flush(true);
                }
                ProtectedPaths.Check(snapshot);
                old = Hashing.File(snapshot);
                if (!Hashing.Equal(old, Hashing.File(item.Destination))) throw new IOException("Snapshot verification failed.");
            }
            for (string? parent = Path.GetDirectoryName(item.Destination); parent != null && !Directory.Exists(parent); parent = Path.GetDirectoryName(parent))
                dirs.Add(Path.GetRelativePath(root, parent).Replace('\\', '/'));
            entries.Add((JsonNode)new JsonObject { ["path"] = item.Relative, ["old"] = old, ["new"] = item.Hash });
        }
        journal["entries"] = entries;
        journal["directories"] = new JsonArray(dirs.OrderBy(x => x.Length).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
        journal["phase"] = "applying";
        Save();
    }

    public void Apply(CopyPlan plan, Action<int>? after = null)
    {
        if (Payload.Required(journal, "phase") != "applying") throw new InvalidOperationException("Journal not prepared.");
        int count = 0;
        var entries = journal["entries"]!.AsArray();
        if (entries.Count != plan.Changed.Count) throw new InvalidDataException("Plan differs from journal.");
        foreach (var item in plan.Changed)
        {
            var entry = entries[count]!.AsObject();
            if (Payload.Required(entry, "path") != item.Relative || !Hashing.Equal(ReadHash(entry, "new"), item.Hash))
                throw new InvalidDataException("Plan differs from journal.");
            string? old = entry["old"]?.GetValue<string>();
            AssertCurrent(item.Destination, old);
            using var input = item.Open();
            Replace(item.Destination, input, item.Hash, old != null);
            count++;
            after?.Invoke(count);
            if (count % 25 == 0 || count == entries.Count) Console.WriteLine($"Installed {count}/{entries.Count} changed files.");
        }
        journal["phase"] = "committed";
        Save();
    }

    private void AssertCurrent(string destination, string? hash)
    {
        ProtectedPaths.CheckTreePath(root, destination);
        if (hash == null ? File.Exists(destination) : !File.Exists(destination) || !Hashing.Equal(Hashing.File(destination), hash))
            throw new IOException($"Destination changed unexpectedly: {destination}");
    }
    private void Replace(string destination, Stream source, string hash, bool existed)
    {
        ProtectedPaths.CheckTreePath(root, destination);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        ProtectedPaths.CheckTreePath(root, Path.GetDirectoryName(destination)!);
        // Write into the private snapshot directory, not a user-selected location.
        string temporary = Paths.Under(Snapshot, "replacement-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var output = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                source.CopyTo(output);
                output.Flush(true);
            }
            ProtectedPaths.Check(temporary);
            if (!Hashing.Equal(Hashing.File(temporary), hash)) throw new IOException("Replacement hash mismatch.");
            if (existed) File.Replace(temporary, destination, null);
            else
            {
                // The private temporary has an admin-only inherited DACL. Copy
                // into the protected destination so ordinary users can read it.
                using (var input = File.Open(temporary, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var output = File.Open(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    input.CopyTo(output);
                    output.Flush(true);
                }
            }
            ProtectedPaths.Check(destination);
            if (!Hashing.Equal(Hashing.File(destination), hash)) throw new IOException("Installed hash mismatch.");
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public void Rollback()
    {
        if (Committed) throw new InvalidOperationException("Committed transaction cannot be rolled back implicitly.");
        ProtectedPaths.CheckPrivate(Snapshot);
        foreach (var node in journal["entries"]!.AsArray().Reverse())
        {
            var entry = node!.AsObject();
            string relative = Payload.Required(entry, "path");
            string destination = Paths.Under(root, relative);
            ProtectedPaths.CheckTreePath(root, destination);
            string? old = entry["old"]?.GetValue<string>();
            if (old == null)
            {
                // A new file might have been interrupted mid-write. The
                // administrator-only destination was absent when journaled.
                if (File.Exists(destination)) File.Delete(destination);
                continue;
            }
            if (File.Exists(destination) && Hashing.Equal(Hashing.File(destination), old)) continue;
            if (File.Exists(destination) && !Hashing.Equal(Hashing.File(destination), ReadHash(entry, "new")))
                throw new IOException($"Unexpected content during recovery: {relative}");
            string snapshot = Paths.Under(Snapshot, relative);
            ProtectedPaths.CheckTreePath(Snapshot, snapshot);
            if (!Hashing.Equal(Hashing.File(snapshot), old)) throw new IOException($"Rollback hash mismatch: {relative}");
            using var input = File.Open(snapshot, FileMode.Open, FileAccess.Read, FileShare.Read);
            Replace(destination, input, old, File.Exists(destination));
        }
        foreach (var node in journal["directories"]!.AsArray().Reverse())
        {
            string path = Paths.Under(root, node!.GetValue<string>());
            ProtectedPaths.CheckTreePath(root, path);
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
        }
        // Keep the durable journal until service restoration succeeds.
        journal["phase"] = "preparing";
        journal["entries"] = new JsonArray();
        journal["directories"] = new JsonArray();
        Save();
        Console.WriteLine("Native rollback verified.");
    }

    public void Finish()
    {
        ProtectedPaths.Check(journalPath);
        // Retain the completed journal with its snapshot, so a backup can be
        // inspected independently of the mutable installed manifest.
        string receipt = Paths.Under(Snapshot, "transaction-receipt.json");
        string receiptTemp = Paths.Under(Snapshot, "receipt-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            WriteBytes(receiptTemp, Encoding.UTF8.GetBytes(journal.ToJsonString()));
            MoveDurable(receiptTemp, receipt);
            ProtectedPaths.CheckPrivate(receipt);
        }
        finally { if (File.Exists(receiptTemp)) File.Delete(receiptTemp); }
        File.Delete(journalPath);
        Console.WriteLine($"Verified rollback files retained in {Snapshot}");
    }
}
