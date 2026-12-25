# Changelog

All notable changes to this project are documented in this file. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the project uses [Semantic Versioning](https://semver.org/).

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
