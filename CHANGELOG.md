# Changelog

## [Unreleased]

### Added
- **Closed-network HTTP/1.1 `CONNECT` proxy and custom Root CA support:** added `ClosedNetwork` (`WESTYX_CLOSED_NETWORK`), `ProxyPort` (`WESTYX_PROXY_PORT`, default `24790`), `ProxyUrl` (`WESTYX_PROXY_URL`), and `CaCertFile` (`WESTYX_CA_CERT`) to `NexusConfig` and `NexusOptions` (both standalone and dependency-injection paths). Custom CA certificates are stored as immutable DER bytes so they survive `IHttpClientFactory` handler rotation, augment system roots via `X509ChainTrustMode.CustomRootTrust` with `RevocationMode = NoCheck`, enforce `id-kp-serverAuth` EKU (`1.3.6.1.5.5.7.3.1`), and immediately reject missing certificates and hostname mismatches. Proxy and CA settings apply exclusively to Nexus API/SSE clients (leaving `WifTokenSources.MetadataClient` and `EntraTokenClient` untouched), reject non-`https://` endpoints when a proxy is active, reject and redact `ProxyUrl` userinfo, and enforce `1..65535` port validation even when disabled.

### Changed
- **Fail-closed injected HTTP client/handler guard:** supplying `NexusConfig.HttpClient` or `NexusConfig.StreamHandler` alongside an active resolved proxy or `CaCertFile` now throws `NexusConfigException`. Note: `westyx dev run` injects `WESTYX_CLOSED_NETWORK=true`, which will fail fast on applications injecting a custom `HttpClient` or `StreamHandler`.

## [0.24.0] - 2026-12-11

### Changed
- **Breaking - `Microsoft.Extensions.*` floor raised to `10.0.0`:** Raised all shipped `Microsoft.Extensions.*` package dependencies (including `Microsoft.Extensions.Configuration.Binder`) from `8.0.0` to `10.0.0` to match `TargetFrameworks=net10.0`. Consumers opting into the configuration binding source generator (`EnableConfigurationBindingGenerator`, Native AOT, or trimmed publish) now get the .NET 10 generator without `CS9270` warnings or reflection fallback. **Migration:** raise any direct `Microsoft.Extensions.*` references in your application to `10.0.0` or newer to avoid NuGet `NU1605` downgrade errors.
- **Package validation baseline:** Set `PackageValidationBaselineVersion` against published NuGet.org packages so `dotnet pack` catches accidental public API breaks automatically.

## [0.23.1] - 2026-12-06

### Fixed
- **WIF `auto` detection order:** check `$AWS_WEB_IDENTITY_TOKEN_FILE` and `$AZURE_FEDERATED_TOKEN_FILE` before `/var/run/secrets/kubernetes.io/serviceaccount/token`, so EKS IRSA and AKS Workload Identity pods using `WifProvider.Auto` select `aws` or `azure` (including Entra ID `client_assertion` exchange when `Audience` is `api://<client-id>`) instead of the mounted Kubernetes ServiceAccount token.

### Changed
- **Upgrade note (`WifProvider.Auto` on EKS IRSA / AKS pods):** pods that mount both the default Kubernetes ServiceAccount token and `$AWS_WEB_IDENTITY_TOKEN_FILE` or `$AZURE_FEDERATED_TOKEN_FILE` now send the cloud-projected token (or Entra ID access token when `Audience` is `api://...`) instead of the ServiceAccount token. Deployments relying on a `kubernetes` trust policy matched to the ServiceAccount token should either update the trust policy or set `Provider = WifProvider.Kubernetes` explicitly.

## [0.23.0] - 2026-12-05

### Added
- **AKS Workload Identity Entra ID `client_assertion` exchange (`provider=azure`, and `provider=auto` when Azure federated identity is selected):** when `AZURE_FEDERATED_TOKEN_FILE` points to an existing file and `WifConfig.Audience` starts with `api://`, the SDK validates `WifConfig.Audience`, `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, and `AZURE_AUTHORITY_HOST` (HTTPS-only), reads the projected JWT fresh on every refresh, and exchanges it at `${AZURE_AUTHORITY_HOST}/${AZURE_TENANT_ID}/oauth2/v2.0/token` (`grant_type=client_credentials`, `client_assertion_type=urn:ietf:params:oauth:client-assertion-type:jwt-bearer`, `scope=<audience>/.default`) for an Entra ID v2.0 access token. Refuses HTTP redirects, disables cookies, enforces a 10 s timeout and 64 KiB response cap, and redacts response bodies and assertions from error messages. When `WifConfig.Audience` does not start with `api://`, the existing direct `$AZURE_FEDERATED_TOKEN_FILE` path is preserved.

## [0.22.3] - 2026-11-30

### Changed

- Published all six packages (`WestyxNexus`, `WestyxNexus.Extensions.Configuration`, `WestyxNexus.Extensions.DependencyInjection`, `WestyxNexus.FeatureManagement`, `WestyxNexus.OpenFeature`, `WestyxNexus.Wif.Aws`) to NuGet.org with `.snupkg` symbol packages and Source Link metadata pointing to `https://github.com/westyxdev/nexus-sdk-dotnet`.

## [0.22.1] - 2026-11-27

### Added
- Send `X-Nexus-SDK: dotnet/<version>` telemetry header on all outbound Nexus HTTP requests (`/v1/sync`, `/v1/flags/evaluate-ab`, `/v1/secrets`, `/v1/auth/token-exchange`) and `/v1/stream` SSE handshakes, derived automatically from the assembly's informational version (excluding cloud metadata/IMDS requests).

## [0.22.0] - 2026-11-25

### Added
- `NexusClient.HaltReason` (`NexusHaltReason`: `Unauthorized`, `NotFound`, `TenantDeleted`, `ServiceLocked`) and `NexusClient.Degraded`. A 401, 404 or 410 `tenant_deleted` from a sync or the stream halts the background refresh and the stream; they retry once every five minutes, and the first successful sync clears the halt. `FallbackReason.Halted` reports it to the stream observer.
- `NexusTenantDeletedException`, a `NexusApiException` for HTTP 410 `tenant_deleted`.
- `NexusAbAddonNotAvailableException.Code` (`"ab_testing add-on not active"`).
- `NexusConfigurationProvider` implements `IDisposable`; a configuration root disposes the client its source created.

### Changed
- Public methods throw `ObjectDisposedException` after the client is disposed. `DisposeAsync` cancels and awaits background syncs, session refreshes and the stream (up to five seconds); readers keep serving the last snapshot.
- On the dependency-injection path each request and each stream connection takes a fresh `IHttpClientFactory` client, so handler rotation and `ConfigureHttpClient(NexusHttpClientNames.Stream)` apply. `AddWestyxNexus(NexusConfig)` no longer registers `NexusConfig.LoggerFactory` or `NexusConfig.Observer` in the container; they go to that client only.
- Stream events are coalesced: at most one sync runs and one more is queued, and the stream keeps reading while it runs.
- `auth_expiring` renews the WIF session at once (at most once a minute) and moves an open stream onto it. A 423, 403 `environment_disabled` or 410 from the token exchange propagates even with an API key configured; caller cancellation propagates as `OperationCanceledException`.
- A 403 from `EvaluateABAsync` is `NexusAbAddonNotAvailableException` only with the add-on code; any other 403 is a `NexusApiException`. `EvaluateABAsync` and the write methods record a 423, a 429 `Retry-After` or quarantine like a sync does.
- `GetSecretFilePath`, `SetSecretAsync`, `DeleteSecretAsync` and `DeleteSecretVersionAsync` refuse a public key and a frontend service like `GetSecret` does.
- The OpenFeature provider keys targeted results by targeting key and attributes, and holds targeted evaluation after a 401, 404 or 410. `ResolveDoubleValue` answers `TYPE_MISMATCH` for an integer beyond +-2^53; inside a structure, an integer outside `int` but within +-2^53 is a number.
- The base URL must be `https`, or `http` on loopback; a URL with user information is refused. The Azure IMDS audience must be `api://<client-id>` with no whitespace.

### Fixed
- The service kind from the session is known before the first sync, and a sync without `service_kind` keeps the known kind.
- Sync subscribers register once: options resolved per scope or per reload, and configuration sources rebuilt by `ConfigurationManager`, no longer add a callback each time.
- No file secret is written after disposal; a rotated file secret is written before the previous one is removed; a removed secret directory is re-created.
- Quarantine deadlines are clamped to 5 s - 24 h on every path, including the stream.
- Response bodies of `EvaluateABAsync`, WIF token files and `dev-credentials.json` are read up to a size cap through one handle.
- SDK HTTP handlers send no cookies; the SDK-created stream client is disposed when a consumer `HttpClient` is supplied.
- WIF credentials do not serialise or print their secret; AWS SigV4 refuses line breaks and invalid region names; metadata timeouts are `NexusWifNotConfiguredException`.

## [0.21.1] - 2026-11-19

- **SSE restart after `423 service_locked`:** resets the internal stream cancellation state when the stream exits on `423`, allowing a subsequent `ConnectStream()` call to reconnect after the lockdown is lifted.

## [0.21.0] - 2026-11-19

- **HTTP 423 `service_locked`:** adds `NexusServiceLockedException` and `FallbackReason.ServiceLocked`; stops SSE reconnects immediately and halts background sync retries until an explicit sync succeeds.
- **OpenFeature provider:** suppresses repeated `evaluate-ab` requests while the service is locked down, serving the cached snapshot as `STALE`.
- **Target framework (`net10.0`):** drops `net8.0` (reached end of support on 2026-11-10); all six packages now target `net10.0` (LTS).
- **Path hardening:** validates fully-qualified canonical paths in `DevCredentialsFile` and `SecretDirectoryCleanup`.

## [v0.20.2] - 2026-11-12

### Fixed
- The OpenFeature provider stops calling `EvaluateABAsync` while the environment is switched off: a `NexusEnvironmentDisabledException` serves the snapshot as `STALE`, logs one warning (event 203), and holds every further targeted request - for any identity - for the `AddonSuppression` window; a successful evaluation clears it. It sent a request for every new identity.

## [v0.20.1] - 2026-11-11

### Fixed
- A successful stream connection resets the consecutive-failure count and the backoff. Before, transport errors separated by healthy connections added up to a `MaxErrors` fallback, and the reconnect delay climbed to 30 s for the life of the process.
- The first retry after the cooldown waits 1 s instead of continuing the previous backoff.

## [v0.20.0] - 2026-11-11

### Added
- `NexusEnvironmentDisabledException`, a `NexusApiException` for HTTP 403 `environment_disabled`, raised by every call and by the WIF token exchange. While it holds, the background refresh retries every five minutes and the stream falls back to polling (`FallbackReason.EnvironmentDisabled`) instead of retrying at its usual pace; the first successful sync restores both.
- `NexusApiException.StatusCode` and `NexusApiException.ErrorCode`, read from the response's `error` field.
- `NexusClient.SyncErrors` lists the resources the server left out of the last sync; each is logged as a `Warning` (EventId 14) when it first appears. `NexusConfig.LogSyncErrors` / `NexusOptions.LogSyncErrors` turns the warning off.
- A startup summary (EventId 3) names the configs, secrets and flags the first sync delivered, never a value. Without a `LoggerFactory`, `WESTYX_NEXUS_LOG_STARTUP=1` (`NexusConfig.LogStartupEnvironmentVariable`) writes it to standard error.
- CI runs the `net10.0` build on the .NET 11 runtime.

### Changed
- `NexusApiException` is no longer sealed.

### Fixed
- Concurrent syncs - a caller's, the background refresh and a stream-triggered one - apply their responses one at a time, so an older response can no longer replace a newer one.

## [v0.19.0] - 2026-10-21

### Breaking
- **`WestyxNexus.OpenFeature` targets the OpenFeature .NET SDK 2.x** (`[2.0.0,3.0.0)`) instead of 1.x. **Migration:** update `OpenFeature` to 2.x and call the client's 2.x methods - `GetBooleanValue` becomes `GetBooleanValueAsync`, and the same for the string, double, integer and object getters.

### Added
- Every `IStreamObserver` hook has an empty default; an observer implements only the hooks it needs.
- A cancelled OpenFeature evaluation stops waiting for a targeted (AB) lookup.

### Fixed
- `IsStreamConnected` is `false` while the stream is down - during backoff, fallback, rate-limit and quarantine waits - not only after disposal.
- While the stream is down, the client syncs once per TTL, so values read through `IConfiguration` or bound options keep refreshing.
- With `enableStream: false` / `EnableStream = false`, `AddWestyx`, `builder.AddWestyxNexus` and `services.AddWestyxNexus` sync once per TTL instead of never refreshing those values.

## [v0.18.0] - 2026-09-30

### Added
- An unset or empty `NexusConfig.BaseUrl` / `NexusOptions.BaseUrl` is read from `WESTYX_SERVICE_ENDPOINT`; `NexusConfig.ServiceEndpointEnvironmentVariable` names it. `NexusClient.CreateAsync` and `AddWestyxNexus` share one rule.

### Changed
- `NexusConfig.BaseUrl` is `string?` and no longer `required`. Existing initializers compile unchanged; reading the property may raise a nullable warning.

## [v0.17.0] - 2026-08-29

### Breaking
- **`NexusOptions.LoggerFactory`, `NexusOptions.Observer` and `WifOptions.CredentialSource` are removed.** A service-typed property on a configuration-bindable type produced seven `SYSLIB1100`/`SYSLIB1101` warnings for any consumer using the config-binding source generator - the binder can never construct an `ILoggerFactory`, `IStreamObserver` or `IWifCredentialSource` from configuration, so a consumer using `TreatWarningsAsErrors` (or unable to tell an expected warning from a real gap) had no way to build cleanly. **Migration:** register the service in the container instead - `services.AddSingleton<IStreamObserver, MyObserver>()`, `services.AddSingleton<IWifCredentialSource, MySource>()`, or `services.AddSingleton(myLoggerFactory)` - and `AddWestyxNexus` resolves it from there. `AddWestyxNexus(NexusConfig)` still accepts `NexusConfig.LoggerFactory`/`.Observer` and registers them into the container for you; `WifConfig.CredentialSource` on that same path is unaffected, since `NexusConfig`/`WifConfig` were never configuration-bindable and never carried the warning.

## [v0.16.0] - 2026-08-14

### Breaking
- **The `aws_iam` provider ships in its own package, `WestyxNexus.Wif.Aws`, and is selected as a credential source.** `WestyxNexus` no longer depends on `AWSSDK.Core`, so only a consumer who uses `aws_iam` carries the AWS SDK's core assembly. `WifProvider.AwsIam` and `WifConfig.AwsRegion` are removed, and `aws_iam` is no longer accepted as a `Provider` value in configuration. **Migration:** reference `WestyxNexus.Wif.Aws`, then in code `Wif = new WifConfig { Enabled = true, CredentialSource = AwsIamCredentialSource.Create("eu-central-1") }`, or on the dependency-injection path call `services.AddWestyxNexusAwsIam("eu-central-1")` and remove `"Provider": "aws_iam"` and `"AwsRegion"` from `appsettings.json`. A configuration that still names `aws_iam` throws at startup with the package to add and the call to make; the region moves to that call. The exchange body, the signed header set and the `X-Nexus-Server-ID` binding are unchanged, and the SDK's logs and its `wif.provider` span attribute still read `aws_iam`.
- **Removing `WifProvider.AwsIam` shifts the numeric values of `Gcp`, `Azure` and `Developer`.** The wire spellings and the C# member names are what the SDK reads and writes, so this affects only code that casts the enum to or from an integer. **Migration:** use the member names.
- **`NexusClient.KeyType` returns a `KeyType` and `NexusClient.Kind` a `ServiceKind`**, instead of the wire strings. `KeyType` is `Secret`, `Public` or `None` - the last for a WIF-only client, which used to report an empty string. `Kind` is `Frontend`, `Backend` or `Unknown`, the last covering both "not yet synced" and a kind this SDK version does not recognise, so a kind added to the platform cannot make an existing client throw on a read. **Migration:** `client.KeyType == "pk"` becomes `client.KeyType == KeyType.Public`, and `client.Kind == "frontend"` becomes `client.Kind == ServiceKind.Frontend`; `client.KindName` carries the value the backend sent, for a caller that needs the string itself.
- **`INexusLogger` and `NexusConfig.Logger` are removed.** **Migration:** set `NexusConfig.LoggerFactory` to an `ILoggerFactory`; the dependency-injection path uses the application's own.
- **`ServiceKind` is an enum, replacing the class of string constants of the same name.** **Migration:** `ServiceKind.Frontend` and `ServiceKind.Backend` keep their spelling and are now enum members; a caller comparing them to a string uses `NexusClient.KindName`.
- **`GetSecretAsync` is `GetSecret` and returns a `string`.** It reads the in-memory cache and never made a network call, so the `Task` only promised asynchrony the method could not deliver. It pairs with `GetSecretFilePath`, which has always been synchronous. **Migration:** drop the `await` and rename - `await client.GetSecretAsync("k")` becomes `client.GetSecret("k")`. The three exceptions are unchanged, and now arrive at the call site rather than at an `await`.
- **`GetAllConfigs` and `GetAllFlags` return a read-only map that is the same instance until the next sync**, rather than a fresh copy on every call - measured at a thousand keys, a call cost 16.6 µs and 31 KB. The returned map does not update when the cache does; read it again after a sync. **Migration:** a caller that cast the result back to `Dictionary<,>` and mutated it - which affected only that copy before - now gets an `InvalidCastException`; copy the map yourself if you need a mutable one.

### Security
- **A request carrying a credential no longer follows a redirect.** Every client the SDK owns - the sync client, the SSE client, and both `IHttpClientFactory`-named clients on the dependency-injection path - sets `AllowAutoRedirect = false`. The runtime strips `Authorization` across a cross-origin redirect but forwards custom headers, so a `302` used to deliver `X-Nexus-API-Key` to whatever host the response named. A Nexus endpoint never redirects, so a redirect now surfaces as an error. **Rotate any service key used against an endpoint that could have returned a redirect.**
- **The secret guards read the backend's `key_type` as well as the key's prefix.** A key is treated as public when either signal says so. A public key without the `wxp_` prefix - a legacy `pk_live_` key - previously passed a check whose purpose is not to depend on the key's spelling; `KeyType` reports the same effective answer the guards use.

### Fixed
- **The `aws_iam` server-id and the `Host` header are one expression, and both carry a non-default port.** The backend validates the signed `X-Nexus-Server-ID` against the request's own `Host`, exactly. The SDK signed `Uri.Host` and sent a portless `Host`, so on any endpoint reachable at a non-default port the two disagreed with the backend and `aws_iam` failed with an unexplained `401`. Both are now `Uri.Authority`, which in .NET carries a non-default port, normalises an explicitly written `:443` or `:80` away, and never contains userinfo.
- **A developer credential that expires inside the refresh window is refused, with the command that renews it.** An entry 30 seconds from expiry used to be installed and then treated as expiring-soon by the very next request, so every request re-read `dev-credentials.json` and ran the whole refresh path. `WESTYX_DEV_TOKEN` is judged by the same cutoff, and the probe and the acquire path now agree about it.
- **Every endpoint is composed from the base URL rather than substituted into the sync URL.** `string.Replace` rewrote every occurrence, so a base URL whose own path ended in `/v1/sync` produced a doubly-rewritten endpoint. A query string in the base URL is also no longer carried into the middle of the composed path.
- **A sync `429` reaches the caller as `NexusRateLimitedException` and reports the server's `Retry-After`.** It was an `InvalidOperationException`, which is not part of the SDK's hierarchy and cannot be caught by type, and the header was ignored - so the next read past the TTL retried immediately. The background refresh now waits out the indicated delay. The same change applies to an unexpected sync, stream or evaluate-ab status and to an undecodable body, all of which are now `NexusApiException`.
- **Every retry and reconnect delay is spread by up to 20%.** A fleet restarted together, or reconnecting after one shared outage, retried in lockstep and arrived as a synchronised burst. The configured schedule is unchanged and still exact; only the wait is jittered, and only upwards, so a server-directed `Retry-After` is still honoured.
- **The SSE line-length cap is enforced while the characters arrive.** It was checked on the string the framework's reader had already buffered in full, so a server that never sent a newline was bounded only by memory. The stream's `429` body is now read under the same byte cap as every other body.
- **`Dispose` is idempotent and safe under concurrency.** Two threads disposing at once could reach `Cancel()` on an already-disposed token source.
- **`GetSecretAsync` reads the snapshot after the freshness check**, like every other reader, so a sync that has just completed is visible and the kind check and the lookup cannot see two different snapshots.
- **`builder.AddWestyxNexus(config)` and the `IConfiguration` provider no longer risk a deadlock on a host with a `SynchronizationContext`.** Both are synchronous by framework contract and now run the initial sync on the thread pool, so a WPF, WinForms or MAUI host blocks rather than deadlocks.

### Added
- **OpenTelemetry tracing and metrics.** One `ActivitySource` and one `Meter`, both named `Westyx.Nexus` - `NexusDiagnostics.Name`. Spans: `nexus.sync`, `nexus.token_exchange`, `nexus.evaluate_ab`. Instruments: `westyx.nexus.syncs`, `westyx.nexus.sync.duration` and `westyx.nexus.session.refreshes`, tagged with the outcome. Both are inert until something subscribes.
- **The packages are trim- and Native-AOT-compatible**, and say so with `IsAotCompatible`. Every JSON call routes through a source-generated `JsonSerializerContext`, so a trimmed or AOT application gets correct behaviour rather than a runtime failure. `AddWestyxNexusSecrets<T>` carries `[RequiresUnreferencedCode]` and `[RequiresDynamicCode]`: binding an arbitrary options type is a generic call the configuration binding generator cannot generate for, so that one path stays reflection-based and now says so at the call site.
- **XML documentation ships in all six packages.** The source was densely documented and none of it reached a consumer's IntelliSense, because no `.xml` was produced or packed.
- **Symbol packages and Source Link.** Each package has a `.snupkg` and carries its commit, so a consumer can step into the SDK from their own debugger.
- **`NexusRateLimitedException.RetryAfter`**, clamped to the window the SDK will itself act on.
- **`IWifCredentialSource.Name`** - the name a credential source reports in the SDK's logs and in the `wif.provider` span attribute. It has a default of `custom`, so an existing implementation needs no change; the `aws_iam` source names itself.

### Changed
- **`OpenFeature` is pinned to `[1.6.0, 2.0.0)`** instead of the floating `1.*`. A floating version makes restore non-deterministic and the published dependency range unstable, and the provider contract is a major-version boundary.
- **`NexusConfig.ApiKey` and `NexusOptions.ApiKey` carry `[JsonIgnore]` and `[IgnoreDataMember]`**, so a serialized configuration - through either System.Text.Json or Newtonsoft.Json - contains the base URL and not the key. Serilog's `{@Config}` destructuring honours neither attribute: log a config as `{Config}`, not `{@Config}`.

## [v0.15.0] - 2026-08-08

### Breaking
- **`WIFConfig` is `WifConfig`, `WIFProvider` is `WifProvider`, and `WIFConfig.AWSRegion` is `WifConfig.AwsRegion`.** The Framework Design Guidelines PascalCase an acronym longer than two letters. **Migration:** mechanical renames; the compiler names every site.
- **`WifConfig.Provider` is a `WifProvider` enum, not a `string?`.** `Provider = "kubernetes"` becomes `Provider = WifProvider.Kubernetes`, and `WifProvider.Auto` is the default. **Migration:** replace the string literal with the enum member. A value that is not a declared member - which a cast or a parse can still produce, since a C# enum is not closed at runtime - throws `ArgumentOutOfRangeException` at construction, listing the valid values.
- **`NexusOptions.Wif` is a `WifOptions`, not a `WifConfig`.** `WifOptions` is the configuration-bindable form and its `Provider` is a `string`, so it binds correctly from `appsettings.json`; the accepted spellings are the wire names (`aws_iam`) and the C# member names (`AwsIam`), case-insensitively. An unknown value throws `ArgumentException` naming the property. **Migration:** on the dependency-injection path, write `o.Wif = new WifOptions { Enabled = true, Provider = "aws_iam" }`; `services.AddWestyxNexus(NexusConfig)` converts a `WifConfig` for you.
- **`WifConfig.Provider = WifProvider.AwsIam` combined with a credential source throws at client construction.** This combination previously took the bearer path and never signed an STS request. **Migration:** remove one of the two.

### Added
- **`IWifCredentialSource` and the `WifCredential` hierarchy.** A credential source can now express a signed, server-bound request as well as a bearer token, so a provider the SDK does not natively produce no longer requires a change to the SDK. The SDK supplies the server-id the signed request binds to, so a caller never has to restate it. `WifCredentialSource.FromOidcToken(...)` wraps an existing token delegate.
- **The `developer` provider.** Credentials issued by `westyx dev setup` are picked up automatically - last in the auto-detect chain, so a real cloud identity always wins where one exists - and used directly as the bearer, with no token exchange. `WESTYX_DEV_TOKEN` takes precedence over the CLI's credentials file. An expired credential fails closed with a message naming the command that renews it.
- **`services.AddWestyxNexus(IConfiguration section)`**, e.g. `services.AddWestyxNexus(builder.Configuration.GetSection("Nexus"))`.
- **An `IWifCredentialSource` registered in the container is used automatically** on the dependency-injection path; an explicitly set `WifOptions.CredentialSource` wins over it.

### Deprecated
- **`WifConfig.TokenSource`** is `[Obsolete]` for one release. Replace it with `CredentialSource = WifCredentialSource.FromOidcToken(...)`. When both are set, `CredentialSource` wins.

## [v0.14.0] - 2026-08-05

### Breaking
- **A configuration value that cannot be meant is now rejected at construction with `NexusConfigException`, naming the option**, instead of being silently replaced. Four shapes are affected: a zero or negative `Ttl`, `StreamIdleTimeout`, `StreamConnectTimeout` or `PooledConnectionLifetime`; an empty `SseReconnectCooldown` array; and a `SseReconnectCooldown` entry below 1, which names the offending index. `null` still means "use the default" on every one of them. **Migration:** if you pass `Ttl = TimeSpan.Zero` to mean "default", pass `null`; if you pass `SseReconnectCooldown = []` to mean "default", pass `null`; a cooldown entry of `0` or a negative number was previously clamped to one minute and must now be at least `1`.
- **An integer inside an OpenFeature structure or array resolution that does not fit `Value`'s 32-bit integer slot is carried as its exact decimal string** rather than as a `double`. A consumer reading such a field with `AsDouble` or `AsInteger` now reads `null` and must use `AsString`. **Migration:** for a field that may exceed `int.MaxValue`, read `AsString` and parse it as a `long`; ordinary integers and fractional numbers are unaffected and still resolve as `AsInteger` and `AsDouble`. The scalar `ResolveIntegerValue` continues to answer `TYPE_MISMATCH` for such a value - the two paths differ on purpose.

### Security
- **A file-type secret is materialised into a private per-client directory, created `0700`, and the file itself is created exclusively at `0600`.** The mode is applied by the creating call, so a file already present at the target path can no longer receive the secret at its own looser mode, and a symbolic link at that path is replaced rather than followed - .NET has no `O_NOFOLLOW` equivalent, and the private directory is what makes exclusive creation trustworthy. The path shape changes: it is now `<temp>/nexus-secrets-<random>/nexus-<keyhash>-<valuehash>`, still carrying neither the key name nor the value, and still stable while the value is unchanged. If you cache the path returned by `GetSecretFilePath`, note it is unique per client instance and must not be persisted beyond the client's lifetime. Windows has no `0600` equivalent; the directory and its files inherit the user-scoped temp ACL. **Rotate any secret whose file may have been readable by another local user on a shared host.**
- **Materialised secrets no longer survive a process that exits without disposing the client.** A process-exit hook removes any directory `Dispose` did not reach. A process killed by a signal may still leave one behind; it is `0700` with `0600` files inside.

### Fixed
- **A throwing `IStreamObserver` callback can no longer break the SDK's own control flow.** All observer invocations go through one guarded dispatcher that absorbs the fault and logs it with the hook name. Two paths were reachable defects: `OnDisconnected` is invoked from inside the reconnect loop's `catch`, so a throwing callback ended the stream for the lifetime of the process - silently, with no reconnect and no fallback - and `OnEvent` sits on the read path, where a throw was counted as a transport error, so three of a consumer's own callback faults pushed a healthy connection to TTL polling. A source guard fails the build if a hook name appears outside the dispatcher.
- **A billing `402` throttles the background refresh instead of halting it.** The refresh slows to one attempt every five minutes and any success clears the state, including a `304 Not Modified`, so settling the invoice restores service on its own. Previously one `402` left the process serving a frozen cache until it restarted, unless the application called `SyncAsync` itself. `BillingOverdue` reports the same state as before.
- **A server-supplied quarantine expiry is clamped to 24 hours.** It was stored as received, so one absurd `expires_at` could suspend the background refresh for the lifetime of the process.
- **The SSE stream has a connect deadline and an idle deadline.** A connection reaped by a load balancer, or left open by a wedged server, used to block the read indefinitely while `IsStreamConnected` still reported true - and because the failure counter only advances on an exception, there was no reconnect, no `OnDisconnected` and no `OnFallback`, so live updates stopped with nothing reporting it. `StreamConnectTimeout` (default 10 s) bounds the whole connect-to-headers phase and `StreamIdleTimeout` (default 90 s) is reset by every line received, keepalive comments included, sized against the backend's 30-second `: ping`.
- **An unexpected fault in the stream loop is logged instead of vanishing.** The loop runs on a discarded `Task`, where an escaping exception became an unobserved `Task` exception that .NET ignores by default.

### Added
- **`NexusConfig.StreamIdleTimeout` and `NexusConfig.StreamConnectTimeout`**, both also on `NexusOptions` for the dependency-injection path.
- **`NexusConfigException`**, carrying the offending option name.

## [v0.13.0] - 2026-08-03

### Added
- **`builder.AddWestyxNexus(config)`** (`WestyxNexus.Extensions.Configuration`) wires the SDK from one call: Nexus configs reach `IConfiguration` **and** the `NexusClient` is registered in the container, both from a single client. `IOptions<T>` binding, `AddWestyxNexusSecrets<T>()`, `AddWestyxNexusFeatureManagement()` and an injected client then share one cache, one sync loop and one SSE connection. Reported by a .NET developer who wired the packages the way the documentation described and found that the two dependency-injection packages could not see the client the configuration source had created - the configuration source keeps its own, so binding secrets or feature management alongside it threw `No service for type 'Westyx.Nexus.NexusClient'`. Combining `builder.Configuration.AddWestyx(config)` with `services.AddWestyxNexus(...)` does work and is what the README used to lead to, but it runs two clients: two syncs, two poll loops and two SSE connections for one application. The new call rejects a second client registration rather than silently choosing one. It creates its client with a blocking initial sync, as the configuration source always has, so it does not use `IHttpClientFactory` and does not pick up the application's `ILoggerFactory` automatically - set `NexusConfig.PooledConnectionLifetime` and `NexusConfig.LoggerFactory`, or use `services.AddWestyxNexus(...)` when Nexus values are not needed in `IConfiguration`.
- **`services.AddWestyxNexus(NexusConfig config)`** - the same configuration object the configuration source takes, so it no longer has to be retyped into `NexusOptions`. `HttpClient`, `StreamHandler` and `PooledConnectionLifetime` are rejected by name: `IHttpClientFactory` owns all three on that path, and accepting them would mean ignoring them.
- **`NexusOptions.LoggerFactory`** sends SDK diagnostics somewhere other than the application's logging pipeline. Null - the default - keeps the previous behaviour of using the application's `ILoggerFactory`.

### Fixed
- **`AddWestyxNexusSecrets<T>()` and `AddWestyxNexusFeatureManagement()` now name the call to make** when no client is registered. Both used to surface the container's `No service for type 'Westyx.Nexus.NexusClient' has been registered`, which does not say which registration is missing, and the failure arrives on first use rather than at startup.
- **The client `builder.AddWestyxNexus(config)` creates is disposed with the host**, releasing its SSE connection, its polling timer and its file-secret temp files. If you create a client yourself, register it as `services.AddSingleton(_ => client)`: the container disposes what a factory returns, and does not take ownership of an instance passed to `AddSingleton(client)`. The wiki and the public documentation previously described the latter as sufficient; a service registered that way is not disposed, so a long-running host that followed it kept the client alive until process exit.

## [v0.12.1] - 2026-07-31

### Fixed
- **An OpenFeature boolean resolution now reports its `Variant`**, as the string resolutions already did, carrying the resolved value as `"true"` or `"false"`. Every SDK in the Westyx Nexus suite reports the string form of the resolved value, so a consumer grouping evaluations by variant sees one spelling per value across services written in different languages. Lowercase rather than `bool.ToString()`, which renders `"True"`.

## [v0.12.0] - 2026-07-31

### Breaking
- **A boolean OpenFeature evaluation with a targeting key now performs a network call and returns per-user results.** A consumer who has been passing a `targetingKey` - harmlessly ignored until now - starts getting targeted values. Pass an evaluation context without a targeting key for the previous uniform behaviour.
- **An OpenFeature boolean evaluation of a flag that is not in the snapshot returns `FLAG_NOT_FOUND`** instead of resolving the caller's default with a successful reason. A mistyped flag key used to be indistinguishable from a flag deliberately turned off.
- **Successful OpenFeature resolutions report `STATIC`, not `CACHED`.** Every resolution used `Reason.Cached`, which is now reserved for a value served from the provider's targeting memo. A consumer switching on the reason string sees a different value.
- **`EvaluateABAsync`'s `attributes` parameter is `IDictionary<string, string>`** (was `IDictionary<string, object>`). The endpoint binds a string-to-string map and cohort conditions compare attribute values as strings with `eq` / `neq` / `in`, so a number or a boolean was rejected with `400` - the wider type described a capability the service does not have. Convert the value yourself and you control exactly which textual form the cohort rule is compared against; no conversion the SDK could apply would be lossless, since `9007199254740993` does not survive a `double` and a JSON null or array has no form the service matches.

### Added
- **The OpenFeature provider evaluates boolean flags per user.** With a targeting key in the `EvaluationContext` the flag is resolved through the AB Testing add-on, so its rollout percentage and cohort rules apply to that identity. One request serves every flag the snapshot knows for that user, results are memoised per user and flag, and concurrent evaluations for one user coalesce into a single request. A failed targeted request serves the snapshot value with the `STALE` reason rather than an error, because an error resolution makes the OpenFeature SDK return the caller's default; a project without the add-on gets `STATIC` from the snapshot and is retried after five minutes. Cohort attributes are compared as strings, so a non-string context attribute is left out and reported through the provider's logger rather than converted.
- **`NexusProviderOptions`** - `TargetingTtl` (default 30 s), `MaxTargetingKeys` (default 10 000), `AddonSuppression` (default 5 min) and `LoggerFactory`. Values that cannot work are rejected at construction, naming the property.
- **`NexusClient.FindFlag(string key)`** returns the flag's `is_active` state, or `null` when the flag is not in the cache at all. `GetFlag` collapses "absent" and "present and off" into one boolean, which is not enough for a caller that has to tell them apart; `GetFlag` is now expressed in terms of it so the two cannot drift.

### Fixed
- **An object or array config resolves to a real OpenFeature structure.** Composite values were serialised to their JSON text, so `AsStructure()` was null for every object config - the one thing a structure resolution is for - and the application had to parse the string itself. Objects now become structures and arrays become lists, recursively, with an integer that fits staying an integer and a JSON null preserved rather than dropped.
- **The targeting key is no longer also sent as a cohort attribute.** `EvaluationContext.AsDictionary()` carries it as an entry, so it would have travelled both in its own request field and as an attribute named `targetingKey`.

## [v0.11.0] - 2026-07-14

**This entry was reconstructed on 2026-07-31.** The `v0.11.0` release was tagged and its README
was updated, but no changelog entry was written at the time; what follows is taken from the
release commits and the README's own `v0.11.0` section. Treat it as a summary rather than as the
detailed record the other entries carry.

### Breaking
- **The SDK is five packages.** `WestyxNexus` (core), `WestyxNexus.Extensions.Configuration`, `WestyxNexus.Extensions.DependencyInjection`, `WestyxNexus.FeatureManagement` and `WestyxNexus.OpenFeature`, so a consumer carries only what they use.
- **Logging goes through `Microsoft.Extensions.Logging`.** `NexusConfig.LoggerFactory` takes an `ILoggerFactory`; records carry structured fields and per-subsystem categories. `INexusLogger` is obsolete but still honoured for the whole `0.11.x` cycle.

### Added
- **`IHttpClientFactory` support** and dependency-injection registration through the DI package.
- **Secrets binding** in the configuration provider.

### Fixed
- **File-type secrets are created `0600`** with the mode applied at creation, and each client scopes its secret paths with its own instance id so two clients holding the same secret cannot unlink each other's file.
- **Config binding** corrections in the configuration provider.

## [v0.10.0] - 2026-07-05

### Changed
- Version alignment across the Westyx Nexus SDK suite.

## [v0.9.0] - 2026-07-03

### Added
- **`aws_iam` WIF provider (AWS IAM Caller Identity)** - authenticates non-EKS AWS compute (**ECS/Fargate, Lambda, plain EC2**) that has IAM credentials but no OIDC token. The SDK SigV4-signs an STS `GetCallerIdentity` request (never sent to AWS) and posts it to `/v1/auth/token-exchange`; Nexus replays it against a pinned STS endpoint to prove the caller's IAM role. The signed `X-Nexus-Server-ID` is the service's own base-URL host - a captured request is valid for that one service only, and there is nothing to configure. New `WIFProvider.AWSIAM` constant and optional `WIFConfig.AWSRegion` override. Never auto-detected - select it explicitly.
- `AWSSDK.Core` 4.x dependency for the AWS credential + region chain (public APIs only: `DefaultAWSCredentialsIdentityResolver`, `FallbackRegionFactory` incl. the EC2 IMDS region fallback). The SigV4 signing math itself is hand-rolled in `AwsSigV4Signer` (the AWSSDK signer is not public API) and proven by full-equality known-answer tests against the cross-SDK vectors (static + temporary credentials).
- **WIF test suite** mirroring the Go SDK's: per-provider token sources against a local mock server, resolve dispatch, the Azure IMDS audience guard, the aws_iam payload shape + known-answer vectors, https enforcement, and session expiry/refresh incl. fail-closed behaviour.

### Security
- **https enforcement** - `CreateAsync` rejects a non-`https` `BaseUrl`; plain http is allowed only for localhost/loopback (development and tests). Credentials travel on every request.
- **Azure Workload Identity (F-1A)** - the AKS projected token file (`$AZURE_FEDERATED_TOKEN_FILE`) is now preferred over IMDS when set and present; the IMDS path refuses the generic/empty audience with an error naming the required `api://<client-id>` Application ID URI (Azure AD rejects the old `westyx-nexus` default).
- **Probe-based auto-detect** - the AWS IRSA branch now stats the token file (a stale env var alone no longer selects AWS), the Azure federated token file is probed, and the GCP/Azure metadata probes use a ~1 s timeout. Order: k8s file, AWS IRSA file, Azure federated file, GCP metadata probe, Azure IMDS probe. `aws_iam` is never in the chain.
- **Fail-closed session auth** - an expired WIF session JWT is never sent; when refresh fails, a WIF-only client throws `NexusSessionExpiredException` instead of issuing an unauthenticated request. The static API key is used as fallback only when explicitly configured alongside WIF.
- **`expires_in` guard** - a missing/zero/negative `expires_in` in the token-exchange response falls back to the documented 3600 s default (prevents a refresh storm); values above 24 h are clamped.
- **Bounded reads** - metadata/IMDS response bodies are capped at 64 KiB; token-exchange and sync bodies at 1 MiB.
- **Hardened metadata client** - metadata/IMDS requests use a dedicated `HttpClient` that never follows redirects and never uses the system/environment proxy, with a short timeout.
- File-read and metadata-fetched tokens are trimmed of whitespace/newlines before use (a projected token's trailing newline would corrupt the exchange).
- Token-exchange JSON decode failures no longer risk surfacing the response body in the exception message.

## [v0.8.0] - 2026-06-16

### Added
- **`WestyxNexus.OpenFeature` NuGet sub-package** - OpenFeature provider wrapping an existing `NexusClient`. Feature flags map to `ResolveBooleanValue`; config values map to `ResolveStringValue`, `ResolveDoubleValue`, `ResolveIntegerValue`, and `ResolveStructureValue`. All reads are cache-backed - no extra network calls per evaluation. Register with `await Api.Instance.SetProviderAsync(new NexusProvider(client))`.

## [v0.7.0] - 2026-06-12

### Added
- **`IConfigurationSource` / `IConfigurationProvider` integration** - Nexus configs now plug directly into ASP.NET Core's configuration pipeline:
  - `builder.Configuration.AddWestyx(new NexusConfig { ... })` - performs a blocking initial sync and exposes all Nexus config values through `IConfiguration`.
  - `builder.Configuration.AddWestyx(existingClient)` - overload for pre-created clients (e.g. WIF-authenticated).
  - `IOptionsMonitor<T>` live reload - when the SSE stream is running, the configuration provider calls `OnReload()` after every sync that returns new data, so bound option classes update automatically without a restart.
  - JSON value serialization: strings strip outer quotes, numbers are raw text, booleans become `"True"` / `"False"`, JSON objects and arrays are kept as raw JSON strings.
- New `NexusConfigurationProvider` and `NexusConfigurationSource` types in the `Westyx.Nexus` namespace.
- `Microsoft.Extensions.Configuration` 8.0.0 added as a package dependency (lightweight - no ASP.NET Core runtime required).

## [v0.5.1] - 2026-06-03

### Security
- Server response body removed from all exception messages (write API, WIF token exchange, sync errors) to prevent credential leakage to external telemetry.
- `NexusSecretNotFoundException` message truncates the secret key name to 128 characters.
- Temp file paths for `file`-type secrets no longer contain the secret key name - both key and value are hashed (SHA-256 prefix) in the filename.
- Error log in `MaterialiseFileSecrets` replaced raw key name with its hash.

### Added
- CI test stage: `dotnet test` now runs before build on every MR push and `main` branch push. Tests were previously never executed in the pipeline.
- CI publish guard: `publish:nuget` only runs when the tag commit is an ancestor of `origin/main` (`git merge-base` check), preventing accidental NuGet publishes from feature branches.
- CI trigger regex hardened with `$` end anchor and MR/main branch triggers added.

### Changed
- **Target framework changed from `net10.0` to `net8.0`** - the SDK uses no net10-specific APIs. Consumers on .NET 8, 9, 10, and later can now use the package. Previously only .NET 10 was supported.
- CI image updated from `dotnet/sdk:10.0` to `dotnet/sdk:8.0`.

### Fixed
- `ConnectStream()` race condition: concurrent calls could start two parallel SSE stream loops. Fixed with `Interlocked.CompareExchange` for atomic check-and-set.
- `_streamCts` field marked `volatile` to ensure cross-thread visibility of the stream connection state.
- `GetSecretAsync` declared `Task<string>` but threw exceptions synchronously (no `async` keyword). All throw paths now return `Task.FromException<string>(...)` so exceptions always arrive at the `await` site.
- `EnsureFresh` background sync no longer logs `NexusBillingException` / `NexusQuarantinedException` as unexpected failures - these are expected halts.
- `ReadLineAsync` in the SSE reader now has a 64 KiB per-line cap. Misbehaving servers sending data without newlines no longer cause unbounded buffer growth.
- Clean server-side SSE stream close no longer counts as a transport failure. The SDK reconnects immediately with a reset failure counter instead of accumulating toward the 3-error fallback.
- IMDS probes (`ProbeGcpAsync`, `ProbeAzureAsync`) changed from blocking `HttpClient.Send` to async `SendAsync`, preventing thread pool starvation in ASP.NET Core scenarios.
- `KeyType` property result cached in constructor (`_keyType` field) - was recomputed via `StartsWith` on every access.
- `SetSecretAsync`, `DeleteSecretAsync`, `DeleteSecretVersionAsync`: removed redundant `ReadAsStringAsync` calls in typed-exception error branches.
- `SetSecretAsync`, `DeleteSecretAsync`, `DeleteSecretVersionAsync`: added `ArgumentNullException.ThrowIfNull` guards for `key` and `value` parameters.
- WIF token exchange: response body removed from `NexusWIFTokenExchangeFailedException` message.
- `NexusRateLimitedException` and `NexusApiException` restored (were accidentally removed during security fixes).

### Breaking changes
- **`net8.0` minimum** - consumers targeting `net7.0` or earlier must upgrade. All other .NET 8+ runtimes are unaffected.

## [v0.4.0] - 2026-05-28

### Added
- `NexusQuarantinedException` - thrown on sync when the backend returns `429` with `{"error":"quarantined"}` body. Carries `Reason` and `ExpiresAt`.
- `IStreamObserver.OnQuarantined(string reason, DateTimeOffset expiresAt)` - called on both sync and stream paths when a quarantine 429 is received.
- Background sync is suppressed while `DateTimeOffset.UtcNow < ExpiresAt` after a quarantine response.
- SSE stream: quarantine 429 sleeps until `ExpiresAt` (min 5 s) and reconnects without counting as a transport failure.

### Changed
- All API path constants updated from `/api/v1/` to `/v1/`.
- Example URLs in README updated to `https://<slug>.westyx.dev` (removed stale `api.westyx.dev` prefix).

### Removed
- `IsPublic` property removed from `ConfigEntry` (public/private filtering is server-side only; the SDK receives pre-filtered payloads).

## [v0.3.1] - 2026-05-13

### Added
- The SSE stream now honors the `Retry-After` header on 429 responses: when the header is present and parseable (delta-seconds or HTTP-date form), the SDK waits the indicated duration (clamped to 5 s – 5 min), emits `OnFallback(FallbackReason.RateLimited)`, and reconnects automatically without incrementing the transport-failure counter.
- When the 429 response has no parseable `Retry-After` header, the historical terminate-on-429 + TTL-polling fallback behaviour is preserved.

## [v0.3.0]

- AB testing batch evaluation, file-type secrets.

## [v0.2.0]

- Workload identity (WIF), observer hooks, 402 billing, service kind, split HTTP clients.

## [v0.1.0]

- Initial .NET SDK release.
