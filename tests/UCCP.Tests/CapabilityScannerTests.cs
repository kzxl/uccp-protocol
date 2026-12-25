using Newtonsoft.Json.Linq;
using UCCP.Core.Contracts.Attributes;
using UCCP.Core.Contracts.Context;
using UCCP.Core.Contracts.Envelopes;
using UCCP.Core.Contracts.Execution;
using UCCP.Runtime.Registry;

namespace UCCP.Tests
{
    public class TextLengthResult
    {
        public int Length { get; set; }
    }

    /// <summary>Plain service exposing capabilities through method-level attributes.</summary>
    public class SampleTextService
    {
        [UccpCapability("text.echo@v1", Domain = "text", Description = "Repeats a message.")]
        public string Echo(string message, int repeat = 1)
        {
            return string.Concat(Enumerable.Repeat(message, repeat));
        }

        [UccpCapability("text.measure@v1", Domain = "text")]
        public async Task<TextLengthResult> MeasureAsync(string value, CancellationToken cancellationToken)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            return new TextLengthResult { Length = value.Length };
        }

        [UccpCapability("text.whoami@v1", Domain = "text")]
        public ExecutionResult WhoAmI(ExecutionContextData context)
        {
            return new ExecutionResult { Success = true, Summary = context.UserId };
        }

        [UccpCapability("text.raw@v1", Domain = "text")]
        public JObject Raw(JObject payload)
        {
            return new JObject { ["keys"] = payload.Count };
        }

        [UccpCapability("text.wait@v1", Domain = "text")]
        public async Task<int> WaitAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        [UccpCapability("text.publish@v1", Domain = "text", RequiresApproval = true)]
        [UccpSecurity("Editor", RequiredPermissions = new[] { "text.write" }, ApproverRole = "Reviewer")]
        public void Publish()
        {
        }

        public string NotExposed()
        {
            return "hidden";
        }
    }

    public class CapabilityScannerTests
    {
        private static ICapabilityExecutor Executor(string capabilityId)
        {
            return CapabilityScanner.Scan(new SampleTextService()).Single(c => c.Descriptor.Id == capabilityId).Executor;
        }

        [Fact]
        public void Scan_DiscoversOnlyAttributedMethods()
        {
            var scanned = CapabilityScanner.Scan(new SampleTextService());

            Assert.Equal(6, scanned.Count);
            Assert.DoesNotContain(scanned, c => c.Descriptor.Name == nameof(SampleTextService.NotExposed));
            Assert.Contains(scanned, c => c.Descriptor.Id == "text.echo@v1" && c.Descriptor.Domain == "text" && c.Descriptor.Name == "Echo");
        }

        [Fact]
        public void Scan_MapsSecurityAttributes()
        {
            var publish = CapabilityScanner.Scan(new SampleTextService()).Single(c => c.Descriptor.Id == "text.publish@v1").Descriptor;

            Assert.True(publish.Security.HumanApprovalRequired);
            Assert.Contains("Editor", publish.Security.RequiredRoles);
            Assert.Contains("text.write", publish.Security.RequiredPermissions);
            Assert.Equal("Reviewer", publish.Security.ApproverRole);
        }

        [Fact]
        public void Scan_BuildsInputSchemaFromParameters()
        {
            var echo = CapabilityScanner.Scan(new SampleTextService()).Single(c => c.Descriptor.Id == "text.echo@v1").Descriptor;
            var schema = echo.InputSchema;

            Assert.Equal("string", (string?)schema["properties"]!["message"]!["type"]);
            Assert.Equal("integer", (string?)schema["properties"]!["repeat"]!["type"]);
            Assert.Equal(new[] { "message" }, schema["required"]!.Values<string>().ToArray());
            Assert.False((bool)schema["additionalProperties"]!);

            var measure = CapabilityScanner.Scan(new SampleTextService()).Single(c => c.Descriptor.Id == "text.measure@v1").Descriptor;
            Assert.Null(measure.InputSchema["properties"]!["cancellationToken"]);
        }

        [Fact]
        public async Task Execute_BindsParametersCaseInsensitivelyWithDefaults()
        {
            var executor = Executor("text.echo@v1");

            var repeated = await executor.ExecuteAsync(new JObject { ["Message"] = "ab", ["REPEAT"] = 3 }, new ExecutionContextData(), CancellationToken.None);
            var defaulted = await executor.ExecuteAsync(new JObject { ["message"] = "ab" }, new ExecutionContextData(), CancellationToken.None);

            Assert.True(repeated.Success);
            Assert.Equal("ababab", (string?)repeated.Data["result"]);
            Assert.Equal("ab", (string?)defaulted.Data["result"]);
        }

        [Fact]
        public async Task Execute_ReportsBindingFailures()
        {
            var executor = Executor("text.echo@v1");

            var missing = await executor.ExecuteAsync(new JObject(), new ExecutionContextData(), CancellationToken.None);
            var wrongType = await executor.ExecuteAsync(new JObject { ["message"] = "x", ["repeat"] = "many" }, new ExecutionContextData(), CancellationToken.None);

            Assert.False(missing.Success);
            Assert.Equal("UCCP_400_PARAMETER_BINDING_FAILED", missing.ErrorCode);
            Assert.Contains("message", missing.ErrorMessage);
            Assert.Equal("UCCP_400_PARAMETER_BINDING_FAILED", wrongType.ErrorCode);
        }

        [Fact]
        public async Task Execute_AwaitsTaskOfTAndSerializesResult()
        {
            var result = await Executor("text.measure@v1").ExecuteAsync(new JObject { ["value"] = "hello" }, new ExecutionContextData(), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Equal(5, (int)result.Data["Length"]!);
        }

        [Fact]
        public async Task Execute_InjectsContextRawPayloadAndVoidResult()
        {
            var service = CapabilityScanner.Scan(new SampleTextService());
            var context = new ExecutionContextData { UserId = "user_42" };

            var who = await service.Single(c => c.Descriptor.Id == "text.whoami@v1").Executor.ExecuteAsync(new JObject(), context, CancellationToken.None);
            var raw = await service.Single(c => c.Descriptor.Id == "text.raw@v1").Executor.ExecuteAsync(new JObject { ["a"] = 1, ["b"] = 2 }, context, CancellationToken.None);
            var publish = await service.Single(c => c.Descriptor.Id == "text.publish@v1").Executor.ExecuteAsync(new JObject(), context, CancellationToken.None);

            Assert.Equal("user_42", who.Summary);
            Assert.Equal(2, (int)raw.Data["keys"]!);
            Assert.True(publish.Success);
            Assert.Empty(publish.Data);
        }

        [Fact]
        public async Task Execute_PropagatesCancellationToken()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                Executor("text.wait@v1").ExecuteAsync(new JObject(), new ExecutionContextData(), cts.Token));
        }

        [Fact]
        public void ScanType_InstanceMethodsWithoutInstance_Throws()
        {
            Assert.Throws<InvalidOperationException>(() => CapabilityScanner.ScanType(typeof(SampleTextService)));
        }

        [Fact]
        public async Task RegisterService_ExposesMethodsThroughRuntime()
        {
            var fixture = new RuntimeFixture();
            fixture.Registry.RegisterService(new SampleTextService());

            var response = await fixture.Runtime.ExecuteAsync(
                new UccpRequestEnvelope { CapabilityId = "text.echo@v1", Payload = new JObject { ["message"] = "hi", ["repeat"] = 2 } },
                TestPrincipals.Create("user_1"));
            var invalid = await fixture.Runtime.ExecuteAsync(
                new UccpRequestEnvelope { CapabilityId = "text.echo@v1", Payload = new JObject { ["message"] = "hi", ["unexpected"] = 1 } },
                TestPrincipals.Create("user_1"));

            Assert.Equal(ExecutionStatus.Success, response.Status);
            Assert.Equal("hihi", (string?)response.Data["result"]);
            Assert.Equal("UCCP_400_VALIDATION_ERROR", invalid.Error.Code);
        }
    }
}
