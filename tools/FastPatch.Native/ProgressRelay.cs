using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ProtonVPN.FastPatch.Native;

// Presentation only: the worker never reads commands, paths or decisions from this pipe.
// Its exit code and protected transaction journal remain authoritative.
internal sealed class ProgressRelay : IDisposable
{
    private const string Prefix = "ProtonVPN-FastPatch-Progress-";
    private readonly NamedPipeServerStream pipe;
    public string Name { get; } = Prefix + Guid.NewGuid().ToString("N");

    public ProgressRelay()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(identity.User ?? throw new IOException("Missing user SID."),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.Write | PipeAccessRights.ReadPermissions, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        pipe = NamedPipeServerStreamAcl.Create(Name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 8192, 0, security);
    }

    public async Task ReceiveAsync(int expectedPid, TextWriter output, CancellationToken token)
    {
        await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid) || pid != (uint)expectedPid)
            throw new IOException("Unexpected FastPatch progress sender.");
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        char[] buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
        {
            output.Write(buffer, 0, count);
            output.Flush();
        }
    }

    public static TextWriter Connect(string name, string parentPid)
    {
        if (!name.StartsWith(Prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[Prefix.Length..], "N", out _) ||
            !uint.TryParse(parentPid, out uint expectedPid) || expectedPid == 0)
            throw new ArgumentException("Invalid FastPatch progress endpoint.");
        var client = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);
        try
        {
            client.Connect(5000);
            if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out uint pid) || pid != expectedPid ||
                !ProcessIdToSessionId(pid, out uint session) || session != (uint)Process.GetCurrentProcess().SessionId)
                throw new IOException("Unexpected FastPatch progress receiver.");
            return new BestEffortWriter(client);
        }
        catch { client.Dispose(); throw; }
    }

    // A disconnected or stalled terminal must not stop a privileged transaction or its log.
    private sealed class BestEffortWriter(NamedPipeClientStream client) : TextWriter
    {
        private bool failed;
        public override Encoding Encoding => Encoding.UTF8;
        public override void Write(char value) => Write(value.ToString());
        public override void WriteLine(string? value) => Write(value + NewLine);
        public override void Write(string? value)
        {
            if (failed || string.IsNullOrEmpty(value)) return;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                client.WriteAsync(Encoding.GetBytes(value).AsMemory(), timeout.Token).AsTask().GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
            {
                failed = true;
                client.Dispose();
            }
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) client.Dispose();
            base.Dispose(disposing);
        }
    }

    public void Dispose() => pipe.Dispose();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint pid, out uint sessionId);
}
