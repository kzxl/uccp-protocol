using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UCCP.Core.Contracts.Context;
using UCCP.Core.Contracts.Descriptors;
using UCCP.Core.Contracts.Envelopes;
using UCCP.Core.Contracts.Execution;
using UCCP.Core.Contracts.Security;
using UCCP.Core.Contracts.Workflow;
using UCCP.Runtime;
using UCCP.Runtime.Approval;
using UCCP.Runtime.Context;
using UCCP.Runtime.Registry;
using UCCP.Runtime.Security;
using UCCP.Runtime.Storage;
using UCCP.Runtime.Workflow;
using Xunit;

namespace UCCP.Tests
{
    public class SecurityHardeningRegressionTests
    {
        private static ClaimsPrincipal MakeUser(string userId, string tenantId, params string[] roles)
        {
            var claims = new List<Claim>
            {
                new Claim(ClaimTypes.NameIdentifier, userId),
                new Claim(ClaimTypes.Name, userId),
                new Claim("tenant_id", tenantId)
            };
            foreach (var role in roles)
            {
                claims.Add(new Claim(ClaimTypes.Role, role));
            }
            return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
        }

        [Fact]
        public async Task Idempotency_IsScopedByTenantAndActor_NoCrossTenantBleed()
        {
            var registry = new InMemoryCapabilityRegistry();
            int calls = 0;
            registry.Register(new CapabilityDescriptor { Id = "echo.read", Domain = "echo" },
                new DelegateExecutor((p, ctx, _) =>
                {
                    int n = Interlocked.Increment(ref calls);
                    return Task.FromResult(new ExecutionResult
                    {
                        Success = true,
                        Data = new JObject { ["tenant"] = ctx.TenantId, ["call"] = n }
                    });
                }));

            var runtime = new DefaultUccpRuntime(registry, new InMemoryContextEngine(), new AbacPolicyEngine(new AbacPolicyOptions()));
            var tenantA = MakeUser("alice", "tenant-a");
            var tenantB = MakeUser("bob", "tenant-b");

            var respA = await runtime.ExecuteAsync(new UccpRequestEnvelope { CapabilityId = "echo.read", IdempotencyKey = "shared-key" }, tenantA);
            var respB = await runtime.ExecuteAsync(new UccpRequestEnvelope { CapabilityId = "echo.read", IdempotencyKey = "shared-key" }, tenantB);

            Assert.Equal("tenant-a", respA.Data["tenant"]!.ToString());
            Assert.Equal("tenant-b", respB.Data["tenant"]!.ToString());
            Assert.Equal(2, calls);
        }

        [Fact]
        public async Task RawContextPayload_IsMaskedBeforeStoringInContextHandle()
        {
            var registry = new InMemoryCapabilityRegistry();
            registry.Register(new CapabilityDescriptor { Id = "items.list", Domain = "items" },
                new DelegateExecutor((_, __, ___) => Task.FromResult(new ExecutionResult
                {
                    Success = true,
                    Data = new JObject { ["name"] = "Widget", ["secretCost"] = 999 },
                    RawContextPayload = new JArray(new JObject { ["name"] = "Widget", ["secretCost"] = 999 })
                })));

            var policyOpts = new AbacPolicyOptions();
            policyOpts.MaskingRules.Add(new FieldMaskingRule
            {
                Fields = new List<string> { "secretCost" },
                ExemptPermissions = new List<string> { "cost.read" }
            });

            var ctxEngine = new InMemoryContextEngine();
            var runtime = new DefaultUccpRuntime(registry, ctxEngine, new AbacPolicyEngine(policyOpts));
            var user = MakeUser("alice", "t1");

            var resp = await runtime.ExecuteAsync(new UccpRequestEnvelope { CapabilityId = "items.list" }, user);
            Assert.Equal("[CONFIDENTIAL_MASKED]", resp.Data["secretCost"]!.ToString());

            var resolved = await ctxEngine.ResolveContextAsync<JArray>("t1", resp.ContextHandle);
            Assert.Equal("[CONFIDENTIAL_MASKED]", resolved[0]!["secretCost"]!.ToString());
        }

        [Fact]
        public async Task ContextEngine_RejectsEmptyTenantWhenHandleBelongsToNamedTenant()
        {
            var ctxEngine = new InMemoryContextEngine();
            var handle = await ctxEngine.StoreContextAsync("tenant-secret", new JObject { ["x"] = 1 }, TimeSpan.FromMinutes(5));

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                ctxEngine.ResolveContextAsync<JObject>(string.Empty, handle));
        }

        [Fact]
        public async Task ApprovalManager_RejectsCaseVariantSelfApproval()
        {
            var store = new InMemoryApprovalTicketStore();
            var manager = new ApprovalManager(store, new ApprovalManagerOptions { AllowSelfApproval = false });
            var requester = MakeUser("Alice", "t1");
            var sameUserLower = MakeUser("alice", "t1", "manager");

            var ticket = await manager.CreateTicketAsync("cap.write", new JObject { ["v"] = 1 }, requester, "needs review", "manager");
            var decision = await manager.ApproveAsync(ticket.TicketId, sameUserLower, "self");

            Assert.False(decision.Success);
            Assert.Equal("UCCP_403_SELF_APPROVAL_FORBIDDEN", decision.ErrorCode);
        }

        [Fact]
        public async Task Runtime_RejectsUnverifiedApprovalToken_WhenApprovalManagerConfigured()
        {
            var registry = new InMemoryCapabilityRegistry();
            registry.Register(new CapabilityDescriptor
            {
                Id = "cap.protected",
                Domain = "cap",
                Security = new SecurityMetadata { HumanApprovalRequired = true, ApproverRole = "manager" }
            }, new DelegateExecutor((_, __, ___) => Task.FromResult(new ExecutionResult { Success = true })));

            var manager = new ApprovalManager(new InMemoryApprovalTicketStore());
            var runtime = new DefaultUccpRuntime(registry, new InMemoryContextEngine(), new AbacPolicyEngine(), null, new UccpRuntimeOptions { ApprovalManager = manager });
            var user = MakeUser("alice", "t1");

            var resp = await runtime.ExecuteAsync(new UccpRequestEnvelope
            {
                CapabilityId = "cap.protected",
                Payload = new JObject { [UccpPayloadKeys.ApprovalToken] = "fake-bypass-token" }
            }, user);

            Assert.Equal(ExecutionStatus.Failed, resp.Status);
            Assert.Equal("UCCP_403_INVALID_APPROVAL_TOKEN", resp.Error.Code);
        }

        [Fact]
        public async Task Saga_ParallelBatchCancellation_CompensatesCompletedSibling()
        {
            var registry = new InMemoryCapabilityRegistry();
            var compensated = new List<string>();
            using var cts = new CancellationTokenSource();
            var stepADone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            registry.Register(new CapabilityDescriptor { Id = "step.a", Domain = "saga" },
                new DelegateExecutor((_, __, ___) =>
                {
                    stepADone.TrySetResult(true);
                    return Task.FromResult(new ExecutionResult { Success = true, Summary = "A done" });
                }));
            registry.Register(new CapabilityDescriptor { Id = "step.b", Domain = "saga" },
                new DelegateExecutor(async (_, __, ct) =>
                {
                    await stepADone.Task;
                    cts.Cancel();
                    ct.ThrowIfCancellationRequested();
                    return new ExecutionResult { Success = true };
                }));
            registry.Register(new CapabilityDescriptor { Id = "step.a.undo", Domain = "saga" },
                new DelegateExecutor((_, __, ___) =>
                {
                    compensated.Add("step.a");
                    return Task.FromResult(new ExecutionResult { Success = true });
                }));

            var runner = new LightweightDagRunner(registry);
            var workflow = new WorkflowDefinition
            {
                WorkflowId = "wf-cancel",
                Steps = new List<WorkflowStep>
                {
                    new WorkflowStep { StepId = "A", CapabilityId = "step.a", CompensatingCapabilityId = "step.a.undo" },
                    new WorkflowStep { StepId = "B", CapabilityId = "step.b" }
                }
            };

            var result = await runner.ExecuteWorkflowAsync(workflow, new JObject(), new ExecutionContextData { TenantId = "t1" }, cts.Token);

            Assert.False(result.Success);
            Assert.Contains("step.a", compensated);
        }

        [Fact]
        public async Task Runtime_CallerCancellation_PropagatesInsteadOfReturning504()
        {
            var registry = new InMemoryCapabilityRegistry();
            registry.Register(new CapabilityDescriptor { Id = "slow.op", Domain = "slow" },
                new DelegateExecutor(async (_, __, ct) =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                    return new ExecutionResult { Success = true };
                }));

            var runtime = new DefaultUccpRuntime(registry, new InMemoryContextEngine(), new AbacPolicyEngine(new AbacPolicyOptions()));
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                runtime.ExecuteAsync(new UccpRequestEnvelope { CapabilityId = "slow.op" }, MakeUser("a", "t1"), cts.Token));
        }

        private sealed class DelegateExecutor : ICapabilityExecutor
        {
            private readonly Func<JObject, ExecutionContextData, CancellationToken, Task<ExecutionResult>> _fn;
            public DelegateExecutor(Func<JObject, ExecutionContextData, CancellationToken, Task<ExecutionResult>> fn) => _fn = fn;
            public Task<ExecutionResult> ExecuteAsync(JObject payload, ExecutionContextData context, CancellationToken cancellationToken) => _fn(payload, context, cancellationToken);
        }
    }
}
