using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using UCCP.Core.Contracts.Envelopes;
using UCCP.Core.Contracts.Execution;

namespace UCCP.Runtime.Middleware
{
    /// <summary>Timing record emitted by <see cref="TimingLoggingMiddleware"/>.</summary>
    public class UccpTimingEntry
    {
        public string RequestId { get; set; }
        public string CapabilityId { get; set; }
        public ExecutionStatus Status { get; set; }
        public string ErrorCode { get; set; }
        public double ElapsedMs { get; set; }
    }

    /// <summary>Measures wall-clock time of each request and forwards it to a logging callback.</summary>
    public class TimingLoggingMiddleware : IUccpMiddleware
    {
        private readonly Action<UccpTimingEntry> _sink;

        public TimingLoggingMiddleware(Action<UccpTimingEntry> sink)
        {
            _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        }

        public TimingLoggingMiddleware(Action<string> log)
        {
            if (log == null) throw new ArgumentNullException(nameof(log));
            _sink = e => log(string.Format(
                CultureInfo.InvariantCulture,
                "[UCCP] {0} {1} -> {2}{3} in {4:F2} ms",
                e.RequestId,
                e.CapabilityId,
                e.Status,
                string.IsNullOrEmpty(e.ErrorCode) ? string.Empty : " (" + e.ErrorCode + ")",
                e.ElapsedMs));
        }

        public async Task<UccpResponseEnvelope> InvokeAsync(
            UccpRequestEnvelope request,
            ClaimsPrincipal principal,
            UccpMiddlewareNext next,
            CancellationToken cancellationToken)
        {
            if (next == null) throw new ArgumentNullException(nameof(next));

            var sw = Stopwatch.StartNew();
            var response = await next(request, principal, cancellationToken).ConfigureAwait(false);
            sw.Stop();

            try
            {
                _sink(new UccpTimingEntry
                {
                    RequestId = response?.RequestId ?? request?.RequestId,
                    CapabilityId = request?.CapabilityId,
                    Status = response != null ? response.Status : ExecutionStatus.Failed,
                    ErrorCode = response?.Error?.Code,
                    ElapsedMs = sw.Elapsed.TotalMilliseconds
                });
            }
            catch
            {
                // Logging must never break the execution path.
            }

            return response;
        }
    }

    /// <summary>
    /// Fixed-window, process-local rate limiter. Requests are partitioned by a key selector
    /// (default: tenant + actor) and rejected with <c>UCCP_429_RATE_LIMITED</c> once the window budget is spent.
    /// </summary>
    public class InMemoryRateLimitMiddleware : IUccpMiddleware
    {
        private class Window
        {
            public long WindowStartTicks;
            public int Count;
        }

        private readonly int _permitLimit;
        private readonly TimeSpan _window;
        private readonly Func<UccpRequestEnvelope, ClaimsPrincipal, string> _keySelector;
        private readonly ConcurrentDictionary<string, Window> _windows = new ConcurrentDictionary<string, Window>(StringComparer.Ordinal);
        private long _lastSweepTicks = DateTime.UtcNow.Ticks;

        public InMemoryRateLimitMiddleware(
            int permitLimit,
            TimeSpan window,
            Func<UccpRequestEnvelope, ClaimsPrincipal, string> keySelector = null)
        {
            if (permitLimit <= 0) throw new ArgumentOutOfRangeException(nameof(permitLimit));
            if (window <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(window));

            _permitLimit = permitLimit;
            _window = window;
            _keySelector = keySelector ?? DefaultKey;
        }

        public Task<UccpResponseEnvelope> InvokeAsync(
            UccpRequestEnvelope request,
            ClaimsPrincipal principal,
            UccpMiddlewareNext next,
            CancellationToken cancellationToken)
        {
            if (next == null) throw new ArgumentNullException(nameof(next));

            long now = DateTime.UtcNow.Ticks;
            SweepIfDue(now);

            var key = _keySelector(request, principal) ?? "anonymous";
            var window = _windows.GetOrAdd(key, _ => new Window { WindowStartTicks = now });

            bool allowed;
            long retryAfterTicks;
            lock (window)
            {
                if (now - window.WindowStartTicks >= _window.Ticks)
                {
                    window.WindowStartTicks = now;
                    window.Count = 0;
                }

                allowed = window.Count < _permitLimit;
                if (allowed) window.Count++;
                retryAfterTicks = Math.Max(0, window.WindowStartTicks + _window.Ticks - now);
            }

            if (allowed) return next(request, principal, cancellationToken);

            var retryAfterMs = TimeSpan.FromTicks(retryAfterTicks).TotalMilliseconds;
            return Task.FromResult(new UccpResponseEnvelope
            {
                ProtocolVersion = request?.ProtocolVersion ?? "1.0",
                RequestId = request?.RequestId ?? Guid.NewGuid().ToString("D"),
                CorrelationId = request?.CorrelationId,
                Status = ExecutionStatus.Failed,
                Error = new UccpError
                {
                    Code = "UCCP_429_RATE_LIMITED",
                    Category = "RATE_LIMIT",
                    Retryable = true,
                    Message = $"Rate limit of {_permitLimit} requests per {_window.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s exceeded.",
                    Remediation = $"Retry after {Math.Ceiling(retryAfterMs).ToString(CultureInfo.InvariantCulture)} ms."
                }
            });
        }

        private static string DefaultKey(UccpRequestEnvelope request, ClaimsPrincipal principal)
        {
            var tenant = principal?.FindFirst("tenant_id")?.Value ?? "default";
            var actor = principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? principal?.Identity?.Name ?? "anonymous";
            return tenant + "|" + actor;
        }

        private void SweepIfDue(long now)
        {
            long last = Interlocked.Read(ref _lastSweepTicks);
            long interval = Math.Max(_window.Ticks * 4, TimeSpan.FromMinutes(1).Ticks);
            if (now - last < interval) return;
            if (Interlocked.CompareExchange(ref _lastSweepTicks, now, last) != last) return;

            foreach (var kvp in _windows)
            {
                if (now - Volatile.Read(ref kvp.Value.WindowStartTicks) >= _window.Ticks * 2)
                {
                    Window removed;
                    _windows.TryRemove(kvp.Key, out removed);
                }
            }
        }
    }
}
