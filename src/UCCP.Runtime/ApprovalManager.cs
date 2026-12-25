using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCCP.Core.Contracts.Envelopes;
using UCCP.Core.Contracts.Storage;
using UCCP.Runtime.Storage;

namespace UCCP.Runtime.Approval
{
    public class ApprovalManagerOptions
    {
        /// <summary>Lifetime of a ticket from creation until it can no longer be approved or redeemed.</summary>
        public TimeSpan TicketTtl { get; set; } = TimeSpan.FromHours(24);

        /// <summary>When false (default) the requesting actor cannot approve or reject their own ticket.</summary>
        public bool AllowSelfApproval { get; set; }

        /// <summary>When true (default) only the original requesting actor may redeem an approved ticket.</summary>
        public bool RequireOriginalActorOnRedeem { get; set; } = true;

        /// <summary>When true (default) the redeeming payload must equal the approved payload.</summary>
        public bool BindPayload { get; set; } = true;

        /// <summary>Claim type carrying the tenant identifier.</summary>
        public string TenantClaimType { get; set; } = "tenant_id";
    }

    /// <summary>Outcome of an approval lifecycle operation.</summary>
    public class ApprovalOperationResult
    {
        public bool Success { get; set; }
        public string ErrorCode { get; set; }
        public string Message { get; set; }
        public ApprovalTicket Ticket { get; set; }

        public static ApprovalOperationResult Ok(ApprovalTicket ticket, string message = null)
        {
            return new ApprovalOperationResult { Success = true, Ticket = ticket, Message = message };
        }

        public static ApprovalOperationResult Fail(string code, string message, ApprovalTicket ticket = null)
        {
            return new ApprovalOperationResult { Success = false, ErrorCode = code, Message = message, Ticket = ticket };
        }
    }

    /// <summary>
    /// Human-in-the-loop approval lifecycle: Pending -> Approved | Rejected | Expired, Approved -> Consumed.
    /// All status transitions use optimistic concurrency so a ticket is decided and redeemed at most once.
    /// </summary>
    public class ApprovalManager
    {
        public const string TicketIdPrefix = "appr_ticket:";

        /// <summary>Payload properties excluded when binding an approval to a payload.</summary>
        private static readonly string[] UnboundPayloadKeys = { UccpPayloadKeys.ApprovalToken, "contextHandle", "idempotencyKey" };

        private readonly IApprovalTicketStore _store;
        private readonly ApprovalManagerOptions _options;

        public ApprovalManager()
            : this(new InMemoryApprovalTicketStore(), new ApprovalManagerOptions())
        {
        }

        public ApprovalManager(IApprovalTicketStore store, ApprovalManagerOptions options = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _options = options ?? new ApprovalManagerOptions();
        }

        public IApprovalTicketStore Store
        {
            get { return _store; }
        }

        public ApprovalManagerOptions Options
        {
            get { return _options; }
        }

        public static bool IsTicketToken(string token)
        {
            return !string.IsNullOrEmpty(token) && token.StartsWith(TicketIdPrefix, StringComparison.Ordinal);
        }

        public async Task<ApprovalTicket> CreateTicketAsync(
            string capabilityId,
            JObject payload,
            ClaimsPrincipal requester,
            string reason,
            string requiredRole,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrEmpty(capabilityId)) throw new ArgumentNullException(nameof(capabilityId));

            var now = DateTime.UtcNow;
            var ticket = new ApprovalTicket
            {
                TicketId = TicketIdPrefix + Guid.NewGuid().ToString("N"),
                CapabilityId = capabilityId,
                PayloadJson = NormalizePayload(payload).ToString(Formatting.None),
                ActorId = GetActorId(requester),
                TenantId = GetTenantId(requester),
                RequiredRole = string.IsNullOrEmpty(requiredRole) ? null : requiredRole,
                Reason = reason,
                Status = ApprovalTicketStatus.Pending,
                CreatedUtc = now,
                ExpiresUtc = now.Add(_options.TicketTtl)
            };

            await _store.CreateAsync(ticket, cancellationToken).ConfigureAwait(false);
            return ticket;
        }

        public Task<ApprovalOperationResult> ApproveAsync(
            string ticketId,
            ClaimsPrincipal approver,
            string note = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            return DecideAsync(ticketId, approver, note, ApprovalTicketStatus.Approved, cancellationToken);
        }

        public Task<ApprovalOperationResult> RejectAsync(
            string ticketId,
            ClaimsPrincipal approver,
            string note = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            return DecideAsync(ticketId, approver, note, ApprovalTicketStatus.Rejected, cancellationToken);
        }

        public Task<IReadOnlyList<ApprovalTicket>> ListPendingAsync(
            string tenantId = null,
            int maxResults = 100,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            return _store.ListPendingAsync(tenantId, maxResults, cancellationToken);
        }

        /// <summary>
        /// Verifies, without consuming, that an approved ticket can authorize the given execution:
        /// status Approved, not expired, same capability, same tenant, original actor and identical payload.
        /// </summary>
        public async Task<ApprovalOperationResult> VerifyForExecutionAsync(
            string ticketId,
            string capabilityId,
            JObject payload,
            ClaimsPrincipal caller,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var ticket = await _store.GetAsync(ticketId, cancellationToken).ConfigureAwait(false);
            if (ticket == null)
            {
                return ApprovalOperationResult.Fail("UCCP_404_APPROVAL_TICKET_NOT_FOUND", $"Approval ticket '{ticketId}' does not exist.");
            }

            var expiry = await ExpireIfNeededAsync(ticket, cancellationToken).ConfigureAwait(false);
            if (expiry != null) return expiry;

            switch (ticket.Status)
            {
                case ApprovalTicketStatus.Approved:
                    break;
                case ApprovalTicketStatus.Pending:
                    return ApprovalOperationResult.Fail("UCCP_409_APPROVAL_PENDING", $"Approval ticket '{ticketId}' has not been approved yet.", ticket);
                case ApprovalTicketStatus.Consumed:
                    return ApprovalOperationResult.Fail("UCCP_409_APPROVAL_ALREADY_USED", $"Approval ticket '{ticketId}' has already been used.", ticket);
                case ApprovalTicketStatus.Rejected:
                    return ApprovalOperationResult.Fail("UCCP_403_APPROVAL_REJECTED", $"Approval ticket '{ticketId}' was rejected.", ticket);
                default:
                    return ApprovalOperationResult.Fail("UCCP_410_APPROVAL_EXPIRED", $"Approval ticket '{ticketId}' has expired.", ticket);
            }

            if (!string.Equals(ticket.CapabilityId, capabilityId, StringComparison.OrdinalIgnoreCase))
            {
                return ApprovalOperationResult.Fail("UCCP_403_APPROVAL_SCOPE_MISMATCH", $"Approval ticket '{ticketId}' was issued for a different capability.", ticket);
            }

            if (!string.Equals(ticket.TenantId, GetTenantId(caller), StringComparison.OrdinalIgnoreCase))
            {
                return ApprovalOperationResult.Fail("UCCP_403_APPROVAL_TENANT_MISMATCH", $"Approval ticket '{ticketId}' belongs to a different tenant.", ticket);
            }

            if (_options.RequireOriginalActorOnRedeem && !string.Equals(ticket.ActorId, GetActorId(caller), StringComparison.Ordinal))
            {
                return ApprovalOperationResult.Fail("UCCP_403_APPROVAL_ACTOR_MISMATCH", $"Approval ticket '{ticketId}' can only be redeemed by the original requester.", ticket);
            }

            if (_options.BindPayload)
            {
                JToken approvedPayload;
                try
                {
                    approvedPayload = string.IsNullOrEmpty(ticket.PayloadJson) ? new JObject() : JToken.Parse(ticket.PayloadJson);
                }
                catch (JsonException)
                {
                    return ApprovalOperationResult.Fail("UCCP_500_APPROVAL_TICKET_CORRUPT", $"Approval ticket '{ticketId}' payload is unreadable.", ticket);
                }

                if (!JToken.DeepEquals(approvedPayload, NormalizePayload(payload)))
                {
                    return ApprovalOperationResult.Fail("UCCP_403_APPROVAL_PAYLOAD_MISMATCH", $"Request payload differs from the payload approved under ticket '{ticketId}'.", ticket);
                }
            }

            return ApprovalOperationResult.Ok(ticket);
        }

        /// <summary>Atomically transitions an approved ticket to Consumed. Fails if another execution redeemed it first.</summary>
        public async Task<ApprovalOperationResult> ConsumeAsync(ApprovalTicket ticket, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (ticket == null) throw new ArgumentNullException(nameof(ticket));

            var consumed = ticket.Clone();
            consumed.Status = ApprovalTicketStatus.Consumed;
            consumed.ConsumedUtc = DateTime.UtcNow;

            bool updated = await _store.UpdateAsync(consumed, ApprovalTicketStatus.Approved, cancellationToken).ConfigureAwait(false);
            return updated
                ? ApprovalOperationResult.Ok(consumed)
                : ApprovalOperationResult.Fail("UCCP_409_APPROVAL_ALREADY_USED", $"Approval ticket '{ticket.TicketId}' has already been used.", ticket);
        }

        private async Task<ApprovalOperationResult> DecideAsync(
            string ticketId,
            ClaimsPrincipal approver,
            string note,
            ApprovalTicketStatus decision,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(ticketId)) throw new ArgumentNullException(nameof(ticketId));

            if (approver == null || approver.Identity == null || !approver.Identity.IsAuthenticated)
            {
                return ApprovalOperationResult.Fail("UCCP_401_UNAUTHENTICATED", "Approver must be authenticated.");
            }

            var ticket = await _store.GetAsync(ticketId, cancellationToken).ConfigureAwait(false);
            if (ticket == null)
            {
                return ApprovalOperationResult.Fail("UCCP_404_APPROVAL_TICKET_NOT_FOUND", $"Approval ticket '{ticketId}' does not exist.");
            }

            var expiry = await ExpireIfNeededAsync(ticket, cancellationToken).ConfigureAwait(false);
            if (expiry != null) return expiry;

            if (ticket.Status != ApprovalTicketStatus.Pending)
            {
                return ApprovalOperationResult.Fail("UCCP_409_APPROVAL_ALREADY_DECIDED", $"Approval ticket '{ticketId}' is already {ticket.Status}.", ticket);
            }

            if (!string.Equals(ticket.TenantId, GetTenantId(approver), StringComparison.OrdinalIgnoreCase))
            {
                return ApprovalOperationResult.Fail("UCCP_403_APPROVAL_TENANT_MISMATCH", "Approver belongs to a different tenant.", ticket);
            }

            var approverId = GetActorId(approver);
            if (!_options.AllowSelfApproval && IsSameActor(ticket.ActorId, approver, approverId))
            {
                return ApprovalOperationResult.Fail("UCCP_403_SELF_APPROVAL_FORBIDDEN", "The requesting actor cannot decide their own approval ticket.", ticket);
            }

            if (!string.IsNullOrEmpty(ticket.RequiredRole) && !approver.IsInRole(ticket.RequiredRole))
            {
                return ApprovalOperationResult.Fail("UCCP_403_APPROVER_ROLE_DENIED", $"Approver must hold role '{ticket.RequiredRole}'.", ticket);
            }

            var decided = ticket.Clone();
            decided.Status = decision;
            decided.DecidedBy = approverId;
            decided.DecidedUtc = DateTime.UtcNow;
            decided.DecisionNote = note;

            bool updated = await _store.UpdateAsync(decided, ApprovalTicketStatus.Pending, cancellationToken).ConfigureAwait(false);
            if (!updated)
            {
                return ApprovalOperationResult.Fail("UCCP_409_APPROVAL_ALREADY_DECIDED", $"Approval ticket '{ticketId}' was decided concurrently.", ticket);
            }

            return ApprovalOperationResult.Ok(decided);
        }

        private async Task<ApprovalOperationResult> ExpireIfNeededAsync(ApprovalTicket ticket, CancellationToken cancellationToken)
        {
            if (ticket.Status == ApprovalTicketStatus.Expired)
            {
                return ApprovalOperationResult.Fail("UCCP_410_APPROVAL_EXPIRED", $"Approval ticket '{ticket.TicketId}' has expired.", ticket);
            }

            bool expirable = ticket.Status == ApprovalTicketStatus.Pending || ticket.Status == ApprovalTicketStatus.Approved;
            if (!expirable || !ticket.IsExpired(DateTime.UtcNow)) return null;

            var expired = ticket.Clone();
            var previous = ticket.Status;
            expired.Status = ApprovalTicketStatus.Expired;
            await _store.UpdateAsync(expired, previous, cancellationToken).ConfigureAwait(false);

            return ApprovalOperationResult.Fail("UCCP_410_APPROVAL_EXPIRED", $"Approval ticket '{ticket.TicketId}' has expired.", expired);
        }

        internal static JObject NormalizePayload(JObject payload)
        {
            var copy = payload != null ? (JObject)payload.DeepClone() : new JObject();
            foreach (var key in UnboundPayloadKeys)
            {
                copy.Remove(key);
            }
            return copy;
        }

        internal string GetTenantId(ClaimsPrincipal principal)
        {
            return principal?.FindFirst(_options.TenantClaimType ?? "tenant_id")?.Value ?? "default";
        }

        internal static bool IsSameActor(string ticketActorId, ClaimsPrincipal approver, string approverId)
        {
            if (string.Equals(ticketActorId, approverId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var nameId = approver?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (!string.IsNullOrEmpty(nameId) && string.Equals(ticketActorId, nameId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var identityName = approver?.Identity?.Name;
            if (!string.IsNullOrEmpty(identityName) && string.Equals(ticketActorId, identityName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        internal static string GetActorId(ClaimsPrincipal principal)
        {
            if (principal == null) return "anonymous";

            string[] claimTypes =
            {
                ClaimTypes.NameIdentifier,
                "sub",
                "oid",
                "http://schemas.microsoft.com/identity/claims/objectidentifier",
                "client_id"
            };

            foreach (var claimType in claimTypes)
            {
                var value = principal.FindFirst(claimType)?.Value;
                if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
            }

            if (!string.IsNullOrWhiteSpace(principal.Identity?.Name))
            {
                return principal.Identity.Name.Trim();
            }

            return "anonymous";
        }
    }
}
