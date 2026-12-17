using System.ComponentModel;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ProtonVPN.FastPatch.Native;

internal static class Program
{
    private const uint LoadLibrarySearchSystem32 = 0x00000800;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDefaultDllDirectories(uint directoryFlags);

    public static int Main(string[] args)
    {
        try
        {
            if (OperatingSystem.IsWindows() && !SetDefaultDllDirectories(LoadLibrarySearchSystem32))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Restrict DLL search directories to System32");

            if (args is ["--self-test"]) { SelfTests.Run(); return 0; }
            if (args is ["--self-test-protected"]) { ProtectedSelfTests.Run(); return 0; }
            if (args is ["--self-test-crash-worker", var fixtureId]) { ProtectedSelfTests.CrashWorker(fixtureId); return 1; }
            if (args is ["--install"]) return NativeInstaller.Run(worker: false, interactive: false);
            if (args is ["--install-worker"]) return NativeInstaller.Run(worker: true, interactive: false);
            if (args is ["--install-worker-interactive"]) return NativeInstaller.Run(worker: true, interactive: true);
            if (args is ["--install-worker-relay", var pipeName, var parentPid])
            {
                if (!ProtectedPaths.Elevated()) throw new UnauthorizedAccessException("The installer worker requires elevation.");
                using var relay = ProgressRelay.ConnectOrDiscard(pipeName, parentPid);
                var oldOut = Console.Out;
                var oldError = Console.Error;
                try
                {
                    Console.SetOut(relay);
                    Console.SetError(Console.Out);
                    try { return NativeInstaller.Run(worker: true); }
                    catch (Exception ex) { Console.Error.WriteLine($"FastPatch: {ex.Message}"); return 1; }
                }
                finally { Console.SetOut(oldOut); Console.SetError(oldError); }
            }
            if (args is ["--self-test-progress-worker", var testPipe, var testPid])
            {
                using var relay = ProgressRelay.Connect(testPipe, testPid);
                relay.WriteLine("FastPatch progress test");
                return 0;
            }
            if (args is ["--check-install"])
            {
                ProtectedPaths.CheckInstall(ProtectedPaths.InstallRoot);
                using Stream? embedded = Assembly.GetExecutingAssembly().GetManifestResourceStream("FastPatch.payload.zip");
                if (embedded != null)
                {
                    using var embeddedPayload = new Payload(embedded);
                    string versionRoot = Paths.Under(ProtectedPaths.InstallRoot, "v" + embeddedPayload.Version);
                    ProtectedPaths.CheckTree(versionRoot);
                    if (embeddedPayload.LauncherIncluded)
                    {
                        string launcher = Paths.Under(ProtectedPaths.InstallRoot, "ProtonVPN.Launcher.exe");
                        if (File.Exists(launcher)) ProtectedPaths.Check(launcher);
                        else Paths.CheckAncestors(launcher);
                    }
                    Console.WriteLine($"The install root and Proton VPN v{embeddedPayload.Version} pass the native directory permission check.");
                }
                else
                {
                    Console.WriteLine("The default install root passes the native directory permission check.");
                }
                return 0;
            }
            if (args.Length == 0 && !Console.IsInputRedirected &&
                Assembly.GetExecutingAssembly().GetManifestResourceNames().Contains("FastPatch.payload.zip"))
            {
                int result;
                try { result = NativeInstaller.Run(worker: false, interactive: true); }
                catch (Exception ex) { Console.Error.WriteLine($"FastPatch: {ex.Message}"); result = 1; }
                if (!NativeInstaller.ProgressOutputStalled)
                {
                    Console.WriteLine("Press Enter to close.");
                    _ = Console.ReadLine();
                }
                return result;
            }
            if (args.Length == 0 || args is ["--help"])
            {
                Console.WriteLine("Proton VPN FastPatch (Native AOT)");
                Console.WriteLine("Commands: --validate [archive.zip], --plan <install-root> [archive.zip], --apply-fixture <fixture-root> [archive.zip], --self-test");
                Console.WriteLine("Live installation: launch the embedded installer directly or use --install (protected default install root required).");
                Console.WriteLine("Read-only permission check: --check-install; elevated recovery tests: --self-test-protected.");
                return 0;
            }
            string command = args[0];
            bool validate = command == "--validate";
            if ((!validate && command != "--plan" && command != "--apply-fixture") ||
                args.Length < (validate ? 1 : 2) || args.Length > (validate ? 2 : 3))
                throw new ArgumentException("Invalid command or arguments.");
            int archiveArg = validate ? 1 : 2;
            using Stream stream = args.Length > archiveArg
                ? File.Open(args[archiveArg], FileMode.Open, FileAccess.Read, FileShare.Read)
                : Assembly.GetExecutingAssembly().GetManifestResourceStream("FastPatch.payload.zip")
                    ?? throw new InvalidOperationException("No embedded payload; specify an archive.");
            using Payload payload = new(stream);
            Console.WriteLine($"Validated {payload.Files.Count} files for Proton VPN {payload.Version} ({payload.BuildMode}).");
            if (validate) return 0;
            string root = Path.GetFullPath(args[1]);
            if (command == "--apply-fixture") FixtureGuard.Assert(root);
            var plan = PatchEngine.Plan(payload, root);
            Console.WriteLine($"Plan: {plan.Changed.Count} changed/new; {plan.Unchanged} byte-identical.");
            if (command == "--apply-fixture")
            {
                PatchEngine.Apply(plan, root);
                Console.WriteLine("Fixture transaction committed and verified.");
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FastPatch: {ex.Message}");
            return 1;
        }
    }
}

internal sealed record PayloadFile(string Path, string Scope, long Size, string Hash, ZipArchiveEntry Entry);

internal sealed class Payload : IDisposable
{
    internal const int MaxManifestBytes = 16 * 1024 * 1024;
    private readonly ZipArchive archive;
    public JsonObject Manifest { get; }
    public string Version { get; }
    public string BuildMode { get; }
    public List<PayloadFile> Files { get; } = [];
    public bool LauncherIncluded => Files.Any(x => x.Scope == "installRoot");
    public Payload(Stream stream)
    {
        archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        try
        {
            var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in archive.Entries)
            {
                // Explicit directory entries are harmless but must still be safe.
                string name = Paths.Relative(entry.FullName.TrimEnd('/', '\\'));
                if ((entry.ExternalAttributes >> 16 & 0xF000) == 0xA000)
                    throw new InvalidDataException($"Symbolic link in archive: {name}");
                if (entry.Name.Length == 0) continue;
                if (!entries.TryAdd(name, entry)) throw new InvalidDataException($"Duplicate entry: {name}");
            }
            if (!entries.Remove("patch-manifest.json", out var manifestEntry) || manifestEntry.Length > MaxManifestBytes)
                throw new InvalidDataException("Missing or oversized patch manifest.");
            using (var manifestStream = manifestEntry.Open())
                Manifest = JsonNode.Parse(ReadUtf8Bounded(manifestStream, MaxManifestBytes))?.AsObject()
                    ?? throw new InvalidDataException("Invalid manifest.");
            if (Manifest["schemaVersion"]?.GetValue<int>() != 2 || Manifest["completeRuntimeCoverage"]?.GetValue<bool>() != true)
                throw new InvalidDataException("Expected complete schema v2 payload.");
            Version = Required(Manifest, "targetVersion");
            if (!Regex.IsMatch(Version, @"^\d+\.\d+\.\d+(\.\d+)?$")) throw new InvalidDataException("Invalid version.");
            BuildMode = Required(Manifest, "buildMode");
            if (BuildMode is not ("client" or "service" or "both")) throw new InvalidDataException("Invalid build mode.");
            if (!Regex.IsMatch(Required(Manifest, "sourceCommit"), "^[a-fA-F0-9]{40}$"))
                throw new InvalidDataException("Invalid source commit.");
            foreach (var node in Manifest["files"]!.AsArray())
            {
                var file = node!.AsObject();
                string path = Paths.Relative(Required(file, "path"));
                string scope = Required(file, "scope");
                string hash = Required(file, "sha256");
                long size = file["size"]!.GetValue<long>();
                if (!Regex.IsMatch(hash, "^[0-9a-fA-F]{64}$") || size < 0 ||
                    !entries.Remove(path, out var entry) || entry.Length != size)
                    throw new InvalidDataException($"Invalid declaration: {path}");
                if (scope == "installRoot" && !path.Equals("ProtonVPN.Launcher.exe", StringComparison.OrdinalIgnoreCase) ||
                    scope == "tool" && !path.Equals("Tools/Install-ProtonVPNPatch.base.ps1", StringComparison.OrdinalIgnoreCase) ||
                    scope == "version" && Paths.IsReserved(path) ||
                    scope is not ("installRoot" or "tool" or "version"))
                    throw new InvalidDataException($"Invalid file scope: {path}");
                using var input = entry.Open();
                var (actualHash, actualLength) = Hashing.StreamAndLength(input, size);
                if (actualLength != size) throw new InvalidDataException($"Size mismatch: {path}");
                if (!Hashing.Equal(actualHash, hash)) throw new InvalidDataException($"Hash mismatch: {path}");
                Files.Add(new(path, scope, size, hash, entry));
            }
            if (entries.Count != 0 || !Files.Any(x => x.Scope == "version") ||
                Files.Count(x => x.Scope == "installRoot") != (Manifest["launcherIncluded"]?.GetValue<bool>() == true ? 1 : 0))
                throw new InvalidDataException("Unexpected archive contents or missing version files.");
            DependencyOverlay.Validate(this);
        }
        catch { archive.Dispose(); throw; }
    }
    internal static string ReadUtf8Bounded(Stream stream, int maxBytes)
    {
        using var memory = new MemoryStream();
        byte[] buffer = new byte[16384];
        int total = 0;
        while (true)
        {
            int toRead = Math.Min(buffer.Length, maxBytes - total + 1);
            int read = stream.Read(buffer, 0, toRead);
            if (read == 0) break;
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException("Missing or oversized patch manifest.");
            memory.Write(buffer, 0, read);
        }
        byte[] bytes = memory.ToArray();
        int offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        return Encoding.UTF8.GetString(bytes, offset, bytes.Length - offset);
    }
    public static string Required(JsonObject obj, string key) =>
        obj[key]?.GetValue<string>() ?? throw new InvalidDataException($"Missing {key}.");
    public void Dispose() => archive.Dispose();
}

internal static class Hashing
{
    public static string Stream(Stream stream) => Convert.ToHexString(SHA256.HashData(stream));
    public static (string Hash, long Length) StreamAndLength(Stream stream, long maxLength)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        long total = 0;
        while (true)
        {
            int read = stream.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            total += read;
            if (total > maxLength)
                throw new InvalidDataException("Archive entry decompressed size exceeds declaration.");
            hasher.AppendData(buffer, 0, read);
        }
        return (Convert.ToHexString(hasher.GetHashAndReset()), total);
    }
    public static string File(string path)
    {
        using var input = System.IO.File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Stream(input);
    }
    public static string FileShared(string path)
    {
        using var input = System.IO.File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Stream(input);
    }
    public static string Bytes(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    public static bool Equal(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
}

internal static class Paths
{
    private static readonly HashSet<string> Devices = new(StringComparer.OrdinalIgnoreCase)
        { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
          "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³" };
    public static string Relative(string raw)
    {
        string path = raw.Replace('\\', '/');
        foreach (string part in path.Split('/'))
            if (part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') ||
                part.Any(c => c < 32 || "<>:\"|?*".Contains(c)) || Devices.Contains(part.Split('.')[0]))
                throw new InvalidDataException($"Unsafe relative path: {raw}");
        return path;
    }
    public static bool IsReserved(string path) =>
        path.Split('/')[0].Equals("ServiceData", StringComparison.OrdinalIgnoreCase) ||
        path.Split('/')[0].Equals("Tools", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("patch-manifest.json", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("ProtonVPN.Launcher.exe", StringComparison.OrdinalIgnoreCase);
    public static string Under(string root, string relative)
    {
        root = Path.GetFullPath(root);
        string full = Path.GetFullPath(Path.Combine(root, Relative(relative)));
        if (!full.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Path escapes root.");
        CheckAncestors(full);
        return full;
    }
    public static void CheckAncestors(string path)
    {
        string normalized = Path.GetFullPath(path);
        for (string? current = normalized; current != null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Reparse point: {current}");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
}
