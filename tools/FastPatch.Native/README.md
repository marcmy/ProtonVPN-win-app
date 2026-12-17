# Native FastPatch preview

This is an isolated .NET 10 Native AOT console implementation of the complete FastPatch **payload and transaction core**, not a production installer. It deliberately does not elevate, stop services, or write to the installed VPN. The current PowerShell/C# installer remains the supported artifact and is unchanged.

## Build

On Windows x64 with .NET 10 and the Native AOT C++/Windows SDK build tools:

    pwsh -File scripts/Build-NativeFastPatch.ps1 -PatchPath artifacts/ProtonVPN.Client.Patch -OutputDirectory artifacts/NativeFastPatch

The script embeds the existing complete schema-v2 ZIP in a standalone EXE and runs validation. No installed .NET runtime, PowerShell or Robocopy is needed to execute the native preview.

## Commands

    ProtonVPN-FastPatch-Native-Preview.exe --validate
    ProtonVPN-FastPatch-Native-Preview.exe --plan "C:\Program Files\Proton\VPN"
    ProtonVPN-FastPatch-Native-Preview.exe --self-test

An optional archive argument allows validation/planning against external fixtures. SHA-256 verifies the archive's manifest claims, not the authenticity of an externally supplied archive. Use only trusted build artifacts.

Fixture-only transaction testing (non-elevated): create an isolated copy of an installation under the current user's temp directory named fastpatch-fixture-*, with a .fastpatch-fixture marker file in its root, then run:

    ProtonVPN-FastPatch-Native-Preview.exe --apply-fixture <fixture-root>

Never copy live ServiceData into a fixture. The preview rejects elevated fixture writes, paths outside the required fixture location, path traversal and reparse points. It validates every declared archive member, plans by content hash, merges app-local dependency overlays while preserving unrelated assets, preflights changed files, backs up and verifies original content, stages and verifies replacements, and rolls back attempted changes on exceptions. It retains the fixture backup on success. It does not yet recover from process termination or power loss.

## Production parity gate

The next stage must implement and test protected administrator staging and rollback, race-resistant path handling (including hard links and user-writable installation directories), trusted elevation, Windows service/process shutdown and restoration, Restart Manager diagnostics, crash recovery, installer mutex, persistent logs, retention and user-facing progress. The fixture implementation must not be enabled for elevated installation by simply removing the guard. Existing secure-staging adversarial tests must be ported before replacing the production installer.

The CI build uploads a separately labeled preview artifact; the production installer and its attestation flow are unchanged.
