using Newtonsoft.Json.Linq;
using UCCP.Core.Contracts.Context;
using UCCP.Core.Contracts.Descriptors;
using UCCP.Core.Contracts.Execution;
using UCCP.Core.Contracts.Storage;
using UCCP.Core.Contracts.Workflow;
using UCCP.Runtime.Registry;
using UCCP.Runtime.Storage;
using UCCP.Runtime.Workflow;

namespace UCCP.Tests
{
    public class SagaPersistenceTests
    {
        private readonly InMemoryCapabilityRegistry _registry = new InMemoryCapabilityRegistry();
        private readonly InMemorySagaStateStore _store = new InMemorySagaStateStore();
        private readonly LightweightDagRunner _runner;
        private readonly ExecutionContextData _context = new ExecutionContextData { TenantId = "tenant_a" };

        public SagaPersistenceTests()
        {
            _runner = new LightweightDagRunner(_registry, _store);
        }

        private DelegateExecutor Register(string capabilityId, Func<JObject, ExecutionResult> func)
        {
            var executor = new DelegateExecutor((p, c) => func(p));
            _registry.Register(new CapabilityDescriptor { Id = capabilityId }, executor);
            return executor;
        }

        private static WorkflowDefinition TwoStepWorkflow(string secondCapability = "steps.second@v1")
        {
            return new WorkflowDefinition
            {
                WorkflowId = "wf.two.steps@v1",
                Steps = new List<WorkflowStep>
                {
                    new WorkflowStep
                    {
                        StepId = "first",
                        CapabilityId = "steps.first@v1",
                        CompensatingCapabilityId = "steps.first.undo@v1"
                    },
                    new WorkflowStep
                    {
                        StepId = "second",
                        CapabilityId = secondCapability,
                        DependsOn = new List<string> { "first" },
                        InputMapper = (results, input) => new JObject { ["value"] = results["first"].Data["value"] }
                    }
                }
            };
        }

        [Fact]
        public async Task Success_PersistsCheckpointsAndCompletedStatus()
        {
            Register("steps.first@v1", p => new ExecutionResult { Success = true, Summary = "first done", Data = new JObject { ["value"] = 5 } });
            Register("steps.second@v1", p => new ExecutionResult { Success = true, Data = new JObject { ["doubled"] = (int)p["value"]! * 2 } });

            var result = await _runner.ExecuteWorkflowAsync(TwoStepWorkflow(), new JObject(), _context, "saga-success", CancellationToken.None);
            var state = await _store.GetAsync("saga-success");

            Assert.True(result.Success);
            Assert.Equal(10, (int)result.Data["doubled"]!);
            Assert.Equal(SagaStatus.Completed, state!.Status);
            Assert.Equal(new[] { "first", "second" }, state.CompletedStepIds);
            Assert.Equal("first done", (string?)state.StepOutputs["first"]["summary"]);
            Assert.Equal(5, (int)state.StepOutputs["first"]["data"]!["value"]!);
            Assert.Equal("tenant_a", state.TenantId);
        }

        [Fact]
        public async Task Failure_PersistsCompensatedStatusAndCompensatedSteps()
        {
            Register("steps.first@v1", p => new ExecutionResult { Success = true, Data = new JObject { ["value"] = 1 } });
            var undo = Register("steps.first.undo@v1", p => new ExecutionResult { Success = true });
            Register("steps.second@v1", p => new ExecutionResult { Success = false, ErrorMessage = "downstream unavailable" });

            var result = await _runner.ExecuteWorkflowAsync(TwoStepWorkflow(), new JObject(), _context, "saga-compensated", CancellationToken.None);
            var state = await _store.GetAsync("saga-compensated");

            Assert.False(result.Success);
            Assert.Equal("UCCP_500_WORKFLOW_FAILED", result.ErrorCode);
            Assert.Equal(1, undo.Calls);
            Assert.Equal(SagaStatus.Compensated, state!.Status);
            Assert.Contains("first", state.CompensatedStepIds);
            Assert.Contains("downstream unavailable", state.ErrorMessage);
        }

        [Fact]
        public async Task FailedCompensation_PersistsFailedStatus_AndResumeRetriesRollback()
        {
            Register("steps.first@v1", p => new ExecutionResult { Success = true, Data = new JObject { ["value"] = 1 } });
            Register("steps.first.undo@v1", p => new ExecutionResult { Success = false, ErrorMessage = "undo unavailable" });
            Register("steps.second@v1", p => new ExecutionResult { Success = false, ErrorMessage = "boom" });

            var result = await _runner.ExecuteWorkflowAsync(TwoStepWorkflow(), new JObject(), _context, "saga-failed", CancellationToken.None);
            var failedState = await _store.GetAsync("saga-failed");

            Assert.Equal("UCCP_500_COMPENSATION_FAILED", result.ErrorCode);
            Assert.Equal(SagaStatus.Failed, failedState!.Status);
            Assert.Empty(failedState.CompensatedStepIds);

            var undo = Register("steps.first.undo@v1", p => new ExecutionResult { Success = true });
            var resumed = await _runner.ResumeAsync("saga-failed", TwoStepWorkflow(), new JObject(), _context);
            var finalState = await _store.GetAsync("saga-failed");

            Assert.False(resumed.Success);
            Assert.Equal("UCCP_500_WORKFLOW_FAILED", resumed.ErrorCode);
            Assert.Equal(1, undo.Calls);
            Assert.Equal(SagaStatus.Compensated, finalState!.Status);
        }

        [Fact]
        public async Task Resume_SkipsCompletedStepsAndRestoresTheirOutputs()
        {
            var first = Register("steps.first@v1", p => new ExecutionResult { Success = true, Data = new JObject { ["value"] = 99 } });
            JObject? secondInput = null;
            var second = Register("steps.second@v1", p =>
            {
                secondInput = p;
                return new ExecutionResult { Success = true, Summary = "second done" };
            });

            await _store.SaveAsync(new SagaState
            {
                SagaId = "saga-resume",
                WorkflowId = "wf.two.steps@v1",
                TenantId = "tenant_a",
                Status = SagaStatus.Running,
                CompletedStepIds = new List<string> { "first" },
                StepOutputs = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase)
                {
                    ["first"] = new JObject { ["summary"] = "checkpointed", ["data"] = new JObject { ["value"] = 7 } }
                }
            });

            var result = await _runner.ResumeAsync("saga-resume", TwoStepWorkflow(), new JObject(), _context);
            var state = await _store.GetAsync("saga-resume");

            Assert.True(result.Success);
            Assert.Equal("second done", result.Summary);
            Assert.Equal(0, first.Calls);
            Assert.Equal(1, second.Calls);
            Assert.Equal(7, (int)secondInput!["value"]!);
            Assert.Equal(SagaStatus.Completed, state!.Status);
        }

        [Fact]
        public async Task Resume_CompletedSaga_DoesNotReexecute()
        {
            var first = Register("steps.first@v1", p => new ExecutionResult { Success = true, Data = new JObject { ["value"] = 2 } });
            var second = Register("steps.second@v1", p => new ExecutionResult { Success = true, Summary = "final" });
            await _runner.ExecuteWorkflowAsync(TwoStepWorkflow(), new JObject(), _context, "saga-done", CancellationToken.None);

            var resumed = await _runner.ResumeAsync("saga-done", TwoStepWorkflow(), new JObject(), _context);

            Assert.True(resumed.Success);
            Assert.Equal("final", resumed.Summary);
            Assert.Equal(1, first.Calls);
            Assert.Equal(1, second.Calls);
        }

        [Fact]
        public async Task SkippedSteps_AreCheckpointedButNeverCompensated()
        {
            Register("steps.first@v1", p => new ExecutionResult { Success = true });
            var undo = Register("steps.first.undo@v1", p => new ExecutionResult { Success = true });
            Register("steps.second@v1", p => new ExecutionResult { Success = false, ErrorMessage = "fail" });
            var workflow = TwoStepWorkflow();
            workflow.Steps[0].Condition = _ => false;
            workflow.Steps[1].InputMapper = null;

            await _runner.ExecuteWorkflowAsync(workflow, new JObject(), _context, "saga-skip", CancellationToken.None);
            var state = await _store.GetAsync("saga-skip");

            Assert.Contains("first", state!.SkippedStepIds);
            Assert.Equal(0, undo.Calls);
            Assert.Equal(SagaStatus.Compensated, state.Status);
        }

        [Fact]
        public async Task Resume_GuardsUnknownSagaWorkflowMismatchAndDuplicateStart()
        {
            Register("steps.first@v1", p => new ExecutionResult { Success = true, Data = new JObject { ["value"] = 1 } });
            Register("steps.second@v1", p => new ExecutionResult { Success = true });
            await _runner.ExecuteWorkflowAsync(TwoStepWorkflow(), new JObject(), _context, "saga-guard", CancellationToken.None);

            var otherWorkflow = TwoStepWorkflow();
            otherWorkflow.WorkflowId = "wf.other@v1";

            await Assert.ThrowsAsync<KeyNotFoundException>(() => _runner.ResumeAsync("saga-missing", TwoStepWorkflow(), new JObject(), _context));
            await Assert.ThrowsAsync<InvalidOperationException>(() => _runner.ResumeAsync("saga-guard", otherWorkflow, new JObject(), _context));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _runner.ExecuteWorkflowAsync(TwoStepWorkflow(), new JObject(), _context, "saga-guard", CancellationToken.None));
        }

        [Fact]
        public async Task V1Constructor_UsesInMemoryCheckpointStore()
        {
            var runner = new LightweightDagRunner(_registry);
            Register("steps.first@v1", p => new ExecutionResult { Success = true, Data = new JObject { ["value"] = 3 } });
            Register("steps.second@v1", p => new ExecutionResult { Success = true });

            var result = await runner.ExecuteWorkflowAsync(TwoStepWorkflow(), new JObject(), _context, CancellationToken.None);

            Assert.True(result.Success);
            Assert.IsType<InMemorySagaStateStore>(runner.SagaStateStore);
        }
    }
}
