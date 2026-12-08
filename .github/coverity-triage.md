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
| --- | --- | --- |
| (none) | `src/Dns/ProtonVPN.Dns/Resolvers/DnsOverHttpsResolverBase.cs` `ResolveForHostAsync` | A null result from `DnsMessage.Parse()` now throws `DnsException` and is no longer dereferenced in `ParseDnsResponseMessage()`. Found while reviewing CIDs 1690694 and 1690697; this is a separate potential null dereference, not the reported nullable TTL issue. |
| (none) | `src/IssueReporting/ProtonVPN.IssueReporting/SentryInitializer.cs` `BeforeSend` | `Process.GetCurrentProcess()` created a `Process` per event and never disposed it; now disposed. Found while reviewing CID 1690715, which itself is a false positive (see Resource leak below). |
| 1690693, 1690723 | `src/Client/Logic/Connection/ProtonVPN.Client.Logic.Connection/GuestHole/GuestHoleManager.cs` | `_tcs` was checked, completed and cleared without a lock from both the connected path and `HandleDisconnection`, so two callers could race into a `NullReferenceException`; `ExecuteAsync` also re-read `_tcs` after awaiting `ConnectToGuestHoleAsync()`, when a Disconnected status may already have cleared it. The status dedupe (`_lastVpnStatus`) is now check-and-set under `_disconnectSync`, `_tcs` is taken and cleared under the lock, `ExecuteAsync` keeps a local reference, and `IsActive` uses `Volatile.Read`. |
| 1690720 | `src/ProtonVPN.Service/KillSwitch/KillSwitch.cs` `HandleKillSwitchModeChange` | Re-read `_lastVpnState` without the lock in each `case` guard, ignoring the snapshot the caller took; a concurrent state change could make every guard false and skip the firewall update. Now uses the snapshot. |
| 1690681, 1690695, 1690704, 1690706, 1690711 | `src/ProtonVPN.Common.Legacy/OS/Processes/SystemProcesses.cs`, `src/OperatingSystems/Processes/ProtonVPN.OperatingSystems.Processes/CommandLineCaller.cs` | Every launcher started `cmd.exe` by bare name, which Windows resolves in the application and current directories before `System32`, and `cmd.exe` in turn resolves the programs its commands name (`sc`, `route`, `netsh`) in its current directory first. A planted `cmd.exe` or `sc.bat` in the client's working directory would run instead; through `CommandLineCaller.ExecuteElevated` (used by `Service` for `sc config`) it would run elevated once the user accepted the UAC prompt. `cmd.exe` is now started from `Environment.SystemDirectory` by full path, and with `System32` as its working directory wherever it runs external programs. The unelevated `Execute` (only `start` with a full path, from `AppExitInvoker`) keeps its working directory so the restarted client's is unchanged. |
| 1690698 | `src/Api/ProtonVPN.Api/Handlers/TlsPinning/ReportBody.cs`, `CachingReportClient.cs` | TLS-pinning failure reports were deduplicated by a hash that never worked. `GetCertChainHash()` returned `byte[].ToString()` (always `"System.Byte[]"`), and `Value()` stored it on the original object but returned a new `ReportBody` whose hash was null. `CachingReportClient` therefore treated every report as a duplicate of the first, and sent only one pin-failure report per process, whatever the host or chain. The returned object now carries a real hex digest (SHA-256; it is a dedup key, not a security check), and the cache is a `HashSet` under a lock, because validation can run on several threads. Regression test: `CachingReportClientTest`. |
| 1690680, 1690705, 1690709 | `src/Common/ProtonVPN.Common.Core/Extensions/TimeSpanExtensions.cs`, `ConnectionManager.cs`, `ServerListGeneratorBase.cs` | Not security uses (retry/TTL jitter, server shuffling), but each was one `System.Random` shared by a singleton or a static, and `Random` is not thread-safe. `AddJitter` is called concurrently by API retries and DNS resolution; concurrent use can corrupt the generator so that it returns 0 forever, silently removing the jitter. Now `Random.Shared`. |
| 1690714 | `src/Crypto/ProtonVPN.Crypto/Sha1Calculator.cs` | SHA-1 is kept on purpose: the hash names existing per-user files, so changing the algorithm would orphan them, and it is not a security check. But the singleton shared one `SHA1` instance, which is not thread-safe; now the static `SHA1.HashData`. |

## Generated code (exclude, do not patch)

Six null-dereference reports are in x:Bind code generated under
`src/Client/ProtonVPN.Client/obj/x64/Release/`: 1690678, 1690684, 1690690,
1690721, 1690727, 1690729. Recommendation: exclude `**/obj/**` in the
Coverity project settings.

## False positives (read and confirmed)

| CID | Location | Reason |
| --- | --- | --- |
| 1690688 | `src/Client/Logic/Announcements/ProtonVPN.Client.Logic.Announcements.EntityMapping/PanelMapper.cs` `Map` | `leftEntity` is null-checked at the top; the later `?.` operators are redundant, not a dereference of null. |
| 1690718 | `src/Dns/ProtonVPN.Dns/Resolvers/DnsResolverBase.cs` `ObserveAbandonedResolveTask` | The continuation runs with `OnlyOnFaulted`, so `t.Exception` is never null. |
| 1690694 | `src/Dns/ProtonVPN.Dns/Resolvers/DnsOverHttpsTxtRecordsResolver.cs` `ParseDnsResponseMessage` | False positive (trace reviewed 2026-12-02). A null TTL is intentionally passed to `CreateDnsResponseWithAlternativeHosts`; `DnsResolverBase.GetTimeToLiveOrDefault` uses the default TTL with jitter when the nullable value is null or zero, and reads `.Value` only otherwise. |
| 1690697 | `src/Dns/ProtonVPN.Dns/Resolvers/DnsOverHttpsResolver.cs` `ParseDnsResponseMessage` | False positive (trace reviewed 2026-12-02). Same nullable TTL handling via `CreateDnsResponseWithIpAddresses` and `DnsResolverBase.GetTimeToLiveOrDefault`. The `is null or 0` guard prevents nullable unwrapping on the null path. |

## Data races (reviewed 2026-12-01)

| CID | Location | Verdict |
| --- | --- | --- |
| 1690693, 1690723 | `GuestHoleManager` | Fixed (see above). |
| 1690720 | `KillSwitch.HandleKillSwitchModeChange` | Fixed (see above). |
| 1690712 | `src/Client/Common/ProtonVPN.Client.Common.UI/ServerHealth/ServerHealthHistoryStore.cs` `Publish` | False positive. Every `EndpointHistory` field is accessed inside `lock (history)`; the event delegate is copied to a local and `_isDisposed` is `volatile`. |
| 1690726 | `src/ProtonVPN.Service/SplitTunneling/FolderAppMonitor.cs` `PrepareRuleAsync` | False positive for data races: all shared state is under `_sync`. Minor real issue alongside: `_lifetimeCancellation.Token` is read outside the lock and `Dispose()` disposes it, so a request during shutdown gets `ObjectDisposedException` not the "service is stopping" result. Cosmetic; not changed. |

## Resource leak (reviewed 2026-12-01)

| CID | Location | Verdict |
| --- | --- | --- |
| 1690715 | `src/IssueReporting/ProtonVPN.IssueReporting/SentryInitializer.cs` `Run` | Intended. The `IDisposable` returned by `SentrySdk.Init` is discarded, but since Sentry .NET 3.31.0 disposing it is optional: the SDK flushes on normal exit and on unhandled exceptions (this repo uses 7.0.1). |
| 1690677 | `src/Client/ProtonVPN.Client/Models/Connections/ServerPingSource.cs` `ProbeHealthAsync` | False positive. The only disposable, the linked `CancellationTokenSource`, is declared with `using`; the service caller comes from DI and is not owned here. |
| 1690689 | `src/Client/ProtonVPN.Client/UI/Overlays/HumanVerification/HumanVerificationOverlayView.xaml.cs` constructor | False positive in effect. The only disposable created is the `HttpClient` from `HumanVerificationHttpClientFactory`, which wraps a shared handler with the default `disposeHandler: true`, so disposing it would dispose the shared handler. Left to the GC it holds no unmanaged state; the WebView itself is closed in `CleanupWebView`. |

## Null dereference (reviewed 2026-12-01)

Eight first-party reports; six more are in generated `obj/` code (above).
1690694, 1690697, 1690688 and 1690718 are confirmed false positives
(see above).

| CID | Location | Verdict |
| --- | --- | --- |
| 1690682 | `src/ProcessCommunication/Service/ProtonVPN.ProcessCommunication.Service/NamedPipeAuthorizationMiddleware.cs` `GetNamedPipe` | Safe as written. The reflection over Kestrel internals returns null if an ASP.NET Core update renames those types; the resulting exception is caught in `AuthorizeAsync`, logged, reported, and answered with 500, so the check fails closed. |
| 1690701 | `src/Client/ProtonVPN.Client/UI/Main/Components/Banners/BannerViewModel.cs` `BeforeAnnouncementChange` | False positive. `_countdownTimer` is `readonly`, assigned in the constructor and dereferenced there; the later `?.` is redundant. |
| 1690719 | `src/Client/ProtonVPN.Client/UI/Main/ServerBrowser/ServerBrowserRow.cs` `UpdateMeasurement` | False positive. `CurrentLoss` only has a value when it came from `aggregate?.PacketLossPercent`, so `aggregate!` is non-null there. |
| 1690725 | `src/OperatingSystems/WebAuthn/ProtonVPN.OperatingSystems.WebAuthn/WebAuthnApi.cs` `AuthenticatorGetAssertion` | False positive. `ToManaged()` returns null only for an invalid handle, and `ApiHelper.Validate(result)` has already thrown on any failure `HRESULT`; the Win32 API returns `S_OK` only with an assertion. |

## Dead code and missing base call (reviewed 2026-12-05)

All nine are harmless; no code changes. The eight dead-code reports are
null-conditional operators that can never see null, so their null branch is
unreachable.

| CID | Location | Unreachable null branch |
| --- | --- | --- |
| 1690686 | `src/Client/ProtonVPN.Client/Extensions/WindowExtensions.cs` `IsControlInWindow` | `window?.Content` after `window?.AppWindow is not null` already proved `window` non-null. |
| 1690687, 1690707 | `src/Client/Settings/ProtonVPN.Client.Settings/Migrations/GlobalSettingsMigrator.cs` `MigrateSplitTunnelingApps`, `MigrateSplitTunnelingIps` | `?.Where` on a list returned early when null. |
| 1690692, 1690696 | `src/Client/ProtonVPN.Client/Services/Activation/MainWindowActivator.cs` `InvalidateWindowState`, `InvalidateWindowPosition` | `typeof(MainWindow)?.Name`; `typeof` is never null. |
| 1690699 | `src/Client/ProtonVPN.Client.Core/Services/Activation/Bases/WindowActivatorBase.cs` `OnEscapeAccelerator` | `typeof(TWindow)?.Name`. |
| 1690708 | `src/Client/Logic/Announcements/ProtonVPN.Client.Logic.Announcements.EntityMapping/ProminentBannerMapper.cs` `Map` | `leftEntity?.` after the `leftEntity is null` return (same as 1690688). |
| 1690724 | `src/Api/ProtonVPN.Api/Handlers/LoggingHandler.cs` `GetFormattedResponse` | `response?.StatusCode` inside the `response == null` ternary's non-null arm. |

1690717 (`ConnectionPageViewModelBase.OnActivated` does not call the base) is
intentional. The only base implementation, `ActivatableViewModelBase.OnActivated`,
calls `InvalidateAllProperties()`; this override replaces that with a targeted
refresh (`IsActive`, then either `FetchItems()` or the active-connection,
maintenance and restriction updates). No class in between overrides it.

## Low-impact Sigma findings (reviewed 2026-12-05)

The fixed ones are listed under "Fixed". The rest are false positives.

| CID | Location | Reason |
| --- | --- | --- |
| 1690679 | `src/Configurations/ProtonVPN.Configurations/Defaults/DefaultConfiguration.cs` | "Hard-coded secret": the server-validation public key and the published guest-hole password (`guest`). Neither is a secret. |
| 1690683 | `src/OperatingSystems/WebAuthn/ProtonVPN.OperatingSystems.WebAuthn/PInvoke.cs` | WebAuthn API constant names (`hmac-secret`, `public-key`). |
| 1690691 | `src/Client/Common/ProtonVPN.Client.Common.UI/Controls/ScramblingTextControl.xaml.cs` | A text animation; per-control instance used only on the UI thread. |
| 1690722 | `src/ProtonVPN.Service/Firewall/PermittedRemoteAddress.cs` `Add` | The `staleAddresses = []` initializer is always overwritten before the only read. Harmless. |

## Still reported in the 2026-12-07 scan

| CID | Location | Verdict |
| --- | --- | --- |
| 1690693 | `GuestHoleManager.IsActive` | The `_tcs` race behind this report was fixed, and CID 1690723 is gone, but Coverity still reported the getter: it read `_isActive` with `Volatile.Read` while every write holds `_disconnectSync`. A volatile read of a `bool` was safe, so this was not a live bug. The getter now takes the lock too; the lock only guards field updates, so this cannot deadlock. |

## Not yet reviewed

Nothing outstanding as of the 2026-12-07 scan.
