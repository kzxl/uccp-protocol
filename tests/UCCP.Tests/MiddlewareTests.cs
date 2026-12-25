using System.Security.Claims;
using Newtonsoft.Json.Linq;
using UCCP.Core.Contracts.Envelopes;
using UCCP.Core.Contracts.Execution;
using UCCP.Core.Contracts.Storage;
using UCCP.Runtime;
using UCCP.Runtime.Middleware;
using UCCP.Runtime.Storage;

namespace UCCP.Tests
{
    public class MiddlewareTests
    {
        private const string CapabilityId = "jobs.task.run@v1";

        private sealed class RecordingMiddleware : IUccpMiddleware
        {
            private readonly string _name;
            private readonly List<string> _log;

            public RecordingMiddleware(string name, List<string> log)
            {
                _name = name;
                _log = log;
            }

            public async Task<UccpResponseEnvelope> InvokeAsync(
                UccpRequestEnvelope request,
                ClaimsPrincipal principal,
                UccpMiddlewareNext next,
                CancellationToken cancellationToken)
            {
                _log.Add(_name + ":before");
                var response = await next(request, principal, cancellationToken);
                _log.Add(_name + ":after");
                return response;
            }
        }

        private sealed class ShortCircuitMiddleware : IUccpMiddleware
        {
            public Task<UccpResponseEnvelope> InvokeAsync(
                UccpRequestEnvelope request,
                ClaimsPrincipal principal,
                UccpMiddlewareNext next,
                CancellationToken cancellationToken)
            {
                return Task.FromResult(new UccpResponseEnvelope
                {
                    RequestId = request.RequestId,
                    Status = ExecutionStatus.Failed,
                    Error = new UccpError { Code = "TEST_BLOCKED", Message = "Blocked by middleware." }
                });
            }
        }

        private sealed class ItemsProbeMiddleware : IUccpMiddleware
        {
            public bool SawReservedItem { get; private set; }
            public bool SawCustomItem { get; private set; }

            public Task<UccpResponseEnvelope> InvokeAsync(
                UccpRequestEnvelope request,
                ClaimsPrincipal principal,
                UccpMiddlewareNext next,
                CancellationToken cancellationToken)
            {
                SawReservedItem = request.Items.ContainsKey(UccpRequestItemKeys.ApprovalVerified);
                SawCustomItem = request.Items.ContainsKey("custom.trace");
                return next(request, principal, cancellationToken);
            }
        }

        private static UccpRequestEnvelope Request(string? idempotencyKey = null)
        {
            return new UccpRequestEnvelope { CapabilityId = CapabilityId, IdempotencyKey = idempotencyKey, Payload = new JObject() };
        }

        [Fact]
        public async Task Middleware_RunsInRegistrationOrderAroundCore()
        {
            var log = new List<string>();
            var options = new UccpRuntimeOptions
            {
                Middleware = { new RecordingMiddleware("outer", log), new RecordingMiddleware("inner", log) }
            };
            var fixture = new RuntimeFixture(options);
            fixture.Register(CapabilityId, new DelegateExecutor((p, c) =>
            {
                log.Add("core");
                return new ExecutionResult { Success = true };
            }));

            var response = await fixture.Runtime.ExecuteAsync(Request(), TestPrincipals.Create("user_1"));

            Assert.Equal(ExecutionStatus.Success, response.Status);
            Assert.Equal(new[] { "outer:before", "inner:before", "core", "inner:after", "outer:after" }, log);
        }

        [Fact]
        public async Task Middleware_CanShortCircuitBeforeExecution()
        {
            var log = new List<string>();
            var options = new UccpRuntimeOptions
            {
                Middleware = { new RecordingMiddleware("outer", log), new ShortCircuitMiddleware(), new RecordingMiddleware("never", log) }
            };
            var fixture = new RuntimeFixture(options);
            var executor = fixture.Register(CapabilityId);

            var response = await fixture.Runtime.ExecuteAsync(Request(), TestPrincipals.Create("user_1"));

            Assert.Equal("TEST_BLOCKED", response.Error.Code);
            Assert.Equal(0, executor.Calls);
            Assert.Equal(new[] { "outer:before", "outer:after" }, log);
        }

        [Fact]
        public async Task Middleware_ReservedItemsAreClearedBeforePipeline()
        {
            var probe = new ItemsProbeMiddleware();
            var fixture = new RuntimeFixture(new UccpRuntimeOptions { Middleware = { probe } });
            fixture.Register(CapabilityId);
            var request = Request();
            request.Items[UccpRequestItemKeys.ApprovalVerified] = new ApprovalTicket();
            request.Items["custom.trace"] = "trace-1";

            await fixture.Runtime.ExecuteAsync(request, TestPrincipals.Create("user_1"));

            Assert.False(probe.SawReservedItem);
            Assert.True(probe.SawCustomItem);
        }

        [Fact]
        public async Task TimingMiddleware_ReportsCapabilityStatusAndElapsedTime()
        {
            var entries = new List<UccpTimingEntry>();
            var lines = new List<string>();
            var options = new UccpRuntimeOptions
            {
                Middleware = { new TimingLoggingMiddleware(entries.Add), new TimingLoggingMiddleware(lines.Add) }
            };
            var fixture = new RuntimeFixture(options);
            fixture.Register(CapabilityId);

            await fixture.Runtime.ExecuteAsync(Request(), TestPrincipals.Create("user_1"));
            await fixture.Runtime.ExecuteAsync(new UccpRequestEnvelope { CapabilityId = "jobs.unknown@v1" }, TestPrincipals.Create("user_1"));

            Assert.Equal(2, entries.Count);
            Assert.Equal(CapabilityId, entries[0].CapabilityId);
            Assert.Equal(ExecutionStatus.Success, entries[0].Status);
            Assert.True(entries[0].ElapsedMs >= 0);
            Assert.Equal("UCCP_404_CAPABILITY_NOT_FOUND", entries[1].ErrorCode);
            Assert.Contains("UCCP_404_CAPABILITY_NOT_FOUND", lines[1]);
        }

        [Fact]
        public async Task RateLimitMiddleware_RejectsRequestsBeyondBudgetPerActor()
        {
            var options = new UccpRuntimeOptions
            {
                Middleware = { new InMemoryRateLimitMiddleware(2, TimeSpan.FromMinutes(1)) }
            };
            var fixture = new RuntimeFixture(options);
            var executor = fixture.Register(CapabilityId);
            var user = TestPrincipals.Create("user_1");

            var first = await fixture.Runtime.ExecuteAsync(Request(), user);
            var second = await fixture.Runtime.ExecuteAsync(Request(), user);
            var third = await fixture.Runtime.ExecuteAsync(Request(), user);
            var otherActor = await fixture.Runtime.ExecuteAsync(Request(), TestPrincipals.Create("user_2"));

            Assert.Equal(ExecutionStatus.Success, first.Status);
            Assert.Equal(ExecutionStatus.Success, second.Status);
            Assert.Equal("UCCP_429_RATE_LIMITED", third.Error.Code);
            Assert.True(third.Error.Retryable);
            Assert.Equal(ExecutionStatus.Success, otherActor.Status);
            Assert.Equal(3, executor.Calls);
        }
    }

    public class RuntimeIdempotencyTests
    {
        private const string CapabilityId = "jobs.task.run@v1";

        private sealed class CountingIdempotencyStore : IIdempotencyStore
        {
            private readonly InMemoryIdempotencyStore _inner = new InMemoryIdempotencyStore();

            public int Reservations { get; private set; }
            public int Saves { get; private set; }
            public int Removals { get; private set; }

            public Task<IdempotencyRecord> TryGetAsync(string key, CancellationToken cancellationToken = default)
            {
                return _inner.TryGetAsync(key, cancellationToken);
            }

            public Task<bool> TryReserveAsync(string key, TimeSpan ttl, CancellationToken cancellationToken = default)
            {
                Reservations++;
                return _inner.TryReserveAsync(key, ttl, cancellationToken);
            }

            public Task SaveAsync(IdempotencyRecord record, TimeSpan ttl, CancellationToken cancellationToken = default)
            {
                Saves++;
                return _inner.SaveAsync(record, ttl, cancellationToken);
            }

            public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
            {
                Removals++;
                return _inner.RemoveAsync(key, cancellationToken);
            }
        }

        [Fact]
        public async Task PluggableStore_ReservesSavesAndReplays()
        {
            var store = new CountingIdempotencyStore();
            var fixture = new RuntimeFixture(new UccpRuntimeOptions { IdempotencyStore = store });
            var executor = fixture.Register(CapabilityId);
            var request = new UccpRequestEnvelope { CapabilityId = CapabilityId, IdempotencyKey = "key-1", Payload = new JObject() };

            var first = await fixture.Runtime.ExecuteAsync(request, TestPrincipals.Create("user_1"));
            var replay = await fixture.Runtime.ExecuteAsync(request, TestPrincipals.Create("user_1"));

            Assert.Same(store, fixture.Runtime.IdempotencyStore);
            Assert.Equal(1, executor.Calls);
            Assert.Equal(1, store.Reservations);
            Assert.Equal(1, store.Saves);
            Assert.Equal(first.Summary, replay.Summary);
            Assert.Equal(0.0, replay.ExecutionDurationMs);
        }

        [Fact]
        public async Task RejectedRequest_ReleasesReservationForCorrectedRetry()
        {
            var fixture = new RuntimeFixture();
            var executor = fixture.Register(CapabilityId, configure: d => d.InputSchema = JObject.Parse(@"{ ""type"": ""object"", ""required"": [""target""] }"));

            var invalid = await fixture.Runtime.ExecuteAsync(
                new UccpRequestEnvelope { CapabilityId = CapabilityId, IdempotencyKey = "key-2", Payload = new JObject() },
                TestPrincipals.Create("user_1"));
            var corrected = await fixture.Runtime.ExecuteAsync(
                new UccpRequestEnvelope { CapabilityId = CapabilityId, IdempotencyKey = "key-2", Payload = new JObject { ["target"] = "t1" } },
                TestPrincipals.Create("user_1"));

            Assert.Equal("UCCP_400_VALIDATION_ERROR", invalid.Error.Code);
            Assert.Equal(ExecutionStatus.Success, corrected.Status);
            Assert.Equal(1, executor.Calls);
        }

        [Fact]
        public async Task InFlightReservation_ReturnsConcurrentConflict()
        {
            var store = new InMemoryIdempotencyStore();
            await store.TryReserveAsync($"tenant_a:{CapabilityId}:user_1:key-3", TimeSpan.FromMinutes(1));
            var fixture = new RuntimeFixture(new UccpRuntimeOptions { IdempotencyStore = store });
            var executor = fixture.Register(CapabilityId);

            var response = await fixture.Runtime.ExecuteAsync(
                new UccpRequestEnvelope { CapabilityId = CapabilityId, IdempotencyKey = "key-3", Payload = new JObject() },
                TestPrincipals.Create("user_1"));

            Assert.Equal("UCCP_409_CONCURRENT_CONFLICT", response.Error.Code);
            Assert.Equal(0, executor.Calls);
        }
    }
}
