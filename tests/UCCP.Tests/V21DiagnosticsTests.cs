using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Newtonsoft.Json.Linq;
using UCCP.Core.Contracts.Envelopes;
using UCCP.Core.Contracts.Execution;
using UCCP.Core.Contracts.Workflow;
using UCCP.Runtime;
using UCCP.Runtime.Approval;
using UCCP.Runtime.Diagnostics;
using UCCP.Runtime.Workflow;

namespace UCCP.Tests
{
    /// <summary>Captures UCCP measurements; tests filter by unique capability or workflow identifiers to stay parallel-safe.</summary>
    internal sealed class UccpMeasurementCollector : IDisposable
    {
        private readonly MeterListener _listener = new MeterListener();

        public UccpMeasurementCollector()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == UccpDiagnostics.MeterName) listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, state) => Record(instrument, value, tags));
            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, state) => Record(instrument, value, tags));
            _listener.Start();
        }

        public ConcurrentQueue<(string Instrument, double Value, Dictionary<string, object?> Tags)> Measurements { get; } =
            new ConcurrentQueue<(string, double, Dictionary<string, object?>)>();

        public List<(string Instrument, double Value, Dictionary<string, object?> Tags)> For(string tagKey, string tagValue)
        {
            return Measurements.Where(m => m.Tags.TryGetValue(tagKey, out var v) && Equals(v, tagValue)).ToList();
        }

        private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var tag in tags) map[tag.Key] = tag.Value;
            Measurements.Enqueue((instrument.Name, value, map));
        }

        public void Dispose()
        {
            _listener.Dispose();
        }
    }

    public class V21DiagnosticsTests
    {
        [Fact]
        public void Diagnostics_AreEnabledOnNet8_WithUccpNames()
        {
            Assert.True(UccpDiagnostics.IsEnabled);
            Assert.Equal("UCCP", UccpDiagnostics.ActivitySourceName);
            Assert.Equal("UCCP", UccpDiagnostics.MeterName);
        }

        [Fact]
        public async Task Execution_EmitsCounterAndDuration_WithLowCardinalityTags()
        {
            using var collector = new UccpMeasurementCollector();
            var capabilityId = "diag.success." + Guid.NewGuid().ToString("N") + "@v1";
            var fixture = new RuntimeFixture();
            fixture.Register(capabilityId);

            await fixture.Runtime.ExecuteAsync(
                new UccpRequestEnvelope
                {
                    CapabilityId = capabilityId,
                    IdempotencyKey = "idem-secret-key",
                    ContextHandle = "ctx_hnd:tenant_a:x:y",
                    Payload = new JObject()
                },
                TestPrincipals.Create("user_1", "tenant_secret"));

            var measurements = collector.For(UccpDiagnostics.CapabilityTag, capabilityId);
            Assert.Contains(measurements, m => m.Instrument == UccpDiagnostics.ExecutionCounterName && m.Value == 1
                && Equals(m.Tags[UccpDiagnostics.StatusTag], "Success"));
            Assert.Contains(measurements, m => m.Instrument == UccpDiagnostics.ExecutionDurationName && m.Value >= 0);

            foreach (var measurement in measurements)
            {
                Assert.All(measurement.Tags.Keys, key =>
                {
                    Assert.DoesNotContain("tenant", key, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("handle", key, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("idempotency", key, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("actor", key, StringComparison.OrdinalIgnoreCase);
                });
                Assert.DoesNotContain(measurement.Tags.Values, v => v is string s && (s.Contains("tenant_secret") || s.Contains("idem-secret-key") || s.Contains("ctx_hnd")));
            }
        }

        [Fact]
        public async Task UnregisteredCapability_IsTaggedWithBoundedValue()
        {
            using var collector = new UccpMeasurementCollector();
            var fixture = new RuntimeFixture();
            var randomId = "diag.unknown." + Guid.NewGuid().ToString("N");

            var response = await fixture.Runtime.ExecuteAsync(new UccpRequestEnvelope { CapabilityId = randomId }, TestPrincipals.Create("user_1"));

            Assert.Equal(ExecutionStatus.Failed, response.Status);
            Assert.DoesNotContain(collector.Measurements, m => m.Tags.Values.Any(v => Equals(v, randomId)));
            Assert.Contains(collector.Measurements, m => Equals(m.Tags.GetValueOrDefault(UccpDiagnostics.CapabilityTag), UccpDiagnostics.UnregisteredCapability));
        }

        [Fact]
        public async Task PolicyDenial_AndPendingApproval_AreCounted()
        {
            using var collector = new UccpMeasurementCollector();
            var suffix = Guid.NewGuid().ToString("N");
            var deniedId = "diag.denied." + suffix + "@v1";
            var approvalId = "diag.approval." + suffix + "@v1";
            var fixture = new RuntimeFixture(new UccpRuntimeOptions { ApprovalManager = new ApprovalManager() });
            fixture.Register(deniedId, configure: d => d.Security.RequiredRoles = new List<string> { "Administrator" });
            fixture.Register(approvalId, configure: d => d.Security.HumanApprovalRequired = true);

            await fixture.Runtime.ExecuteAsync(new UccpRequestEnvelope { CapabilityId = deniedId, Payload = new JObject() }, TestPrincipals.Create("user_1"));
            await fixture.Runtime.ExecuteAsync(new UccpRequestEnvelope { CapabilityId = approvalId, Payload = new JObject() }, TestPrincipals.Create("user_1"));

            Assert.Contains(collector.For(UccpDiagnostics.CapabilityTag, deniedId), m => m.Instrument == UccpDiagnostics.PolicyDenialCounterName);
            Assert.Contains(collector.For(UccpDiagnostics.CapabilityTag, approvalId), m => m.Instrument == UccpDiagnostics.PendingApprovalCounterName);
            Assert.Contains(collector.For(UccpDiagnostics.CapabilityTag, approvalId), m => m.Instrument == UccpDiagnostics.ExecutionCounterName
                && Equals(m.Tags[UccpDiagnostics.StatusTag], "PendingApproval"));
        }

        [Fact]
        public async Task Saga_CompletionIsCounted()
        {
            using var collector = new UccpMeasurementCollector();
            var workflowId = "diag.workflow." + Guid.NewGuid().ToString("N");
            var fixture = new RuntimeFixture();
            fixture.Register("diag.step@v1");
            var runner = new LightweightDagRunner(fixture.Registry);

            var result = await runner.ExecuteWorkflowAsync(
                new WorkflowDefinition
                {
                    WorkflowId = workflowId,
                    Steps = new List<WorkflowStep> { new WorkflowStep { StepId = "only", CapabilityId = "diag.step@v1" } }
                },
                new JObject(),
                new UCCP.Core.Contracts.Context.ExecutionContextData(),
                CancellationToken.None);

            Assert.True(result.Success);
            Assert.Contains(collector.For(UccpDiagnostics.WorkflowTag, workflowId), m => m.Instrument == UccpDiagnostics.SagaCounterName
                && Equals(m.Tags[UccpDiagnostics.StatusTag], "Completed"));
        }

        [Fact]
        public async Task Execution_StartsActivityOnUccpSource()
        {
            var capabilityId = "diag.activity." + Guid.NewGuid().ToString("N") + "@v1";
            var stopped = new ConcurrentQueue<Activity>();
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == UccpDiagnostics.ActivitySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> options) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity => stopped.Enqueue(activity)
            };
            ActivitySource.AddActivityListener(listener);

            var fixture = new RuntimeFixture();
            fixture.Register(capabilityId);
            await fixture.Runtime.ExecuteAsync(new UccpRequestEnvelope { CapabilityId = capabilityId, Payload = new JObject() }, TestPrincipals.Create("user_1"));

            var activity = Assert.Single(stopped, a => Equals(a.GetTagItem(UccpDiagnostics.CapabilityTag), capabilityId));
            Assert.Equal(UccpDiagnostics.ExecuteActivityName, activity.OperationName);
            Assert.Equal("Success", activity.GetTagItem(UccpDiagnostics.StatusTag));
            Assert.Equal(ActivityStatusCode.Ok, activity.Status);
            Assert.DoesNotContain(activity.TagObjects, t => t.Key.Contains("tenant", StringComparison.OrdinalIgnoreCase));
        }
    }
}
