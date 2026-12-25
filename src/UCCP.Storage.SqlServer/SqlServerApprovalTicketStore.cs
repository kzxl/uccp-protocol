using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UCCP.Core.Contracts.Storage;

namespace UCCP.Storage.SqlServer
{
    /// <summary>SQL Server backed <see cref="IApprovalTicketStore"/> with status-based optimistic concurrency.</summary>
    public class SqlServerApprovalTicketStore : SqlServerStoreBase, IApprovalTicketStore
    {
        public SqlServerApprovalTicketStore(string connectionString, SqlServerStoreOptions options = null)
            : base(connectionString, options)
        {
        }

        public SqlServerApprovalTicketStore(Func<DbConnection> connectionFactory, SqlServerStoreOptions options = null)
            : base(connectionFactory, options)
        {
        }

        public async Task CreateAsync(ApprovalTicket ticket, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (ticket == null) throw new ArgumentNullException(nameof(ticket));
            if (string.IsNullOrEmpty(ticket.TicketId)) throw new ArgumentException("TicketId is required.", nameof(ticket));

            try
            {
                await ExecuteAsync(Statements.ApprovalTicketInsert, ToParameters(ticket), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsDuplicateKey(ex))
            {
                throw new InvalidOperationException($"Approval ticket '{ticket.TicketId}' already exists.", ex);
            }
        }

        public async Task<ApprovalTicket> GetAsync(string ticketId, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrEmpty(ticketId)) return null;

            var row = await QuerySingleOrDefaultAsync<ApprovalTicketRow>(
                Statements.ApprovalTicketSelect,
                new { TicketId = ticketId },
                cancellationToken).ConfigureAwait(false);

            return row == null ? null : ToTicket(row);
        }

        public async Task<bool> UpdateAsync(
            ApprovalTicket ticket,
            ApprovalTicketStatus expectedStatus,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (ticket == null) throw new ArgumentNullException(nameof(ticket));
            if (string.IsNullOrEmpty(ticket.TicketId)) return false;

            int affected = await ExecuteAsync(
                Statements.ApprovalTicketUpdate,
                new
                {
                    TicketId = ticket.TicketId,
                    Status = (int)ticket.Status,
                    ExpiresUtc = ticket.ExpiresUtc,
                    DecidedBy = ticket.DecidedBy,
                    DecidedUtc = ticket.DecidedUtc,
                    DecisionNote = ticket.DecisionNote,
                    ConsumedUtc = ticket.ConsumedUtc,
                    ExpectedStatus = (int)expectedStatus,
                    NowUtc = DateTime.UtcNow
                },
                cancellationToken).ConfigureAwait(false);

            return affected == 1;
        }

        public async Task<IReadOnlyList<ApprovalTicket>> ListPendingAsync(
            string tenantId = null,
            int maxResults = 100,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var rows = await QueryListAsync<ApprovalTicketRow>(
                Statements.ApprovalTicketListPending,
                new
                {
                    MaxResults = maxResults > 0 ? maxResults : 100,
                    PendingStatus = (int)ApprovalTicketStatus.Pending,
                    NowUtc = DateTime.UtcNow,
                    TenantId = tenantId
                },
                cancellationToken).ConfigureAwait(false);

            return rows.Select(ToTicket).ToList();
        }

        private static object ToParameters(ApprovalTicket ticket)
        {
            return new
            {
                TicketId = ticket.TicketId,
                CapabilityId = ticket.CapabilityId,
                PayloadJson = ticket.PayloadJson,
                ActorId = ticket.ActorId,
                TenantId = ticket.TenantId,
                RequiredRole = ticket.RequiredRole,
                Reason = ticket.Reason,
                Status = (int)ticket.Status,
                CreatedUtc = ticket.CreatedUtc,
                ExpiresUtc = ticket.ExpiresUtc,
                DecidedBy = ticket.DecidedBy,
                DecidedUtc = ticket.DecidedUtc,
                DecisionNote = ticket.DecisionNote,
                ConsumedUtc = ticket.ConsumedUtc
            };
        }

        private static ApprovalTicket ToTicket(ApprovalTicketRow row)
        {
            return new ApprovalTicket
            {
                TicketId = row.TicketId,
                CapabilityId = row.CapabilityId,
                PayloadJson = row.PayloadJson,
                ActorId = row.ActorId,
                TenantId = row.TenantId,
                RequiredRole = row.RequiredRole,
                Reason = row.Reason,
                Status = (ApprovalTicketStatus)row.Status,
                CreatedUtc = AsUtc(row.CreatedUtc),
                ExpiresUtc = AsUtc(row.ExpiresUtc),
                DecidedBy = row.DecidedBy,
                DecidedUtc = AsUtc(row.DecidedUtc),
                DecisionNote = row.DecisionNote,
                ConsumedUtc = AsUtc(row.ConsumedUtc)
            };
        }

        internal sealed class ApprovalTicketRow
        {
            public string TicketId { get; set; }
            public string CapabilityId { get; set; }
            public string PayloadJson { get; set; }
            public string ActorId { get; set; }
            public string TenantId { get; set; }
            public string RequiredRole { get; set; }
            public string Reason { get; set; }
            public int Status { get; set; }
            public DateTime CreatedUtc { get; set; }
            public DateTime ExpiresUtc { get; set; }
            public string DecidedBy { get; set; }
            public DateTime? DecidedUtc { get; set; }
            public string DecisionNote { get; set; }
            public DateTime? ConsumedUtc { get; set; }
        }
    }
}
