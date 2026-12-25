using Newtonsoft.Json.Linq;
using UCCP.Core.Contracts.Envelopes;
using UCCP.Core.Contracts.Execution;
using UCCP.Core.Contracts.Storage;
using UCCP.Runtime;
using UCCP.Runtime.Approval;
using UCCP.Runtime.Storage;

namespace UCCP.Tests
{
    public class ApprovalManagerTests
    {
        private const string CapabilityId = "documents.record.publish@v1";

        private readonly InMemoryApprovalTicketStore _store = new InMemoryApprovalTicketStore();

        private ApprovalManager CreateManager(ApprovalManagerOptions? options = null)
        {
            return new ApprovalManager(_store, options);
        }

        private static JObject Payload()
        {
            return new JObject { ["recordId"] = "R-1", ["approvalToken"] = "ignored" };
        }

        [Fact]
        public async Task CreateTicket_PersistsPendingTicketBoundToNormalizedPayload()
        {
            var manager = CreateManager();
            var requester = TestPrincipals.Create("requester");

            var ticket = await manager.CreateTicketAsync(CapabilityId, Payload(), requester, "needs review", "Reviewer");
            var stored = await _store.GetAsync(ticket.TicketId);

            Assert.StartsWith(ApprovalManager.TicketIdPrefix, ticket.TicketId);
            Assert.NotNull(stored);
            Assert.Equal(ApprovalTicketStatus.Pending, stored!.Status);
            Assert.Equal("requester", stored.ActorId);
            Assert.Equal("tenant_a", stored.TenantId);
            Assert.Equal("Reviewer", stored.RequiredRole);
            Assert.DoesNotContain("approvalToken", stored.PayloadJson);
        }

        [Fact]
        public async Task Approve_ByDifferentActorWithRole_TransitionsToApproved()
        {
            var manager = CreateManager();
            var ticket = await manager.CreateTicketAsync(CapabilityId, Payload(), TestPrincipals.Create("requester"), "r", "Reviewer");

            var result = await manager.ApproveAsync(ticket.TicketId, TestPrincipals.Create("approver", "tenant_a", "Reviewer"), "looks good");

            Assert.True(result.Success);
            Assert.Equal(ApprovalTicketStatus.Approved, result.Ticket.Status);
            Assert.Equal("approver", result.Ticket.DecidedBy);
            Assert.Equal(ApprovalTicketStatus.Approved, (await _store.GetAsync(ticket.TicketId))!.Status);
        }

        [Fact]
        public async Task Reject_BlocksSubsequentExecution()
        {
            var manager = CreateManager();
            var requester = TestPrincipals.Create("requester");
            var ticket = await manager.CreateTicketAsync(CapabilityId, Payload(), requester, "r", null);

            var rejection = await manager.RejectAsync(ticket.TicketId, TestPrincipals.Create("approver"), "no");
            var verification = await manager.VerifyForExecutionAsync(ticket.TicketId, CapabilityId, Payload(), requester);

            Assert.True(rejection.Success);
            Assert.Equal(ApprovalTicketStatus.Rejected, rejection.Ticket.Status);
            Assert.False(verification.Success);
            Assert.Equal("UCCP_403_APPROVAL_REJECTED", verification.ErrorCode);
        }

        [Fact]
        public async Task Expired_TicketCannotBeApproved_AndIsMarkedExpired()
        {
            var manager = CreateManager(new ApprovalManagerOptions { TicketTtl = TimeSpan.FromSeconds(-1) });
            var ticket = await manager.CreateTicketAsync(CapabilityId, Payload(), TestPrincipals.Create("requester"), "r", null);

            var result = await manager.ApproveAsync(ticket.TicketId, TestPrincipals.Create("approver"));

            Assert.False(result.Success);
            Assert.Equal("UCCP_410_APPROVAL_EXPIRED", result.ErrorCode);
            Assert.Equal(ApprovalTicketStatus.Expired, (await _store.GetAsync(ticket.TicketId))!.Status);
        }

        [Fact]
        public async Task Approve_FromOtherTenant_IsRejected()
        {
            var manager = CreateManager();
            var ticket = await manager.CreateTicketAsync(CapabilityId, Payload(), TestPrincipals.Create("requester", "tenant_a"), "r", null);

            var result = await manager.ApproveAsync(ticket.TicketId, TestPrincipals.Create("approver", "tenant_b"));

            Assert.False(result.Success);
            Assert.Equal("UCCP_403_APPROVAL_TENANT_MISMATCH", result.ErrorCode);
        }

        [Fact]
        public async Task SelfApproval_IsForbiddenByDefault()
        {
            var manager = CreateManager();
            var requester = TestPrincipals.Create("requester");
            var ticket = await manager.CreateTicketAsync(CapabilityId, Payload(), requester, "r", null);

            var result = await manager.ApproveAsync(ticket.TicketId, requester);

            Assert.False(result.Success);
            Assert.Equal("UCCP_403_SELF_APPROVAL_FORBIDDEN", result.ErrorCode);
        }

        [Fact]
        public async Task Approve_RequiresRoleAndAuthentication()
        {
            var manager = CreateManager();
            var ticket = await manager.CreateTicketAsync(CapabilityId, Payload(), TestPrincipals.Create("requester"), "r", "Reviewer");

            var withoutRole = await manager.ApproveAsync(ticket.TicketId, TestPrincipals.Create("approver"));
            var anonymous = await manager.ApproveAsync(ticket.TicketId, TestPrincipals.Anonymous());

            Assert.Equal("UCCP_403_APPROVER_ROLE_DENIED", withoutRole.ErrorCode);
            Assert.Equal("UCCP_401_UNAUTHENTICATED", anonymous.ErrorCode);
        }

        [Fact]
        public async Task Decide_Twice_ReportsAlreadyDecided()
        {
            var manager = CreateManager();
            var ticket = await manager.CreateTicketAsync(CapabilityId, Payload(), TestPrincipals.Create("requester"), "r", null);
            var approver = TestPrincipals.Create("approver");

            await manager.ApproveAsync(ticket.TicketId, approver);
            var second = await manager.RejectAsync(ticket.TicketId, approver);

            Assert.False(second.Success);
            Assert.Equal("UCCP_409_APPROVAL_ALREADY_DECIDED", second.ErrorCode);
        }

        [Fact]
        public async Task Verify_DetectsPayloadAndActorMismatch_ThenConsumeOnlyOnce()
        {
            var manager = CreateManager();
            var requester = TestPrincipals.Create("requester");
            var ticket = await manager.CreateTicketAsync(CapabilityId, Payload(), requester, "r", null);
            await manager.ApproveAsync(ticket.TicketId, TestPrincipals.Create("approver"));

            var changedPayload = await manager.VerifyForExecutionAsync(ticket.TicketId, CapabilityId, new JObject { ["recordId"] = "R-2" }, requester);
            var otherActor = await manager.VerifyForExecutionAsync(ticket.TicketId, CapabilityId, Payload(), TestPrincipals.Create("someone_else"));
            var valid = await manager.VerifyForExecutionAsync(ticket.TicketId, CapabilityId, Payload(), requester);

            Assert.Equal("UCCP_403_APPROVAL_PAYLOAD_MISMATCH", changedPayload.ErrorCode);
            Assert.Equal("UCCP_403_APPROVAL_ACTOR_MISMATCH", otherActor.ErrorCode);
            Assert.True(valid.Success);

            var firstConsume = await manager.ConsumeAsync(valid.Ticket);
            var secondConsume = await manager.ConsumeAsync(valid.Ticket);

            Assert.True(firstConsume.Success);
            Assert.False(secondConsume.Success);
            Assert.Equal("UCCP_409_APPROVAL_ALREADY_USED", secondConsume.ErrorCode);
        }

        [Fact]
        public async Task ListPending_FiltersByTenant()
        {
            var manager = CreateManager();
            await manager.CreateTicketAsync(CapabilityId, Payload(), TestPrincipals.Create("u1", "tenant_a"), "r", null);
            await manager.CreateTicketAsync(CapabilityId, Payload(), TestPrincipals.Create("u2", "tenant_b"), "r", null);

            var tenantA = await manager.ListPendingAsync("tenant_a");
            var all = await manager.ListPendingAsync();

            Assert.Single(tenantA);
            Assert.Equal(2, all.Count);
        }
    }

    public class RuntimeApprovalFlowTests
    {
        private const string CapabilityId = "documents.record.publish@v1";

        private static (RuntimeFixture Fixture, DelegateExecutor Executor) CreateFixture(bool withManager = true)
        {
            var options = new UccpRuntimeOptions();
            if (withManager) options.ApprovalManager = new ApprovalManager();

            var fixture = new RuntimeFixture(options);
            var executor = fixture.Register(CapabilityId, configure: d => d.Security.HumanApprovalRequired = true);
            return (fixture, executor);
        }

        private static UccpRequestEnvelope Request()
        {
            return new UccpRequestEnvelope { CapabilityId = CapabilityId, Payload = new JObject { ["recordId"] = "R-7" } };
        }

        [Fact]
        public async Task PendingApproval_CreatesPersistedTicket()
        {
            var (fixture, executor) = CreateFixture();

            var response = await fixture.Runtime.ExecuteAsync(Request(), TestPrincipals.Create("requester"));

            Assert.Equal(ExecutionStatus.PendingApproval, response.Status);
            Assert.NotNull(response.ApprovalTicketId);
            Assert.Equal(response.ApprovalTicketId, response.ContextHandle);
            var ticket = await fixture.Runtime.ApprovalManager.Store.GetAsync(response.ApprovalTicketId!);
            Assert.Equal(ApprovalTicketStatus.Pending, ticket!.Status);
            Assert.Equal(0, executor.Calls);
        }

        [Fact]
        public async Task ApproveThenResume_ExecutesOnce_AndDoubleResumeIsBlocked()
        {
            var (fixture, executor) = CreateFixture();
            var requester = TestPrincipals.Create("requester");
            var pending = await fixture.Runtime.ExecuteAsync(Request(), requester);

            var approval = await fixture.Runtime.ApproveAsync(pending.ApprovalTicketId!, TestPrincipals.Create("approver"));
            var resumed = await fixture.Runtime.ResumeAsync(pending.ApprovalTicketId!, requester);
            var resumedAgain = await fixture.Runtime.ResumeAsync(pending.ApprovalTicketId!, requester);

            Assert.True(approval.Success);
            Assert.Equal(ExecutionStatus.Success, resumed.Status);
            Assert.Equal(ExecutionStatus.Failed, resumedAgain.Status);
            Assert.Equal("UCCP_409_APPROVAL_ALREADY_USED", resumedAgain.Error.Code);
            Assert.Equal(1, executor.Calls);
        }

        [Fact]
        public async Task Resume_BeforeApproval_ReportsPending()
        {
            var (fixture, executor) = CreateFixture();
            var requester = TestPrincipals.Create("requester");
            var pending = await fixture.Runtime.ExecuteAsync(Request(), requester);

            var resumed = await fixture.Runtime.ResumeAsync(pending.ApprovalTicketId!, requester);

            Assert.Equal("UCCP_409_APPROVAL_PENDING", resumed.Error.Code);
            Assert.Equal(0, executor.Calls);
        }

        [Fact]
        public async Task ApprovalToken_WithAlteredPayload_IsRejected()
        {
            var (fixture, executor) = CreateFixture();
            var requester = TestPrincipals.Create("requester");
            var pending = await fixture.Runtime.ExecuteAsync(Request(), requester);
            await fixture.Runtime.ApproveAsync(pending.ApprovalTicketId!, TestPrincipals.Create("approver"));

            var tampered = Request();
            tampered.Payload["recordId"] = "R-8";
            tampered.Payload["approvalToken"] = pending.ApprovalTicketId;
            var response = await fixture.Runtime.ExecuteAsync(tampered, requester);

            Assert.Equal("UCCP_403_APPROVAL_PAYLOAD_MISMATCH", response.Error.Code);
            Assert.Equal(0, executor.Calls);
        }

        [Fact]
        public async Task CallerSuppliedReservedItem_DoesNotBypassApproval()
        {
            var (fixture, executor) = CreateFixture();
            var request = Request();
            request.Items[UccpRequestItemKeys.ApprovalVerified] = new ApprovalTicket();

            var response = await fixture.Runtime.ExecuteAsync(request, TestPrincipals.Create("requester"));

            Assert.Equal(ExecutionStatus.PendingApproval, response.Status);
            Assert.Equal(0, executor.Calls);
        }

        [Fact]
        public async Task Resume_WithoutApprovalManager_ReportsNotConfigured()
        {
            var (fixture, _) = CreateFixture(withManager: false);

            var response = await fixture.Runtime.ResumeAsync("appr_ticket:missing", TestPrincipals.Create("requester"));
            var approval = await fixture.Runtime.ApproveAsync("appr_ticket:missing", TestPrincipals.Create("approver"));

            Assert.Equal("UCCP_501_APPROVAL_NOT_CONFIGURED", response.Error.Code);
            Assert.Equal("UCCP_501_APPROVAL_NOT_CONFIGURED", approval.ErrorCode);
        }
    }
}
