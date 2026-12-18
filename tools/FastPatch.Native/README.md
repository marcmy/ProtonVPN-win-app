# Native FastPatch

Default .NET 10 Native AOT implementation of the complete Proton VPN FastPatch installer. Both the default Native AOT installer (`ProtonVPN-Custom-Patch-<Version>.exe`) and the retained legacy PowerShell/SFX fallback installer (`ProtonVPN-Custom-Patch-<Version>-Legacy.exe`) are built and build-provenance attested in CI and manual/future-version production workflows.

## Build

On Windows x64 with .NET 10 and the Native AOT C++/Windows SDK build tools:

    pwsh -File scripts/Build-NativeFastPatch.ps1 -PatchPath artifacts/ProtonVPN.Client.Patch -OutputDirectory artifacts/Installer

The builder validates that the payload contains no reparse points, embeds the complete schema-v2 ZIP into a standalone native EXE, verifies PE `DependentLoadFlags = 0x0800` (`LOAD_LIBRARY_SEARCH_SYSTEM32`), validates the embedded payload, and runs self-tests (`--self-test` unelevated or `--self-test-protected` elevated, both running the full core unit suite). No installed .NET runtime, PowerShell, or Robocopy is needed to run the executable.

## Commands

    ProtonVPN-Custom-Patch-5.1.10.exe --validate
    ProtonVPN-Custom-Patch-5.1.10.exe --plan "C:\Program Files\Proton\VPN"
    ProtonVPN-Custom-Patch-5.1.10.exe --check-install
    ProtonVPN-Custom-Patch-5.1.10.exe --install
    ProtonVPN-Custom-Patch-5.1.10.exe --self-test
    ProtonVPN-Custom-Patch-5.1.10.exe --self-test-protected

Double-clicking the embedded installer starts validation and installation directly, requesting administrator elevation through Windows UAC when needed. There is no separate console confirmation; the elevated worker is launched hidden and streams progress back to the original terminal through a local, randomly named, access-controlled, one-way pipe. Both endpoints check the peer PID; the worker cannot receive commands through this pipe and uses identification-only impersonation. A stalled or disconnected terminal does not interrupt the transaction or its protected log. The final Press Enter to close prompt remains so the result can be read. Windows may still display downloaded-file warnings and UAC. Live installation uses only the embedded payload, the default Program Files installation, and administrator elevation. External archives are supported only for validation, planning, and non-elevated fixture testing. SHA-256 checks verify consistency with the manifest; verify GitHub build-provenance attestations (`gh attestation verify`) to authenticate downloaded release binaries.

### Elevation security, path checks, and ACL preservation

- **DLL search-order hardening:** Linked with `/DEPENDENTLOADFLAG:0x800` (`LOAD_LIBRARY_SEARCH_SYSTEM32`) and calls `SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32)` on startup alongside `[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]`, preventing DLL planting from user-writable folders such as `Downloads` across UAC.
- **Canonical pinned elevation:** Before requesting elevation, the unelevated parent pins the executable handle without write/delete sharing, checks single hard-link count, resolves its canonical local volume path via `GetFinalPathNameByHandleW` (rejecting UNC/network paths and preventing junction-swap TOCTOU), and launches the elevated worker from that canonical path.
- **Atomic handle-based protection checks:** `ProtectedPaths` opens targets with `CreateFileW(..., READ_CONTROL | FILE_READ_ATTRIBUTES, FILE_SHARE_ALL, ..., OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS)` and verifies attributes (rejecting reparse points and dangling symlinks), single hard-link count, trusted owner (`Administrators`/`SYSTEM`/`TrustedInstaller`), and DACL on the same kernel handle — avoiding TOCTOU and working even on exclusively locked files. Private state/snapshot roots additionally require `SE_DACL_PROTECTED`.
- **Single-handle snapshotting and ACL preservation:** During `Prepare`, each changed existing file is opened once with exclusive `CreateFileW(..., FILE_FLAG_OPEN_REPARSE_POINT)`, validated, ACL-captured, snapshotted, and hash-verified on that handle. Changed files are staged alongside the destination with preserved original ACLs (including protected `D:P` DACLs and explicit Deny-before-Allow ACE ordering) and published atomically via `MoveFileExW(..., MOVEFILE_WRITE_THROUGH)`. New files inherit the destination directory's permissions. `ServiceData` is excluded from changes.

The native installer intentionally refuses installations with non-administrative write permissions (including on service executables). Restore the vendor installation's standard ACLs before live installation. Use `--check-install` to inspect both the install root and the target version tree before installing.

### Transaction integrity, compatibility, and recovery

- Uses the same `Global\ProtonVPNCustomPatchInstaller` mutex as the legacy installer to prevent concurrent runs.
- Runs a read-only preflight check before stopping processes or disconnecting an active VPN so incompatible dependency manifests fail early and already up-to-date installations exit cleanly as a no-op.
- Handles stopped `ProtonVPN WireGuard` services still pointing to a previous `vX.Y.Z` sibling folder after official upgrades, skips requiring `ProtonVPN.Launcher.exe` on `service`-only patches, leaves `.deps.json` byte-identical on empty overlays, and cleans up lingering `ProtonVPN.*` helper executables inside the target version directory after SCM services stop.
- Logs, pending recovery state, and the three most recent rollback snapshots/receipts (plus up to 20 logs) are retained under the private administrator-only directory:

    C:\Program Files\.ProtonVPNNativeFastPatch

- A durable `pending.json` journal records restart intent before maintenance shutdown and verified protection requirements before any file mutation. An interrupted transaction leaves this journal available for recovery. The next run recovers before starting any new transaction (coordinating maintenance shutdown if services/client are running, and failing closed if a newer official version has already replaced the service target). Exit code `2` indicates that patching succeeded but the unelevated client failed its restart check.

### Maintenance shutdown and persistent Kill Switch

Before stopping Proton VPN processes or services, the elevated worker attempts a dedicated maintenance shutdown handshake with the running client (`ProtonVPN-Maintenance-v1-Session-<id>`, DACL-restricted to `Administrators` and `SYSTEM`, connected with `TokenImpersonationLevel.Identification` and verified via `GetNamedPipeServerProcessId` against the authentic `v<Version>\ProtonVPN.Client.exe` image path and session ID) or uses an authenticated administrator/SYSTEM-only local service pipe (`ProtonVPN-Maintenance-Service-v2`, rejecting network access and verifying the server process image and session). When an active VPN connection or armed Standard/Advanced Kill Switch is present, the service retains persistent WFP block filters before tearing down the tunnel, and the worker independently verifies live persistent IPv4 and IPv6 block filters in Proton's permanent WFP sublayer via `fwpuclnt.dll` before proceeding. If required persistent protection cannot be verified or the service maintenance request fails unexpectedly, patching aborts without modifying files or claiming protection is active. The service-side maintenance reservation excludes concurrent connection and settings operations. Recovery can cancel that reservation over the protected service pipe without removing WFP filters. The service-only path requires a successful acknowledgement and independently verified persistent filters. Open the compatible client and retry if service-only verification fails. The client handshake must contain an explicit recognized mode and complete state, confirmed directly against the running service. If a client is running, its acknowledgement is mandatory; the service-only endpoint cannot preserve that client's reconnect intent. FastPatch rejects maintenance involving another Windows login session because it cannot safely restart that session's client. When protection was verified during maintenance, the worker rechecks it after all processes and services stop, before changing patch files or recovering an interrupted transaction. The client persists its active connection intent and preferred server/protocol for automatic reconnection after restart, while rollback or interrupted updates never release persistent WFP filters. A missing maintenance endpoint is not proof of a legacy installation. For the first upgrade from an older build, deliberately disconnect, exit the client, and stop its service before retrying. The worker refuses a live upgrade when it cannot establish a maintenance reservation.

> **Legacy fallback note:** The attested `ProtonVPN-Custom-Patch-<Version>-Legacy.exe` SFX installer remains available as a fallback, but does not implement the native maintenance pipe or independent WFP verification. Use the default Native AOT installer whenever persistent Standard Kill Switch protection is enabled.

### Tests

- `--self-test` (non-elevated): runs all core unit tests (manifest/ZIP bounds, tampering, traversal, dependency overlays, service command parsing, older WireGuard compatibility, canonical path validation, WFP filter evaluation, maintenance coordinator fail-closed & spoof fallback) plus isolated temp fixture copy/lock/preflight/rollback tests.
- `--self-test-protected` (elevated): runs all core unit tests plus disposable private Program Files fixture tests covering elevated rollback, mid-transaction crash worker recovery, exclusively locked files, hard links, file/dangling/directory symlinks, private inheritance protection, protected `D:P` DACLs with explicit Deny ACE ordering, unexpected new-file rollback rejection, and unsafe ACL rejection. Never stops or restarts the real VPN.
