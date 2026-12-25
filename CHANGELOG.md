# Changelog

All notable changes to this project are documented in this file. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the project uses [Semantic Versioning](https://semver.org/).

## [2.1.0] - 2026-12-26

### Security
- Discovery no longer leaks capabilities protected only by `RequiredPermissions`. `CapabilityVisibility` is the single visibility rule shared by `InMemoryCapabilityRegistry` (stages 1 and 2) and `McpServerDispatcher` (stage 3): required roles (any-of) AND required permissions (all-of, matched with `ClaimsPrincipal.HasClaim` using `InMemoryCapabilityRegistry.PermissionClaimType`, identical to `AbacPolicyEngine`). Blank requirement entries fail closed.
- Context handles produced by `DefaultUccpRuntime` are bound to the issuing actor when the context engine implements `IPrincipalBoundContextEngine` (the built-in `InMemoryContextEngine` does).
- Context handle verification rejects handles longer than 1024 characters before any cryptographic work and checks v2 format and MAC length before the constant-time comparison.

### Added
- `IContextHandleKeyRing` with `StaticKeyRing` (default, wraps the single secret and keeps the legacy handle format) and `RotatingKeyRing` (current key signs; previous keys verify until `NotAfterUtc`). Key rings with a key identifier emit `ctx_hnd:v2:<kid>:<payload>.<mac>`; legacy handles keep verifying. `ContextEngineOptions.KeyRing`, `InMemoryContextEngine.KeyRing`.
- `IPrincipalBoundContextEngine` (`StoreOwnedContextAsync`, `ResolveEntryForOwnerAsync`) and `ContextHandleEntry.OwnerId`.
- `SqlServerContextHandleStore` (hashed handle key, tenant-filtered reads and deletes, `PruneOlderThanAsync(cutoffUtc, batchSize, cancellationToken)` using chunked `DELETE TOP (@BatchSize)`). `UccpSqlServerStatements.ContextHandleSchemaStatements` / `AllSchemaStatements`; `UccpSqlServerSchemaInitializer` creates the new table.
- `UccpDiagnostics`: `ActivitySource` and `Meter` named `UCCP` (active on .NET 8+, no-op on netstandard2.0) with `uccp.executions`, `uccp.execution.duration`, `uccp.policy.denials`, `uccp.approvals.pending` and `uccp.sagas`. Tags are limited to registered capability identifiers, status and workflow identifiers.
- `UCCP.Extensions.DependencyInjection` package (net8.0; net9.0): `services.AddUccp(Action<UccpBuilder>)` registering the runtime, registry, policy engine, context engine, optional approval manager and middleware with `TryAdd` semantics.
- `McpServerDispatcher`: `initialize` (protocol version negotiation, capabilities, server info), and, when `McpServerOptions.ContextEngine` is set, `resources/list` (metadata only), `resources/templates/list` and `resources/read` for `uccp://context/{handle}` with strict tenant, principal, owner and TTL validation. New constructor `McpServerDispatcher(runtime, registry, McpServerOptions)`.
- `CapabilityScanner`: recursive JSON Schema for nested DTO parameters (honors `[JsonProperty]` / `[JsonIgnore]`, arrays get `items`), self-references emitted under `definitions` and referenced with `$ref`, `MaxSchemaDepth` = 8.
- `CryptoUtilities.TryFromBase64Url`, `ToLowerHex`, `Sha256Hex`.

### Changed
- Scoped idempotency keys longer than 200 UTF-16 characters are persisted as `"sha256:" + lowercaseHex(SHA256("uccp:v2.1:idem:" + scopedKey))` (71 characters) instead of overflowing `NVARCHAR(200)`. Keys of 200 characters or fewer are unchanged.
- `CapabilityScanner` executors invoke methods through compiled expression delegates (reflection fallback for by-ref parameters); exceptions surface without `TargetInvocationException` wrapping.
- `UCCP.Runtime` multi-targets `netstandard2.0;net8.0;net9.0`. `UCCP.Storage.SqlServer` no longer overrides `LangVersion`.

### Compatibility
- No v2.0 public signature was removed or changed. `McpServerDispatcher(runtime, registry)` keeps returning `-32601` for `resources/*`. Engines without a key ring emit the exact v2.0 handle format.
- Behavior note: callers lacking a capability's required permissions no longer see it in discovery even when `AbacPolicyOptions.EnforceRequiredPermissions` is false (for example the enterprise preset).
- Behavior note: nested DTO parameters now carry property schemas, so payloads whose nested values contradict the declared property types are rejected by input validation.

## [2.0.0] - 2026-12-25

### Added
- `UccpRuntimeOptions` and a new `DefaultUccpRuntime` constructor accepting a pluggable `IIdempotencyStore`, `JsonSchemaValidator`, optional `ApprovalManager`, ordered `IUccpMiddleware` pipeline and context handle TTL.
- Approval flow on `DefaultUccpRuntime`: persisted tickets on `PendingApproval` (`UccpResponseEnvelope.ApprovalTicketId`), `ApproveAsync`, `RejectAsync` and `ResumeAsync`. Approved tickets are verified (capability, tenant, requester, payload) and redeemed exactly once.
- Full JSON Schema input validation with structured error details (`UccpError.Details.errors[]`) and a 100 ms regular expression timeout for `pattern`.
- `LightweightDagRunner` saga persistence through `ISagaStateStore`: per-step checkpoints and outputs, `ExecuteWorkflowAsync(..., sagaId, ...)`, `ResumeAsync`, and persisted `Compensating` / `Compensated` / `Failed` states.
- `UCCP.Storage.SqlServer` package (netstandard2.0; net9.0): `UccpSqlServerSchemaInitializer`, `SqlServerIdempotencyStore`, `SqlServerApprovalTicketStore`, `SqlServerAuditSink`, `SqlServerSagaStateStore`, and inspectable SQL via `UccpSqlServerStatements`. DDL is SQL Server 2012 compatible.
- MCP dispatcher: optional `maxResults` for `uccp_search_capabilities`, approval ticket identifier in suspended call results.
- CI workflow (`.github/workflows/ci.yml`) running `dotnet test UCCP.slnx -c Release --nologo`.
- Test suite expanded to more than 100 tests (HMAC, tenant isolation, TTL, ABAC options, approvals, schema validation, scanner, middleware, sagas, MCP discovery, SQL Server stores).

### Changed
- Idempotency reservations are released when a request is rejected before execution (not found, invalid, denied or suspended), so a corrected retry with the same key is executed instead of returning a conflict.
- Stage 3 schema hydration (`uccp_get_capability_schema`) reports capabilities restricted to roles the caller does not hold as not found, matching stage 2 filtering.
- Parallel DAG siblings that succeed in the same batch as a failing step are now checkpointed and compensated; executor exceptions are converted into step failures.
- `ValidateWorkflow` rejects duplicate step identifiers.
- Central Package Management now covers the test project; no `PackageReference` declares an inline version.

### Compatibility
- All v1.0 public constructors and method signatures are unchanged. Without an `ApprovalManager` the runtime keeps the v1.0 approval behavior.
