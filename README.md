# Universal Context & Capability Protocol (UCCP) v2.0.0
## Enterprise Execution & Governance Runtime for Model Context Protocol & .NET

UCCP is an execution substrate and governance layer that connects AI agents (Claude, Cursor, custom LLM agents) to backend systems deterministically, securely, and with minimal prompt overhead.

---

### Key Architectural Pillars

1. **Progressive Discovery (Token Diet)**: 3-stage discovery (`Domain` → `Candidate Capabilities` → `Lazy Schema Hydration`) that keeps tool definitions out of the prompt until they are needed.
2. **Context Engine & Opaque Handles**: Large result sets are persisted in a context store and referenced through HMAC-signed, tenant-scoped handles (`ctx_hnd:...`) verified in constant time.
3. **Zero-Trust ABAC Policy Gate**: Declarative `AbacPolicyOptions` (role/permission enforcement, field masking rules, numeric threshold rules) evaluated server-side and immune to prompt injection.
4. **Human-in-the-Loop Approvals**: `ApprovalManager` persists approval tickets bound to the exact payload, tenant and requester; approved tickets are redeemed exactly once.
5. **Deterministic DAG Workflows with Durable Sagas**: `LightweightDagRunner` checkpoints every completed step, resumes after a crash without re-executing completed steps, and persists compensation status.
6. **Multi-Protocol Adapters**: MCP JSON-RPC 2.0 dispatcher and an in-process invoker.

---

### What's New in v2.0.0

| Area | Component | Notes |
|------|-----------|-------|
| Idempotency | `IIdempotencyStore` (`InMemoryIdempotencyStore`, `SqlServerIdempotencyStore`) | Atomic reservation, cached replay, reservation released on pre-execution rejection |
| Validation | `JsonSchemaValidator` | `type`, `required`, `enum`, `const`, `minimum`/`maximum`, exclusive bounds, `multipleOf`, `minLength`/`maxLength`, `pattern` (100 ms ReDoS timeout), `items`, `minItems`/`maxItems`, `uniqueItems`, `additionalProperties`; structured errors in `UccpError.Details` |
| Approvals | `ApprovalManager` + `IApprovalTicketStore` | Pending → Approved / Rejected / Expired → Consumed; self-approval guard, tenant guard, approver role, payload binding |
| Pipeline | `IUccpMiddleware` | Ordered middleware with short-circuit support; `TimingLoggingMiddleware`, `InMemoryRateLimitMiddleware` |
| Workflows | `ISagaStateStore` | Step checkpoints, `ResumeAsync`, Compensating / Compensated / Failed states |
| Discovery | `CapabilityScanner` | `[UccpCapability]` on methods, parameter binding, `CancellationToken`, `Task<T>` |
| Storage | `UCCP.Storage.SqlServer` | SQL Server 2012+ schema initializer and stores built on Dapper |

All v1.0 constructors and signatures remain source compatible.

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
```

The generated DDL only uses SQL Server 2012 constructs (`IF OBJECT_ID(...) IS NULL`, `sys.indexes` checks, `UPDATE` + `IF @@ROWCOUNT = 0 INSERT` upserts). All SQL text is exposed through `UccpSqlServerStatements` for review.

---

### Solution Layout

```text
UCCP/
├── docs/                          # Technical specification suite
├── src/
│   ├── UCCP.Core/                 # Contracts, envelopes, storage interfaces (netstandard2.0)
│   ├── UCCP.Runtime/              # Registry, context engine, ABAC, approvals, validator, middleware, DAG runner (netstandard2.0)
│   ├── UCCP.Adapters.Mcp/         # MCP JSON-RPC 2.0 dispatcher (netstandard2.0)
│   ├── UCCP.Adapters.InProc/      # In-process invoker (netstandard2.0)
│   └── UCCP.Storage.SqlServer/    # SQL Server stores (netstandard2.0; net9.0)
├── tests/
│   └── UCCP.Tests/                # xUnit suite (net8.0), offline SQL tests via a fake DbConnection
├── Directory.Packages.props       # Central Package Management (no inline Version= attributes)
└── UCCP.slnx
```

---

### Verification

```bash
dotnet test UCCP.slnx -c Release --nologo
```

The suite contains more than 100 xUnit tests and requires no database: SQL Server stores are verified offline against a fake `DbConnection`.
