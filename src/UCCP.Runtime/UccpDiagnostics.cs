using System;
using UCCP.Core.Contracts.Envelopes;
using UCCP.Core.Contracts.Storage;
#if NET8_0_OR_GREATER
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
#endif

namespace UCCP.Runtime.Diagnostics
{
    /// <summary>
    /// OpenTelemetry-compatible instrumentation for UCCP. On .NET 8 and later an <c>ActivitySource</c> and a <c>Meter</c>,
    /// both named <see cref="ActivitySourceName"/> (<c>"UCCP"</c>), are active; on netstandard2.0 every call is a no-op.
    /// </summary>
    /// <remarks>
    /// Metric tags are intentionally low-cardinality: only registered capability identifiers, execution status,
    /// workflow identifiers and saga status are emitted. Tenant identifiers, context handles, idempotency keys,
    /// actor identifiers and request identifiers are never attached to metrics or activities.
    /// Subscribe with <c>AddSource("UCCP")</c> and <c>AddMeter("UCCP")</c> in OpenTelemetry.
    /// </remarks>
    public static class UccpDiagnostics
    {
        /// <summary>Name of the UCCP <c>ActivitySource</c>.</summary>
        public const string ActivitySourceName = "UCCP";

        /// <summary>Name of the UCCP <c>Meter</c>.</summary>
        public const string MeterName = "UCCP";

        /// <summary>Instrumentation version reported by the source and meter.</summary>
        public const string InstrumentationVersion = "2.1.0";

        /// <summary>Counter of capability executions, tagged with capability and status.</summary>
        public const string ExecutionCounterName = "uccp.executions";

        /// <summary>Histogram of capability execution duration in milliseconds, tagged with capability and status.</summary>
        public const string ExecutionDurationName = "uccp.execution.duration";

        /// <summary>Counter of policy denials, tagged with capability.</summary>
        public const string PolicyDenialCounterName = "uccp.policy.denials";

        /// <summary>Counter of executions suspended for human approval, tagged with capability.</summary>
        public const string PendingApprovalCounterName = "uccp.approvals.pending";

        /// <summary>Counter of finished sagas, tagged with workflow and terminal saga status.</summary>
        public const string SagaCounterName = "uccp.sagas";

        /// <summary>Name of the activity wrapping one capability execution.</summary>
        public const string ExecuteActivityName = "uccp.execute";

        public const string CapabilityTag = "uccp.capability";
        public const string StatusTag = "uccp.status";
        public const string WorkflowTag = "uccp.workflow";

        /// <summary>Tag value used when the requested capability is not registered (bounds tag cardinality).</summary>
        public const string UnregisteredCapability = "unregistered";

        /// <summary>True when the current target framework emits telemetry (.NET 8 and later).</summary>
        public static bool IsEnabled
        {
            get
            {
#if NET8_0_OR_GREATER
                return true;
#else
                return false;
#endif
            }
        }

#if NET8_0_OR_GREATER
        private static readonly ActivitySource Source = new ActivitySource(ActivitySourceName, InstrumentationVersion);
        private static readonly Meter UccpMeter = new Meter(MeterName, InstrumentationVersion);

        private static readonly Counter<long> Executions =
            UccpMeter.CreateCounter<long>(ExecutionCounterName, "{execution}", "Number of UCCP capability executions.");

        private static readonly Histogram<double> ExecutionDuration =
            UccpMeter.CreateHistogram<double>(ExecutionDurationName, "ms", "Duration of UCCP capability executions.");

        private static readonly Counter<long> PolicyDenials =
            UccpMeter.CreateCounter<long>(PolicyDenialCounterName, "{denial}", "Number of UCCP policy denials.");

        private static readonly Counter<long> PendingApprovals =
            UccpMeter.CreateCounter<long>(PendingApprovalCounterName, "{approval}", "Number of UCCP executions suspended for human approval.");

        private static readonly Counter<long> Sagas =
            UccpMeter.CreateCounter<long>(SagaCounterName, "{saga}", "Number of finished UCCP sagas.");
#endif

        internal static ExecutionScope StartExecution(string capabilityTag)
        {
#if NET8_0_OR_GREATER
            var activity = Source.StartActivity(ExecuteActivityName, ActivityKind.Internal);
            if (activity != null) activity.SetTag(CapabilityTag, capabilityTag);
            return new ExecutionScope(capabilityTag, activity);
#else
            return new ExecutionScope(capabilityTag);
#endif
        }

        internal static void RecordPolicyDenial(string capabilityTag)
        {
#if NET8_0_OR_GREATER
            PolicyDenials.Add(1, new KeyValuePair<string, object>(CapabilityTag, capabilityTag));
#endif
        }

        internal static void RecordPendingApproval(string capabilityTag)
        {
#if NET8_0_OR_GREATER
            PendingApprovals.Add(1, new KeyValuePair<string, object>(CapabilityTag, capabilityTag));
#endif
        }

        internal static void RecordSaga(string workflowId, SagaStatus status)
        {
#if NET8_0_OR_GREATER
            Sagas.Add(
                1,
                new KeyValuePair<string, object>(WorkflowTag, workflowId ?? "unknown"),
                new KeyValuePair<string, object>(StatusTag, status.ToString()));
#endif
        }

        /// <summary>Tracks one capability execution: activity lifetime plus counter and duration histogram.</summary>
        internal sealed class ExecutionScope : IDisposable
        {
            private readonly string _capabilityTag;
            private readonly long _startTimestamp;
            private bool _completed;
#if NET8_0_OR_GREATER
            private readonly Activity _activity;

            internal ExecutionScope(string capabilityTag, Activity activity)
            {
                _capabilityTag = capabilityTag;
                _activity = activity;
                _startTimestamp = Stopwatch.GetTimestamp();
            }
#else
            internal ExecutionScope(string capabilityTag)
            {
                _capabilityTag = capabilityTag;
                _startTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            }
#endif

            /// <summary>Records the outcome once. A null status records the execution as faulted.</summary>
            internal void Complete(ExecutionStatus? status)
            {
                if (_completed) return;
                _completed = true;

#if NET8_0_OR_GREATER
                var statusText = status.HasValue ? status.Value.ToString() : "Faulted";
                var elapsedMs = Stopwatch.GetElapsedTime(_startTimestamp).TotalMilliseconds;
                var capability = new KeyValuePair<string, object>(CapabilityTag, _capabilityTag);
                var statusTag = new KeyValuePair<string, object>(StatusTag, statusText);

                Executions.Add(1, capability, statusTag);
                ExecutionDuration.Record(elapsedMs, capability, statusTag);

                if (_activity != null)
                {
                    _activity.SetTag(StatusTag, statusText);
                    bool failed = !status.HasValue || status.Value == ExecutionStatus.Failed || status.Value == ExecutionStatus.Cancelled;
                    _activity.SetStatus(failed ? ActivityStatusCode.Error : ActivityStatusCode.Ok);
                }
#else
                GC.KeepAlive(status);
                GC.KeepAlive(_capabilityTag);
                GC.KeepAlive(_startTimestamp);
#endif
            }

            public void Dispose()
            {
#if NET8_0_OR_GREATER
                if (_activity != null) _activity.Dispose();
#endif
            }
        }
    }
}
