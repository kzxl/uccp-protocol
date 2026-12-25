# Universal Context & Capability Protocol (UCCP) v2.1.0
## Enterprise Execution & Governance Runtime for Model Context Protocol & .NET

UCCP is an execution substrate and governance layer that connects AI agents (Claude, Cursor, custom LLM agents) to backend systems deterministically, securely, and with minimal prompt overhead.

---

### Key Architectural Pillars

1. **Progressive Discovery (Token Diet)**: 3-stage discovery (`Domain` → `Candidate Capabilities` → `Lazy Schema Hydration`) that keeps tool definitions out of the prompt until they are needed.
2. **Context Engine & Opaque Handles**: Large result sets are persisted in a context store and referenced through HMAC-signed, tenant-scoped (and, since v2.1, owner-bound) handles (`ctx_hnd:...`) verified in constant time, with key rotation.
3. **Zero-Trust ABAC Policy Gate**: Declarative `AbacPolicyOptions` (role/permission enforcement, field masking rules, numeric threshold rules) evaluated server-side and immune to prompt injection.
4. **Human-in-the-Loop Approvals**: `ApprovalManager` persists approval tickets bound to the exact payload, tenant and requester; approved tickets are redeemed exactly once.
5. **Deterministic DAG Workflows with Durable Sagas**: `LightweightDagRunner` checkpoints every completed step, resumes after a crash without re-executing completed steps, and persists compensation status.
6. **Multi-Protocol Adapters**: MCP JSON-RPC 2.0 dispatcher (tools and context resources) and an in-process invoker.
7. **Observability**: OpenTelemetry-compatible `ActivitySource` and `Meter` named `UCCP` (.NET 8+).

---

### What's New in v2.1.0

| Area | Component | Notes |
|------|-----------|-------|
| Security | `CapabilityVisibility` | One shared visibility rule for discovery stages 1-3: roles (any-of) AND permissions (all-of, configured claim type). Fixes permission-protected capabilities leaking through discovery |
| Idempotency | `DefaultUccpRuntime` | Scoped keys longer than 200 characters are stored as `sha256:<64 hex>` (71 characters); shorter keys are unchanged |
| Context handles | `IContextHandleKeyRing`, `StaticKeyRing`, `RotatingKeyRing` | `ctx_hnd:v2:<kid>:<payload>.<mac>` with zero-downtime key rotation; legacy handles keep verifying |
| Context handles | `IPrincipalBoundContextEngine` | Handles produced by the runtime are bound to the issuing actor |
| Storage | `SqlServerContextHandleStore` | Hashed handles, tenant-filtered reads, chunked `PruneOlderThanAsync` |
| Observability | `UccpDiagnostics` | Execution counter and duration histogram, policy denial, pending approval and saga counters; low-cardinality tags only |
| Hosting | `UCCP.Extensions.DependencyInjection` | `services.AddUccp(builder => ...)` |
| Discovery | `CapabilityScanner` | Compiled invocation delegates; recursive JSON Schema for nested DTOs with `$ref` cycle guard and depth limit |
| MCP | `McpServerDispatcher` | `initialize`, `resources/list`, `resources/templates/list`, `resources/read` for `uccp://context/{handle}` |
| Targets | `UCCP.Runtime` | `netstandard2.0;net8.0;net9.0` |

All v2.0 public constructors and signatures remain source compatible. See [CHANGELOG.md](CHANGELOG.md) for behavior notes.

---

### Quick Start

```csharp
var registry = new InMemoryCapabilityRegistry();
registry.RegisterService(new MyCapabilities());   // [UccpCapability] methods

var runtime = new DefaultUccpRuntime(
    registry,
    new InMemoryContextEngine("hmac-secret"),
    new AbacPolicyEngine(AbacPolicyOptions.CreateStrict()),
    auditSink: null,
    options: new UccpRuntimeOptions
    {
        ApprovalManager = new ApprovalManager(),
        Middleware = { new TimingLoggingMiddleware(Console.WriteLine) }
    });

var pending = await runtime.ExecuteAsync(request, requester);           // PendingApproval + ApprovalTicketId
await runtime.ApproveAsync(pending.ApprovalTicketId, approver);
var result = await runtime.ResumeAsync(pending.ApprovalTicketId, requester); // executes exactly once
```

#### Dependency injection (v2.1)

```csharp
services.AddSingleton<IIdempotencyStore>(new SqlServerIdempotencyStore(connectionString)); // optional, picked up automatically
services.AddUccp(uccp => uccp
    .ConfigurePolicy(policy => policy.PermissionClaimType = "permission")
    .UseContextKeyRing(new RotatingKeyRing(new ContextHandleKey("2026-12", currentSecret)))
    .UseApprovalManager()
    .AddMiddleware(new TimingLoggingMiddleware(Console.WriteLine))
    .AddCapabilities<MyCapabilities>());

var runtime = provider.GetRequiredService<IUccpRuntime>();
```

Components registered before `AddUccp` take precedence. The registry permission claim type is synchronized with the policy options so discovery and execution always agree.

#### Context handle key rotation (v2.1)

```csharp
var ring = new RotatingKeyRing(
    current: new ContextHandleKey("k2", newSecret),
    previous: new[] { new ContextHandleKey("k1", oldSecret, notAfterUtc: DateTime.UtcNow.AddHours(1)) });

var engine = InMemoryContextEngine.Create(new ContextEngineOptions { KeyRing = ring });
```

New handles are signed with `k2`; handles signed with `k1` verify until the rotation window closes. Without a key ring the engine keeps the v2.0 handle format.

#### SQL Server persistence

```csharp
var connectionString = "...";
await new UccpSqlServerSchemaInitializer(connectionString).InitializeAsync();

var options = new UccpRuntimeOptions
{
    IdempotencyStore = new SqlServerIdempotencyStore(connectionString),
    ApprovalManager = new ApprovalManager(new SqlServerApprovalTicketStore(connectionString))
};
var auditSink = new SqlServerAuditSink(connectionString);
var dagRunner = new LightweightDagRunner(registry, new SqlServerSagaStateStore(connectionString));

var handleStore = new SqlServerContextHandleStore(connectionString);          // v2.1
var engine = InMemoryContextEngine.Create(new ContextEngineOptions { KeyRing = ring, HandleStore = handleStore });
await handleStore.PruneOlderThanAsync(DateTime.UtcNow, batchSize: 1000);     // schedule periodically
```

The generated DDL only uses SQL Server 2012 constructs (`IF OBJECT_ID(...) IS NULL`, `sys.indexes` checks, `UPDATE` + `IF @@ROWCOUNT = 0 INSERT` upserts, `DELETE TOP (@BatchSize)`). All SQL text is exposed through `UccpSqlServerStatements` for review. The context handle table persists only the SHA-256 hash of each handle and every read is filtered by tenant.

#### MCP context resources (v2.1)

```csharp
var dispatcher = new McpServerDispatcher(runtime, registry, new McpServerOptions { ContextEngine = engine });
```

`resources/read` with `uccp://context/{handle}` requires an authenticated principal; the tenant is taken from the principal, and signature, tenant, owner and TTL are verified. Unknown, expired, forged and foreign handles all return the same `-32002` error. Without `ContextEngine` the `resources/*` methods are not exposed (v2.0 behavior). `resources/list` returns metadata only and never enumerates handles; use `resources/templates/list` for the URI template.

#### Observability (v2.1)

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddSource(UccpDiagnostics.ActivitySourceName))
    .WithMetrics(m => m.AddMeter(UccpDiagnostics.MeterName));
```

| Instrument | Type | Tags |
|------------|------|------|
| `uccp.executions` | Counter | `uccp.capability`, `uccp.status` |
| `uccp.execution.duration` | Histogram (ms) | `uccp.capability`, `uccp.status` |
| `uccp.policy.denials` | Counter | `uccp.capability` |
| `uccp.approvals.pending` | Counter | `uccp.capability` |
| `uccp.sagas` | Counter | `uccp.workflow`, `uccp.status` |

Tenant identifiers, context handles, idempotency keys and actor identifiers are never emitted as tags. Unregistered capability identifiers are reported as `unregistered`. On netstandard2.0 instrumentation is a no-op.

---

### Solution Layout

```text
UCCP/
├── docs/                                   # Technical specification suite
├── src/
│   ├── UCCP.Core/                          # Contracts, envelopes, storage interfaces (netstandard2.0)
│   ├── UCCP.Runtime/                       # Registry, context engine, ABAC, approvals, validator, middleware, DAG runner, diagnostics (netstandard2.0; net8.0; net9.0)
│   ├── UCCP.Adapters.Mcp/                  # MCP JSON-RPC 2.0 dispatcher (netstandard2.0)
│   ├── UCCP.Adapters.InProc/               # In-process invoker (netstandard2.0)
│   ├── UCCP.Extensions.DependencyInjection/ # services.AddUccp(...) (net8.0; net9.0)
│   └── UCCP.Storage.SqlServer/             # SQL Server stores (netstandard2.0; net9.0)
├── tests/
│   └── UCCP.Tests/                         # xUnit suite (net8.0), offline SQL tests via a fake DbConnection
├── Directory.Packages.props                # Central Package Management (no inline Version= attributes)
└── UCCP.slnx
```

---

### Verification

```bash
dotnet build UCCP.slnx -c Release --nologo
dotnet test UCCP.slnx -c Release --no-build --verbosity minimal --nologo
```

The suite requires no database: SQL Server stores are verified offline against a fake `DbConnection`.
