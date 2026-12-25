using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UCCP.Core.Contracts.Context;
using UCCP.Core.Contracts.Execution;
using UCCP.Core.Contracts.Storage;
using UCCP.Core.Contracts.Workflow;
using UCCP.Runtime.Diagnostics;
using UCCP.Runtime.Registry;
using UCCP.Runtime.Storage;

namespace UCCP.Runtime.Workflow
{
    /// <summary>
    /// DAG workflow runner with saga semantics. Every completed step is checkpointed (identifier and output) in an
    /// <see cref="ISagaStateStore"/>; on failure completed steps are compensated in reverse completion order and the
    /// saga moves through Compensating to Compensated (or Failed when a compensation cannot run).
    /// </summary>
    public class LightweightDagRunner : IWorkflowEngine
    {
        private const int MaxAllowedSteps = 50;
        private const string OutputSummaryKey = "summary";
        private const string OutputDataKey = "data";

        private readonly InMemoryCapabilityRegistry _registry;
        private readonly ISagaStateStore _sagaStore;

        /// <summary>v1.0-compatible constructor. Checkpoints are kept in an <see cref="InMemorySagaStateStore"/>.</summary>
        public LightweightDagRunner(InMemoryCapabilityRegistry registry)
            : this(registry, null)
        {
        }

        public LightweightDagRunner(InMemoryCapabilityRegistry registry, ISagaStateStore sagaStateStore)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _sagaStore = sagaStateStore ?? new InMemorySagaStateStore();
        }

        public ISagaStateStore SagaStateStore
        {
            get { return _sagaStore; }
        }

        public void ValidateWorkflow(WorkflowDefinition workflow)
        {
            if (workflow == null) throw new ArgumentNullException(nameof(workflow));
            if (workflow.Steps == null || workflow.Steps.Count == 0)
            {
                throw new ArgumentException("Workflow must contain at least one step.", nameof(workflow));
            }

            if (workflow.Steps.Count > MaxAllowedSteps)
            {
                throw new ArgumentException($"Workflow exceeds maximum allowed steps cap ({MaxAllowedSteps}).", nameof(workflow));
            }

            // Cycle Detection using Kahn's Algorithm
            var inDegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var adjacency = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (var step in workflow.Steps)
            {
                if (string.IsNullOrEmpty(step.StepId))
                {
                    throw new ArgumentException("Workflow step is missing StepId.", nameof(workflow));
                }

                if (adjacency.ContainsKey(step.StepId))
                {
                    throw new ArgumentException($"Workflow contains duplicate StepId '{step.StepId}'.", nameof(workflow));
                }

                inDegree[step.StepId] = step.DependsOn?.Count ?? 0;
                adjacency[step.StepId] = new List<string>();
            }

            foreach (var step in workflow.Steps)
            {
                if (step.DependsOn != null)
                {
                    foreach (var dep in step.DependsOn)
                    {
                        if (!adjacency.ContainsKey(dep))
                        {
                            throw new InvalidOperationException($"Step '{step.StepId}' depends on nonexistent step '{dep}'.");
                        }
                        adjacency[dep].Add(step.StepId);
                    }
                }
            }

            var queue = new Queue<string>(inDegree.Where(kvp => kvp.Value == 0).Select(kvp => kvp.Key));
            int processedCount = 0;

            while (queue.Count > 0)
            {
                var curr = queue.Dequeue();
                processedCount++;

                foreach (var neighbor in adjacency[curr])
                {
                    inDegree[neighbor]--;
                    if (inDegree[neighbor] == 0)
                    {
                        queue.Enqueue(neighbor);
                    }
                }
            }

            if (processedCount != workflow.Steps.Count)
            {
                throw new InvalidOperationException($"Circular dependency / loop detected in workflow '{workflow.WorkflowId}'. Kahn sort processed only {processedCount} of {workflow.Steps.Count} steps.");
            }
        }

        /// <summary>v1.0 entry point. Runs the workflow under a newly generated saga identifier.</summary>
        public Task<ExecutionResult> ExecuteWorkflowAsync(
            WorkflowDefinition workflow,
            JObject initialInput,
            ExecutionContextData context,
            CancellationToken cancellationToken)
        {
            return ExecuteWorkflowAsync(workflow, initialInput, context, Guid.NewGuid().ToString("N"), cancellationToken);
        }

        /// <summary>Runs the workflow under the caller-supplied <paramref name="sagaId"/> so it can later be resumed or inspected.</summary>
        public async Task<ExecutionResult> ExecuteWorkflowAsync(
            WorkflowDefinition workflow,
            JObject initialInput,
            ExecutionContextData context,
            string sagaId,
            CancellationToken cancellationToken)
        {
            if (workflow == null) throw new ArgumentNullException(nameof(workflow));
            if (string.IsNullOrEmpty(sagaId)) throw new ArgumentNullException(nameof(sagaId));

            // 1. Pre-validate DAG topology before starting execution
            ValidateWorkflow(workflow);

            var existing = await _sagaStore.GetAsync(sagaId, cancellationToken).ConfigureAwait(false);
            if (existing != null)
            {
                throw new InvalidOperationException($"Saga '{sagaId}' already exists. Use ResumeAsync to continue it.");
            }

            var state = new SagaState
            {
                SagaId = sagaId,
                WorkflowId = workflow.WorkflowId,
                TenantId = context?.TenantId,
                Status = SagaStatus.Running
            };

            await _sagaStore.SaveAsync(state, cancellationToken).ConfigureAwait(false);
            return await RunAsync(workflow, initialInput, context, state, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Resumes a persisted saga. Running sagas continue after their last checkpoint without re-executing completed
        /// steps; Compensating or Failed sagas retry outstanding compensations; Completed and Compensated sagas return
        /// their terminal result without executing anything.
        /// </summary>
        public async Task<ExecutionResult> ResumeAsync(
            string sagaId,
            WorkflowDefinition workflow,
            JObject initialInput,
            ExecutionContextData context,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrEmpty(sagaId)) throw new ArgumentNullException(nameof(sagaId));
            if (workflow == null) throw new ArgumentNullException(nameof(workflow));

            ValidateWorkflow(workflow);

            var state = await _sagaStore.GetAsync(sagaId, cancellationToken).ConfigureAwait(false);
            if (state == null)
            {
                throw new KeyNotFoundException($"Saga '{sagaId}' does not exist.");
            }

            EnsureCollections(state);

            if (!string.IsNullOrEmpty(state.WorkflowId)
                && !string.Equals(state.WorkflowId, workflow.WorkflowId, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Saga '{sagaId}' belongs to workflow '{state.WorkflowId}', not '{workflow.WorkflowId}'.");
            }

            var stateTenant = string.IsNullOrEmpty(state.TenantId) ? "default" : state.TenantId;
            var callerTenant = string.IsNullOrEmpty(context?.TenantId) ? "default" : context.TenantId;
            if (!string.Equals(stateTenant, callerTenant, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException($"Saga '{sagaId}' belongs to a different tenant.");
            }

            switch (state.Status)
            {
                case SagaStatus.Running:
                    return await RunAsync(workflow, initialInput, context, state, cancellationToken).ConfigureAwait(false);

                case SagaStatus.Completed:
                    return BuildFinalResult(workflow, RestoreResults(state));

                case SagaStatus.Compensated:
                    return BuildFailureResult(workflow, state.ErrorMessage, compensationFailed: false);

                default:
                    // Compensating (crashed mid-rollback) or Failed (a compensation could not run): retry the rollback.
                    bool allCompensated = await CompensateAsync(workflow, state, context).ConfigureAwait(false);
                    return BuildFailureResult(workflow, state.ErrorMessage, !allCompensated);
            }
        }

        private async Task<ExecutionResult> RunAsync(
            WorkflowDefinition workflow,
            JObject initialInput,
            ExecutionContextData context,
            SagaState state,
            CancellationToken cancellationToken)
        {
            var stepResults = RestoreResults(state);
            var completedSteps = new HashSet<string>(state.CompletedStepIds, StringComparer.OrdinalIgnoreCase);
            var remainingSteps = workflow.Steps.Where(s => !completedSteps.Contains(s.StepId)).ToList();

            try
            {
                while (remainingSteps.Count > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // Find steps ready to execute (all dependencies satisfied)
                    var readySteps = remainingSteps
                        .Where(s => s.DependsOn == null || s.DependsOn.All(d => completedSteps.Contains(d)))
                        .ToList();

                    if (readySteps.Count == 0)
                    {
                        throw new InvalidOperationException($"Deadlock detected in workflow '{workflow.WorkflowId}': Unsatisfied step prerequisites.");
                    }

                    // Conditions and input mappers observe a stable snapshot of the results completed so far.
                    var snapshot = new Dictionary<string, ExecutionResult>(stepResults, StringComparer.OrdinalIgnoreCase);
                    var outcomes = await Task.WhenAll(readySteps.Select(step =>
                        ExecuteStepAsync(step, snapshot, initialInput, context, cancellationToken))).ConfigureAwait(false);

                    // Checkpoint every successful sibling first so that all of them are compensated on failure.
                    StepOutcome firstFailure = null;
                    foreach (var outcome in outcomes)
                    {
                        if (!outcome.Result.Success)
                        {
                            if (firstFailure == null) firstFailure = outcome;
                            continue;
                        }

                        stepResults[outcome.Step.StepId] = outcome.Result;
                        completedSteps.Add(outcome.Step.StepId);
                        remainingSteps.Remove(outcome.Step);

                        state.CompletedStepIds.Add(outcome.Step.StepId);
                        if (outcome.Skipped) state.SkippedStepIds.Add(outcome.Step.StepId);
                        state.StepOutputs[outcome.Step.StepId] = new JObject
                        {
                            [OutputSummaryKey] = outcome.Result.Summary,
                            [OutputDataKey] = outcome.Result.Data != null ? outcome.Result.Data.DeepClone() : null
                        };
                    }

                    // Always persist completed siblings using CancellationToken.None so cancellation never loses compensation state.
                    await _sagaStore.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);

                    if (firstFailure != null)
                    {
                        throw new WorkflowStepFailedException(
                            $"Step '{firstFailure.Step.StepId}' failed: {firstFailure.Result.ErrorMessage}");
                    }
                }

                state.Status = SagaStatus.Completed;
                state.ErrorMessage = null;
                await TrySaveAsync(state).ConfigureAwait(false);
                UccpDiagnostics.RecordSaga(workflow.WorkflowId, SagaStatus.Completed);

                return BuildFinalResult(workflow, stepResults);
            }
            catch (Exception ex)
            {
                state.Status = SagaStatus.Compensating;
                state.ErrorMessage = ex.Message;
                await TrySaveAsync(state).ConfigureAwait(false);

                // Run saga compensations in reverse completion order
                bool allCompensated = await CompensateAsync(workflow, state, context).ConfigureAwait(false);
                return BuildFailureResult(workflow, ex.Message, !allCompensated);
            }
        }

        private async Task<StepOutcome> ExecuteStepAsync(
            WorkflowStep step,
            Dictionary<string, ExecutionResult> stepResults,
            JObject initialInput,
            ExecutionContextData context,
            CancellationToken cancellationToken)
        {
            try
            {
                if (step.Condition != null && !step.Condition(stepResults))
                {
                    return new StepOutcome(step, new ExecutionResult { Success = true, Summary = "Step skipped by condition." }, skipped: true);
                }

                var executor = _registry.GetExecutor(step.CapabilityId);
                if (executor == null)
                {
                    return new StepOutcome(step, new ExecutionResult
                    {
                        Success = false,
                        ErrorCode = "UCCP_404_CAPABILITY_NOT_FOUND",
                        ErrorMessage = $"Capability '{step.CapabilityId}' required by step '{step.StepId}' is not registered."
                    }, skipped: false);
                }

                var input = step.InputMapper != null
                    ? step.InputMapper(stepResults, initialInput)
                    : initialInput;

                var result = await executor.ExecuteAsync(input, context, cancellationToken).ConfigureAwait(false);
                return new StepOutcome(step, result ?? new ExecutionResult { Success = false, ErrorMessage = "Executor returned no result." }, skipped: false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Return a cancelled outcome so parallel siblings that already completed are still checkpointed & compensated.
                return new StepOutcome(step, new ExecutionResult
                {
                    Success = false,
                    ErrorCode = "UCCP_499_CANCELLED",
                    ErrorMessage = $"Step '{step.StepId}' was cancelled."
                }, skipped: false);
            }
            catch (Exception ex)
            {
                return new StepOutcome(step, new ExecutionResult
                {
                    Success = false,
                    ErrorCode = "UCCP_500_INTERNAL_ERROR",
                    ErrorMessage = ex.Message
                }, skipped: false);
            }
        }

        /// <summary>Compensates completed, non-skipped, not yet compensated steps in reverse order. Returns true when all succeeded.</summary>
        private async Task<bool> CompensateAsync(WorkflowDefinition workflow, SagaState state, ExecutionContextData context)
        {
            var stepsById = workflow.Steps.ToDictionary(s => s.StepId, StringComparer.OrdinalIgnoreCase);
            var skipped = new HashSet<string>(state.SkippedStepIds, StringComparer.OrdinalIgnoreCase);
            var compensated = new HashSet<string>(state.CompensatedStepIds, StringComparer.OrdinalIgnoreCase);
            var results = RestoreResults(state);
            bool allSucceeded = true;

            state.Status = SagaStatus.Compensating;

            for (int i = state.CompletedStepIds.Count - 1; i >= 0; i--)
            {
                var stepId = state.CompletedStepIds[i];
                if (skipped.Contains(stepId) || compensated.Contains(stepId)) continue;

                WorkflowStep step;
                if (!stepsById.TryGetValue(stepId, out step) || string.IsNullOrEmpty(step.CompensatingCapabilityId))
                {
                    continue; // Nothing to undo for this step.
                }

                try
                {
                    var compExecutor = _registry.GetExecutor(step.CompensatingCapabilityId);
                    if (compExecutor == null)
                    {
                        allSucceeded = false;
                        continue;
                    }

                    ExecutionResult stepResult;
                    if (!results.TryGetValue(stepId, out stepResult)) stepResult = new ExecutionResult { Success = true };

                    var compInput = step.CompensationInputMapper != null
                        ? step.CompensationInputMapper(stepResult)
                        : stepResult.Data;

                    var compResult = await compExecutor.ExecuteAsync(compInput, context, CancellationToken.None).ConfigureAwait(false);
                    if (compResult != null && !compResult.Success)
                    {
                        allSucceeded = false;
                        continue;
                    }

                    state.CompensatedStepIds.Add(stepId);
                    compensated.Add(stepId);
                    await TrySaveAsync(state).ConfigureAwait(false);
                }
                catch
                {
                    allSucceeded = false;
                }
            }

            state.Status = allSucceeded ? SagaStatus.Compensated : SagaStatus.Failed;
            await TrySaveAsync(state).ConfigureAwait(false);
            UccpDiagnostics.RecordSaga(workflow.WorkflowId, state.Status);
            return allSucceeded;
        }

        private async Task TrySaveAsync(SagaState state)
        {
            try
            {
                await _sagaStore.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Checkpoint persistence must never block compensation; the saga can be resumed from the last saved state.
            }
        }

        private static void EnsureCollections(SagaState state)
        {
            if (state.CompletedStepIds == null) state.CompletedStepIds = new List<string>();
            if (state.SkippedStepIds == null) state.SkippedStepIds = new List<string>();
            if (state.CompensatedStepIds == null) state.CompensatedStepIds = new List<string>();
            if (state.StepOutputs == null) state.StepOutputs = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
        }

        private static Dictionary<string, ExecutionResult> RestoreResults(SagaState state)
        {
            var results = new Dictionary<string, ExecutionResult>(StringComparer.OrdinalIgnoreCase);
            if (state.StepOutputs == null) return results;

            foreach (var kvp in state.StepOutputs)
            {
                var checkpoint = kvp.Value ?? new JObject();
                var summary = checkpoint[OutputSummaryKey];
                results[kvp.Key] = new ExecutionResult
                {
                    Success = true,
                    Summary = summary != null && summary.Type != JTokenType.Null ? summary.ToString() : null,
                    Data = checkpoint[OutputDataKey] as JObject
                };
            }

            return results;
        }

        private static ExecutionResult BuildFinalResult(WorkflowDefinition workflow, Dictionary<string, ExecutionResult> stepResults)
        {
            var finalStep = workflow.Steps.LastOrDefault();
            ExecutionResult finalResult;
            if (finalStep != null && stepResults.TryGetValue(finalStep.StepId, out finalResult))
            {
                return finalResult;
            }

            return new ExecutionResult { Success = true, Summary = "Workflow completed successfully." };
        }

        private static ExecutionResult BuildFailureResult(WorkflowDefinition workflow, string reason, bool compensationFailed)
        {
            var suffix = compensationFailed
                ? "(One or more compensations failed; saga state is Failed and can be resumed.)"
                : "(All compensations rolled back).";

            return new ExecutionResult
            {
                Success = false,
                ErrorMessage = $"Workflow '{workflow.WorkflowId}' execution failed: {reason} {suffix}",
                ErrorCode = compensationFailed ? "UCCP_500_COMPENSATION_FAILED" : "UCCP_500_WORKFLOW_FAILED"
            };
        }

        private sealed class StepOutcome
        {
            public StepOutcome(WorkflowStep step, ExecutionResult result, bool skipped)
            {
                Step = step;
                Result = result;
                Skipped = skipped;
            }

            public WorkflowStep Step { get; }
            public ExecutionResult Result { get; }
            public bool Skipped { get; }
        }

        private sealed class WorkflowStepFailedException : Exception
        {
            public WorkflowStepFailedException(string message)
                : base(message)
            {
            }
        }
    }
}
