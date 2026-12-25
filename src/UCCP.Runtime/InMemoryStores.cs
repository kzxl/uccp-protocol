using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UCCP.Core.Contracts.Storage;

namespace UCCP.Runtime.Storage
{
    /// <summary>Process-local idempotency store. Suitable for single-node deployments and tests.</summary>
    public class InMemoryIdempotencyStore : IIdempotencyStore
    {
        private readonly ConcurrentDictionary<string, IdempotencyRecord> _records =
            new ConcurrentDictionary<string, IdempotencyRecord>(StringComparer.Ordinal);

        public Task<IdempotencyRecord> TryGetAsync(string key, CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(key)) return Task.FromResult<IdempotencyRecord>(null);

            IdempotencyRecord record;
            if (_records.TryGetValue(key, out record))
            {
                if (record.IsExpired(DateTime.UtcNow))
                {
                    RemoveIfSame(key, record);
                    return Task.FromResult<IdempotencyRecord>(null);
                }

                return Task.FromResult(Copy(record));
            }

            return Task.FromResult<IdempotencyRecord>(null);
        }

        public Task<bool> TryReserveAsync(string key, TimeSpan ttl, CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(key)) throw new ArgumentNullException(nameof(key));

            var now = DateTime.UtcNow;
            var reservation = new IdempotencyRecord
            {
                Key = key,
                IsCompleted = false,
                CreatedUtc = now,
                ExpiresUtc = now.Add(ttl)
            };

            while (true)
            {
                if (_records.TryAdd(key, reservation)) return Task.FromResult(true);

                IdempotencyRecord existing;
                if (!_records.TryGetValue(key, out existing)) continue;

                if (!existing.IsExpired(now)) return Task.FromResult(false);

                if (((ICollection<KeyValuePair<string, IdempotencyRecord>>)_records)
                    .Remove(new KeyValuePair<string, IdempotencyRecord>(key, existing)))
                {
                    continue;
                }
            }
        }

        public Task SaveAsync(IdempotencyRecord record, TimeSpan ttl, CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (record == null) throw new ArgumentNullException(nameof(record));
            if (string.IsNullOrEmpty(record.Key)) throw new ArgumentException("Idempotency record key is required.", nameof(record));

            var copy = Copy(record);
            copy.ExpiresUtc = DateTime.UtcNow.Add(ttl);
            _records[copy.Key] = copy;
            return Task.FromResult(0);
        }

        public Task RemoveAsync(string key, CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.IsNullOrEmpty(key))
            {
                IdempotencyRecord removed;
                _records.TryRemove(key, out removed);
            }
            return Task.FromResult(0);
        }

        /// <summary>Removes expired records. Returns the number of removed entries.</summary>
        public int PurgeExpired()
        {
            var now = DateTime.UtcNow;
            int removed = 0;
            foreach (var kvp in _records)
            {
                if (kvp.Value.IsExpired(now) && RemoveIfSame(kvp.Key, kvp.Value)) removed++;
            }
            return removed;
        }

        private bool RemoveIfSame(string key, IdempotencyRecord record)
        {
            return ((ICollection<KeyValuePair<string, IdempotencyRecord>>)_records)
                .Remove(new KeyValuePair<string, IdempotencyRecord>(key, record));
        }

        private static IdempotencyRecord Copy(IdempotencyRecord r)
        {
            return new IdempotencyRecord
            {
                Key = r.Key,
                IsCompleted = r.IsCompleted,
                ResponseJson = r.ResponseJson,
                CreatedUtc = r.CreatedUtc,
                ExpiresUtc = r.ExpiresUtc
            };
        }
    }

    /// <summary>Process-local approval ticket store with optimistic status-based concurrency.</summary>
    public class InMemoryApprovalTicketStore : IApprovalTicketStore
    {
        private readonly ConcurrentDictionary<string, ApprovalTicket> _tickets =
            new ConcurrentDictionary<string, ApprovalTicket>(StringComparer.Ordinal);

        private readonly object _updateLock = new object();

        public Task CreateAsync(ApprovalTicket ticket, CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ticket == null) throw new ArgumentNullException(nameof(ticket));
            if (string.IsNullOrEmpty(ticket.TicketId)) throw new ArgumentException("TicketId is required.", nameof(ticket));

            if (!_tickets.TryAdd(ticket.TicketId, ticket.Clone()))
            {
                throw new InvalidOperationException($"Approval ticket '{ticket.TicketId}' already exists.");
            }

            return Task.FromResult(0);
        }

        public Task<ApprovalTicket> GetAsync(string ticketId, CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(ticketId)) return Task.FromResult<ApprovalTicket>(null);

            ApprovalTicket ticket;
            return Task.FromResult(_tickets.TryGetValue(ticketId, out ticket) ? ticket.Clone() : null);
        }

        public Task<bool> UpdateAsync(
            ApprovalTicket ticket,
            ApprovalTicketStatus expectedStatus,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ticket == null) throw new ArgumentNullException(nameof(ticket));

            lock (_updateLock)
            {
                ApprovalTicket current;
                if (!_tickets.TryGetValue(ticket.TicketId ?? string.Empty, out current) || current.Status != expectedStatus)
                {
                    return Task.FromResult(false);
                }

                _tickets[ticket.TicketId] = ticket.Clone();
                return Task.FromResult(true);
            }
        }

        public Task<IReadOnlyList<ApprovalTicket>> ListPendingAsync(
            string tenantId = null,
            int maxResults = 100,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var now = DateTime.UtcNow;

            var pending = _tickets.Values
                .Where(t => t.Status == ApprovalTicketStatus.Pending && !t.IsExpired(now))
                .Where(t => tenantId == null || string.Equals(t.TenantId, tenantId, StringComparison.OrdinalIgnoreCase))
                .OrderBy(t => t.CreatedUtc)
                .Take(maxResults > 0 ? maxResults : 100)
                .Select(t => t.Clone())
                .ToList();

            return Task.FromResult<IReadOnlyList<ApprovalTicket>>(pending);
        }
    }

    /// <summary>Process-local, tenant-scoped context handle store with TTL expiry.</summary>
    public class InMemoryContextHandleStore : IContextHandleStore
    {
        private readonly ConcurrentDictionary<string, ContextHandleEntry> _entries =
            new ConcurrentDictionary<string, ContextHandleEntry>(StringComparer.Ordinal);

        public int Count
        {
            get { return _entries.Count; }
        }

        public Task SaveAsync(ContextHandleEntry entry, CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            if (string.IsNullOrEmpty(entry.Handle)) throw new ArgumentException("Handle is required.", nameof(entry));

            _entries[entry.Handle] = entry;
            return Task.FromResult(0);
        }

        public Task<ContextHandleEntry> TryGetAsync(string handle, string tenantId, CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(handle)) return Task.FromResult<ContextHandleEntry>(null);

            ContextHandleEntry entry;
            if (!_entries.TryGetValue(handle, out entry)) return Task.FromResult<ContextHandleEntry>(null);

            if (entry.IsExpired(DateTime.UtcNow))
            {
                ContextHandleEntry removed;
                _entries.TryRemove(handle, out removed);
                return Task.FromResult<ContextHandleEntry>(null);
            }

            var normalizedTenant = string.IsNullOrEmpty(tenantId) ? "default" : tenantId;
            var entryTenant = string.IsNullOrEmpty(entry.TenantId) ? "default" : entry.TenantId;
            if (!string.Equals(entryTenant, normalizedTenant, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult<ContextHandleEntry>(null);
            }

            return Task.FromResult(entry);
        }

        public Task RemoveAsync(string handle, string tenantId, CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ContextHandleEntry entry;
            if (!string.IsNullOrEmpty(handle) && _entries.TryGetValue(handle, out entry))
            {
                var normalizedTenant = string.IsNullOrEmpty(tenantId) ? "default" : tenantId;
                var entryTenant = string.IsNullOrEmpty(entry.TenantId) ? "default" : entry.TenantId;
                if (string.Equals(entryTenant, normalizedTenant, StringComparison.OrdinalIgnoreCase))
                {
                    _entries.TryRemove(handle, out entry);
                }
            }
            return Task.FromResult(0);
        }

        public int PurgeExpired()
        {
            var now = DateTime.UtcNow;
            int removed = 0;
            foreach (var kvp in _entries)
            {
                ContextHandleEntry entry;
                if (kvp.Value.IsExpired(now) && _entries.TryRemove(kvp.Key, out entry)) removed++;
            }
            return removed;
        }
    }

    /// <summary>Process-local saga checkpoint store. States are deep-copied on read and write.</summary>
    public class InMemorySagaStateStore : ISagaStateStore
    {
        private readonly ConcurrentDictionary<string, SagaState> _states =
            new ConcurrentDictionary<string, SagaState>(StringComparer.Ordinal);

        public Task SaveAsync(SagaState state, CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (state == null) throw new ArgumentNullException(nameof(state));
            if (string.IsNullOrEmpty(state.SagaId)) throw new ArgumentException("SagaId is required.", nameof(state));

            var copy = state.Clone();
            copy.UpdatedUtc = DateTime.UtcNow;
            _states[copy.SagaId] = copy;
            return Task.FromResult(0);
        }

        public Task<SagaState> GetAsync(string sagaId, CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(sagaId)) return Task.FromResult<SagaState>(null);

            SagaState state;
            return Task.FromResult(_states.TryGetValue(sagaId, out state) ? state.Clone() : null);
        }
    }
}
