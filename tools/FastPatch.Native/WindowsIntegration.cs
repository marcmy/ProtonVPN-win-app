using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ProtonVPN.FastPatch.Native;

internal enum ServiceControlOutcome
{
    Succeeded,
    UnsupportedByLegacyService,
    ServiceNotRunning,
    Failed,
}

internal sealed class VpnServices : IDisposable
{
    private readonly ScHandle manager;
    private readonly List<Service> services = [];
    public const string Main = "ProtonVPN Service", WireGuard = "ProtonVPN WireGuard";
    public const uint MaintenanceShutdownControlCode = 128;
    public VpnServices(string versionDirectory)
    {
        manager = OpenSCManagerW(null, null, 1);
        if (manager.IsInvalid) throw Error("Open service manager");
        try
        {
            Add(Main, Path.Combine(versionDirectory, "ProtonVPNService.exe"), false);
            Add(WireGuard, Path.Combine(versionDirectory, "ProtonVPN.WireGuardService.exe"), true);
        }
        catch { Dispose(); throw; }
    }

    private void Add(string name, string expected, bool optional)
    {
        var handle = OpenServiceW(manager, name, 0x0001 | 0x0004 | 0x0010 | 0x0020 | 0x0100);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (optional && error == 1060) return;
            throw new Win32Exception(error, $"Open {name}");
        }
        try
        {
            _ = QueryServiceConfigW(handle, IntPtr.Zero, 0, out uint size);
            if (Marshal.GetLastWin32Error() != 122 || size == 0 || size > 65536)
                throw Error($"Query {name} configuration");
            IntPtr buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (!QueryServiceConfigW(handle, buffer, size, out _)) throw Error($"Query {name} configuration");
                var config = Marshal.PtrToStructure<ServiceConfig>(buffer);
                string command = Marshal.PtrToStringUni(config.BinaryPath) ?? "";
                string executable;
                if (command.StartsWith('"'))
                {
                    int end = command.IndexOf('"', 1);
                    if (end < 0) throw new IOException($"Invalid service command for {name}.");
                    executable = command[1..end];
                }
                else
                {
                    // Only an exact unquoted executable with no arguments is unambiguous.
                    executable = command;
                }
                if (!executable.Equals(expected, StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"Service {name} points to another installation: {executable}");
                ProtectedPaths.Check(expected);
                services.Add(new(name, handle));
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        catch { handle.Dispose(); throw; }
    }

    public string[] Running() => services.Where(s => Stable(s) == 4).Select(s => s.Name).ToArray();

    public ServiceControlOutcome SendMaintenanceShutdownControl()
    {
        Service? mainService = services.FirstOrDefault(s => s.Name.Equals(Main, StringComparison.OrdinalIgnoreCase));
        if (mainService is null)
        {
            return ServiceControlOutcome.ServiceNotRunning;
        }

        if (Stable(mainService) != 4)
        {
            return ServiceControlOutcome.ServiceNotRunning;
        }

        if (ControlService(mainService.Handle, MaintenanceShutdownControlCode, out _))
        {
            return ServiceControlOutcome.Succeeded;
        }

        int error = Marshal.GetLastWin32Error();
        return error switch
        {
            1052 => ServiceControlOutcome.UnsupportedByLegacyService, // ERROR_INVALID_SERVICE_CONTROL
            1062 => ServiceControlOutcome.ServiceNotRunning, // ERROR_SERVICE_NOT_ACTIVE
            _ => ServiceControlOutcome.Failed,
        };
    }

    public void Stop()
    {
        foreach (var s in services.AsEnumerable().Reverse())
        {
            if (Stable(s) == 1) continue;
            Console.WriteLine($"Stopping {s.Name}...");
            if (!ControlService(s.Handle, 1, out _) && Marshal.GetLastWin32Error() != 1062)
                throw Error($"Stop {s.Name}");
            Wait(s, 1);
        }
    }

    public void Restore(IEnumerable<string> names)
    {
        var wanted = names.ToHashSet(StringComparer.Ordinal);
        foreach (var s in services)
        {
            if (!wanted.Contains(s.Name) || Stable(s) == 4) continue;
            Console.WriteLine($"Starting {s.Name}...");
            if (!StartServiceW(s.Handle, 0, IntPtr.Zero) && Marshal.GetLastWin32Error() != 1056)
                throw Error($"Start {s.Name}");
            Wait(s, 4);
        }
        if (wanted.Any(n => !services.Any(s => s.Name == n)))
            throw new IOException("A previously running VPN service is no longer registered.");
    }

    private static uint State(Service s)
    {
        if (!QueryServiceStatus(s.Handle, out var status)) throw Error($"Query {s.Name}");
        return status.CurrentState;
    }
    private static uint Stable(Service s)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(30))
        {
            uint state = State(s);
            if (state is 1 or 4) return state;
            Thread.Sleep(150);
        }
        throw new IOException($"Service {s.Name} did not reach a supported state.");
    }
    private static void Wait(Service s, uint desired)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(30))
        {
            if (State(s) == desired) return;
            Thread.Sleep(150);
        }
        throw new IOException($"Service {s.Name} did not reach state {desired}.");
    }
    private static Win32Exception Error(string action) => new(Marshal.GetLastWin32Error(), action);
    public void Dispose()
    {
        foreach (var s in services) s.Handle.Dispose();
        manager.Dispose();
    }
    private sealed record Service(string Name, ScHandle Handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceConfig
    {
        public uint ServiceType, StartType, ErrorControl;
        public IntPtr BinaryPath, LoadOrderGroup;
        public uint TagId;
        public IntPtr Dependencies, ServiceStartName, DisplayName;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
    }
    private sealed class ScHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public ScHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ScHandle OpenSCManagerW(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ScHandle OpenServiceW(ScHandle manager, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceConfigW(ScHandle handle, IntPtr config, uint size, out uint needed);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(ScHandle handle, out ServiceStatus status);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(ScHandle handle, uint control, out ServiceStatus status);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceW(ScHandle handle, uint argc, IntPtr argv);
}

internal static class VpnProcesses
{
    public static bool IsClientRunning(string versionRoot)
    {
        return GetRunningClientSessionIds(versionRoot).Length > 0;
    }

    public static int[] GetRunningClientSessionIds(string versionRoot)
    {
        string expected = Path.Combine(versionRoot, "ProtonVPN.Client.exe");
        var sessions = new HashSet<int>();
        foreach (var process in Process.GetProcessesByName("ProtonVPN.Client"))
        using (process)
        {
            if (process.HasExited) continue;
            using var handle = OpenProcess(0x1000 | 0x00100000, false, process.Id);
            if (handle.IsInvalid)
            {
                if (process.HasExited) continue;
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Identify existing client");
            }
            var path = new StringBuilder(32768);
            int length = path.Capacity;
            if (!QueryFullProcessImageNameW(handle, 0, path, ref length))
            {
                if (WaitForSingleObject(handle, 0) == 0) continue;
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Identify existing client");
            }
            if (path.ToString().Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                sessions.Add(process.SessionId);
            }
        }
        return sessions.OrderBy(id => id).ToArray();
    }

    public static bool WaitForClientExit(string versionRoot, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            if (!IsClientRunning(versionRoot))
            {
                return true;
            }
            Thread.Sleep(150);
        }
        return !IsClientRunning(versionRoot);
    }

    public static bool Stop(string root, string version, bool stopWatchdog)
    {
        string versionRoot = Path.Combine(root, "v" + version);
        var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ProtonVPN.Client"] = Path.Combine(versionRoot, "ProtonVPN.Client.exe"),
            ["ProtonVPN.Launcher"] = Path.Combine(root, "ProtonVPN.Launcher.exe")
        };
        if (stopWatchdog) expected["ProtonVPN.NrptWatchdog"] = Path.Combine(versionRoot, "ProtonVPN.NrptWatchdog.exe");
        bool client = false;
        foreach (var pair in expected)
        foreach (var process in Process.GetProcessesByName(pair.Key))
        using (process)
        {
            if (process.HasExited) continue;
            // Same process handle is used to validate the image and terminate; no PID reuse window.
            using var handle = OpenProcess(0x1000 | 0x0001 | 0x00100000, false, process.Id);
            if (handle.IsInvalid)
            {
                if (process.HasExited) continue;
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Open {pair.Key}");
            }
            var path = new StringBuilder(32768);
            int length = path.Capacity;
            if (!QueryFullProcessImageNameW(handle, 0, path, ref length))
            {
                if (WaitForSingleObject(handle, 0) == 0) continue;
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Identify {pair.Key}");
            }
            if (!path.ToString().Equals(pair.Value, StringComparison.OrdinalIgnoreCase)) continue;
            client |= pair.Key == "ProtonVPN.Client";
            Console.WriteLine($"Closing {pair.Key} (PID {process.Id})...");
            try
            {
                if (process.CloseMainWindow() && WaitForSingleObject(handle, 3000) == 0) continue;
            }
            catch (InvalidOperationException) { }
            if (WaitForSingleObject(handle, 0) == 0) continue;
            if (!TerminateProcess(handle, 0) && WaitForSingleObject(handle, 0) != 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Terminate {pair.Key}");
            if (WaitForSingleObject(handle, 10000) != 0) throw new IOException($"{pair.Key} did not exit.");
        }
        return client;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder path, ref int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
}

internal static class RestartManager
{
    // Diagnostic only: never ask Restart Manager to terminate unrelated applications.
    public static string Describe(string path)
    {
        uint session;
        var key = new StringBuilder(33);
        int result = RmStartSession(out session, 0, key);
        if (result != 0) return $"Restart Manager unavailable ({result}).";
        try
        {
            result = RmRegisterResources(session, 1, [path], 0, IntPtr.Zero, 0, IntPtr.Zero);
            if (result != 0) return $"Restart Manager registration failed ({result}).";
            uint needed = 0, count = 0, reasons = 0;
            result = RmGetList(session, out needed, ref count, IntPtr.Zero, ref reasons);
            if (result == 0) return "Restart Manager reported no owning processes.";
            if (result != 234 || needed > 4096) return $"Restart Manager lookup failed ({result}).";
            int size = Marshal.SizeOf<RmProcessInfo>();
            IntPtr buffer = Marshal.AllocHGlobal(checked((int)needed * size));
            try
            {
                count = needed;
                result = RmGetList(session, out needed, ref count, buffer, ref reasons);
                if (result != 0) return $"Restart Manager lookup failed ({result}).";
                var owners = new List<string>();
                for (int i = 0; i < count; i++)
                {
                    var info = Marshal.PtrToStructure<RmProcessInfo>(IntPtr.Add(buffer, i * size));
                    owners.Add($"{info.AppName} (PID {info.Pid})");
                }
                return "Restart Manager: " + string.Join(", ", owners);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { _ = RmEndSession(session); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RmProcessInfo
    {
        public int Pid;
        public uint CreationLow, CreationHigh;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string AppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string ServiceName;
        public uint ApplicationType, AppStatus, Session;
        [MarshalAs(UnmanagedType.Bool)] public bool Restartable;
    }
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint session, int flags, StringBuilder key);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint session, uint count, [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] files,
        uint apps, IntPtr processes, uint services, IntPtr names);
    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint session, out uint needed, ref uint count, IntPtr processes, ref uint reasons);
    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint session);
}
