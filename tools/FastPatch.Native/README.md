# Native FastPatch

Experimental .NET 10 Native AOT implementation of the complete Proton VPN FastPatch. The existing PowerShell/C# production artifact remains available and unchanged while native installation is validated.

## Build

On Windows x64 with .NET 10 and the Native AOT C++/Windows SDK build tools:

    pwsh -File scripts/Build-NativeFastPatch.ps1 -PatchPath artifacts/ProtonVPN.Client.Patch -OutputDirectory artifacts/NativeFastPatch

The builder embeds the existing complete schema-v2 ZIP into a standalone native EXE. No installed .NET runtime, PowerShell or Robocopy is needed to run the executable. CI publishes it as a separate PR artifact.

## Commands

    ProtonVPN-FastPatch-Native-Preview.exe --validate
    ProtonVPN-FastPatch-Native-Preview.exe --plan "C:\Program Files\Proton\VPN"
    ProtonVPN-FastPatch-Native-Preview.exe --check-install
    ProtonVPN-FastPatch-Native-Preview.exe --install
    ProtonVPN-FastPatch-Native-Preview.exe --self-test
    ProtonVPN-FastPatch-Native-Preview.exe --self-test-protected

Double-clicking the embedded installer asks for confirmation. Live installation uses only the embedded payload, the default Program Files installation, and administrator elevation. External archives are supported only for validation, planning and non-elevated fixture testing. SHA-256 checks consistency with the manifest; they do not independently authenticate an untrusted executable or archive.

### Installation and recovery

The native worker checks that the installation root, version files and service executables are protected from non-administrative writes, rejects reparse points and hard links, and uses the same global installer mutex as the legacy implementation. It validates the service binary paths, closes the matching UI/launcher processes, stops the registered Proton services and checks remaining target processes. It does not terminate arbitrary lock owners; Restart Manager reports them for troubleshooting.

The worker checks changed destinations, creates verified administrator-only rollback copies and flushes a recovery journal before changing any file. Identical files are skipped. Dependency overlays preserve unrelated assets. Changed files are published atomically with verified hashes and preserved original access-control lists; new files inherit the destination directory's permissions. Rollback restores original access permissions as well as file contents. ServiceData is excluded from changes. A process interruption leaves a durable pending journal. The next native installation attempts recovery before any new transaction; if recovery is unsuccessful, it leaves the journal and snapshots intact. The installer restores previously running services and the unelevated parent restarts a previously running client when appropriate. A directly elevated launch does not restart the client elevated. Exit code 2 indicates that patching succeeded but the unelevated client failed its restart check.

Logs, pending recovery state and the three most recent rollback snapshots/receipts are retained under:

    C:\Program Files\.ProtonVPNNativeFastPatch

The native installer will refuse installations with custom user-level Modify permissions, including permissions on service executables. This is intentional: a writable privileged service installation is not a trustworthy elevation target. Do not bypass the check or blindly rewrite permissions. Restore the vendor installation's normal ACLs through an authorized repair procedure before attempting live installation. Use the read-only permission check to diagnose the initial root.

### Maintenance shutdown and persistent Kill Switch

Before stopping Proton VPN processes or services, the elevated worker attempts a dedicated maintenance shutdown handshake with the running client (`ProtonVPN-Maintenance-v1-Session-<id>`, restricted by DACL to `Administrators` and `SYSTEM`, connected with `TokenImpersonationLevel.Identification`) or falls back to custom SCM control code `128` on `ProtonVPN Service`. When an active VPN connection or armed Standard/Advanced Kill Switch is present, the service retains persistent WFP block filters before tearing down the tunnel, and the worker independently verifies live persistent IPv4 and IPv6 block filters in Proton's permanent WFP sublayer via `fwpuclnt.dll` before proceeding. If required persistent protection cannot be verified, patching aborts without modifying files or claiming protection is active. The client persists its active connection intent and preferred server/protocol for automatic reconnection after restart, while rollback or interrupted updates never release persistent WFP filters. When upgrading from an older client/service that does not yet support maintenance shutdown, the worker detects the legacy installation, verifies whether live persistent WFP filters exist, and warns explicitly when protection is not verified.

### Tests

Non-elevated self-tests exercise the fixture copy engine, changed and unchanged locked files, dependency overlays, hashes, malformed paths, and rollback. The protected self-tests require an administrator and use a disposable private Program Files fixture; they cover elevated rollback, a separate worker exiting mid-transaction, durable recovery, hard links, unsafe ACLs, and preservation of inherited and explicit file-read permissions. They never stop or restart the real VPN.

For non-elevated real-payload fixture testing, create an isolated copy under the current user's temp directory named fastpatch-fixture-* with a .fastpatch-fixture marker. Never copy live ServiceData.

    ProtonVPN-FastPatch-Native-Preview.exe --apply-fixture <fixture-root>

## Remaining release validation

Native install is experimental until end-to-end installation, service shutdown/restart, and recovery are verified against a properly protected real VPN installation. Abrupt worker exit is tested; power-loss durability has not been certified. Native UI is a console confirmation and progress display, not a graphical installer. The existing production artifact and attestation flow are unchanged.
