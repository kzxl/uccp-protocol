using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace UCCP.Core.Contracts.Storage
{
    #region Idempotency

    /// <summary>Persisted idempotency entry. The response is stored as JSON so any backing store can persist it.</summary>
    public class IdempotencyRecord
    {
        public string Key { get; set; }
        public bool IsCompleted { get; set; }

        /// <summary>Serialized <c>UccpResponseEnvelope</c> once <see cref="IsCompleted"/> is true.</summary>
        public string ResponseJson { get; set; }

        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
        public DateTime ExpiresUtc { get; set; }

        public bool IsExpired(DateTime utcNow)
        {
            return utcNow > ExpiresUtc;
        }
    }

    public interface IIdempotencyStore
    {
        /// <summary>Returns the non-expired record for the key, or null.</summary>
        Task<IdempotencyRecord> TryGetAsync(string key, CancellationToken cancellationToken = default(CancellationToken));

        /// <summary>
        /// Atomically reserves the key with an in-progress record. Returns false when a non-expired
        /// record already exists (concurrent or completed request).
        /// </summary>
        Task<bool> TryReserveAsync(string key, TimeSpan ttl, CancellationToken cancellationToken = default(CancellationToken));

        /// <summary>Inserts or replaces the record, setting its expiry to now + <paramref name="ttl"/>.</summary>
        Task SaveAsync(IdempotencyRecord record, TimeSpan ttl, CancellationToken cancellationToken = default(CancellationToken));

        Task RemoveAsync(string key, CancellationToken cancellationToken = default(CancellationToken));
    }

    #endregion

    #region Approval Tickets

    public enum ApprovalTicketStatus
    {
        Pending,
        Approved,
        Rejected,
        Expired,

        /// <summary>The approved ticket has been redeemed by an execution and cannot be reused.</summary>
        Consumed
    }

    public class ApprovalTicket
    {
        public string TicketId { get; set; }
        public string CapabilityId { get; set; }

        /// <summary>Serialized request payload the approval is bound to (without the approval token).</summary>
        public string PayloadJson { get; set; }

        public string ActorId { get; set; }
        public string TenantId { get; set; }

        /// <summary>Role the approver must hold. Null means any authenticated approver of the same tenant.</summary>
        public string RequiredRole { get; set; }

        public string Reason { get; set; }
        public ApprovalTicketStatus Status { get; set; } = ApprovalTicketStatus.Pending;
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
        public DateTime ExpiresUtc { get; set; }
        public string DecidedBy { get; set; }
        public DateTime? DecidedUtc { get; set; }
        public string DecisionNote { get; set; }
        public DateTime? ConsumedUtc { get; set; }

        public bool IsExpired(DateTime utcNow)
        {
            return utcNow > ExpiresUtc;
        }

        public ApprovalTicket Clone()
        {
            return (ApprovalTicket)MemberwiseClone();
        }
    }

    public interface IApprovalTicketStore
    {
        Task CreateAsync(ApprovalTicket ticket, CancellationToken cancellationToken = default(CancellationToken));

        Task<ApprovalTicket> GetAsync(string ticketId, CancellationToken cancellationToken = default(CancellationToken));

        /// <summary>
        /// Replaces the ticket only if its currently persisted status equals <paramref name="expectedStatus"/>
        /// (optimistic concurrency). Returns false when the ticket is missing or its status changed.
        /// </summary>
        Task<bool> UpdateAsync(
            ApprovalTicket ticket,
            ApprovalTicketStatus expectedStatus,
            CancellationToken cancellationToken = default(CancellationToken));

        /// <summary>Lists pending, non-expired tickets. A null tenant lists all tenants.</summary>
        Task<IReadOnlyList<ApprovalTicket>> ListPendingAsync(
            string tenantId = null,
            int maxResults = 100,
            CancellationToken cancellationToken = default(CancellationToken));
    }

    #endregion

    #region Context Handles

    public class ContextHandleEntry
    {
        public string Handle { get; set; }
        public string TenantId { get; set; }

        /// <summary>
        /// Optional actor identifier the handle is bound to (v2.1). Null for handles issued through the v2.0
        /// <c>StoreContextAsync(tenantId, data, ttl)</c> API, which remain tenant-scoped only.
        /// </summary>
        public string OwnerId { get; set; }

        public object Data { get; set; }
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
        public DateTime ExpiresUtc { get; set; }

        public bool IsExpired(DateTime utcNow)
        {
            return utcNow > ExpiresUtc;
        }
    }

    public interface IContextHandleStore
    {
        Task SaveAsync(ContextHandleEntry entry, CancellationToken cancellationToken = default(CancellationToken));

        /// <summary>Returns the non-expired entry only when it belongs to <paramref name="tenantId"/>; otherwise null.</summary>
        Task<ContextHandleEntry> TryGetAsync(string handle, string tenantId, CancellationToken cancellationToken = default(CancellationToken));

        Task RemoveAsync(string handle, string tenantId, CancellationToken cancellationToken = default(CancellationToken));
    }

    #endregion

    #region Saga State

    public enum SagaStatus
    {
        Running,
        Completed,
        Compensating,
        Compensated,
        Failed
    }

    public class SagaState
    {
        public string SagaId { get; set; }
        public string WorkflowId { get; set; }
        public string TenantId { get; set; }
        public SagaStatus Status { get; set; } = SagaStatus.Running;

        /// <summary>Completed step identifiers in completion order (includes condition-skipped steps).</summary>
        public List<string> CompletedStepIds { get; set; } = new List<string>();

        /// <summary>Steps skipped by their condition; these are never compensated.</summary>
        public List<string> SkippedStepIds { get; set; } = new List<string>();

        /// <summary>Steps whose compensation has already run successfully.</summary>
        public List<string> CompensatedStepIds { get; set; } = new List<string>();

        /// <summary>Per-step output checkpoints: <c>{ "summary": string, "data": object }</c>.</summary>
        public Dictionary<string, JObject> StepOutputs { get; set; } = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);

        public string ErrorMessage { get; set; }
        public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

        public SagaState Clone()
        {
            var copy = (SagaState)MemberwiseClone();
            copy.CompletedStepIds = new List<string>(CompletedStepIds ?? new List<string>());
            copy.SkippedStepIds = new List<string>(SkippedStepIds ?? new List<string>());
            copy.CompensatedStepIds = new List<string>(CompensatedStepIds ?? new List<string>());
            copy.StepOutputs = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
            if (StepOutputs != null)
            {
                foreach (var kvp in StepOutputs)
                {
                    copy.StepOutputs[kvp.Key] = kvp.Value == null ? null : (JObject)kvp.Value.DeepClone();
                }
            }
            return copy;
        }
    }

    public interface ISagaStateStore
    {
        Task SaveAsync(SagaState state, CancellationToken cancellationToken = default(CancellationToken));

        Task<SagaState> GetAsync(string sagaId, CancellationToken cancellationToken = default(CancellationToken));
    }

    #endregion
}
