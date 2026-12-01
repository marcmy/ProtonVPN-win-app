# Coverity triage notes

Triage of the Coverity Scan export of 2026-11-30 (32 outstanding defects).
Use this file to mark defects in the Coverity UI and to avoid re-reviewing
them. Update it when a scan adds new first-party findings.

Status values:

- **False positive**: read and confirmed not to be a bug.
- **Generated**: in compiler-generated code; exclude from analysis.
- **Fixed**: fixed in this repository.

## Fixed

| CID | Location | Fix |
|-----|----------|-----|
| 1690694, 1690697 | `src/Dns/ProtonVPN.Dns/Resolvers/DnsOverHttpsResolverBase.cs` `ResolveForHostAsync` | A null result from `DnsMessage.Parse()` now throws `DnsException` and is no longer dereferenced in `ParseDnsResponseMessage()`. |
| 1690715 | `src/IssueReporting/ProtonVPN.IssueReporting/SentryInitializer.cs` | `Process.GetCurrentProcess()` in the `BeforeSend` hook is now disposed. |

## Generated code (exclude, do not patch)

Six null-dereference reports are in x:Bind code generated under
`src/Client/ProtonVPN.Client/obj/x64/Release/`: 1690678, 1690684, 1690690,
1690721, 1690727, 1690729. Recommendation: exclude `**/obj/**` in the
Coverity project settings.

## False positives (read and confirmed)

| CID | Location | Reason |
|-----|----------|--------|
| 1690688 | `src/Client/Logic/Announcements/ProtonVPN.Client.Logic.Announcements.EntityMapping/PanelMapper.cs` `Map` | `leftEntity` is null-checked at the top; the later `?.` operators are redundant, not a dereference of null. |
| 1690677 | `src/Client/ProtonVPN.Client/Models/Connections/ServerPingSource.cs` `ProbeHealthAsync` | The linked `CancellationTokenSource` is declared with `using`. |
| 1690689 | `src/Client/ProtonVPN.Client/UI/Overlays/HumanVerification/HumanVerificationOverlayView.xaml.cs` constructor | `HumanVerificationHttpClientFactory.GetHttpClient()` wraps a shared handler with `disposeHandler` defaulting to true, so disposing the client would break other users of that handler. Not disposing it is the safe choice; `HttpClient` holds no unmanaged state of its own. |
| 1690718 | `src/Dns/ProtonVPN.Dns/Resolvers/DnsResolverBase.cs` `ObserveAbandonedResolveTask` | The continuation runs with `OnlyOnFaulted`, so `t.Exception` is never null. |

## Not yet reviewed

- Data race reports: `GuestHoleManager` (1690693, 1690723), `KillSwitch`
  (1690720), `ServerHealthHistoryStore` (1690712), `FolderAppMonitor`
  (1690726). Need threading review and Windows testing.
- Uncontrolled search path (1690681, 1690695, 1690704, 1690706, 1690711) in
  `SystemProcesses` / `CommandLineCaller`: check whether executables are
  launched by bare name from elevated processes.
- Null reports in `NamedPipeAuthorizationMiddleware.GetNamedPipe` (1690682),
  `WebAuthnApi.AuthenticatorGetAssertion` (1690725), `BannerViewModel`
  (1690701), `ServerBrowserRow.UpdateMeasurement` (1690719).
- Logically dead code (1690686, 1690687, 1690692, 1690696, 1690699, 1690707,
  1690708, 1690724), missing base call (1690717), and the Low-impact Sigma
  findings (hard-coded secret, insecure random, weak hash, unused value).
