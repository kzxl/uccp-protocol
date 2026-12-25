using System.Security.Claims;
using Newtonsoft.Json.Linq;
using UCCP.Adapters.Mcp;
using UCCP.Core.Contracts.Envelopes;
using UCCP.Core.Contracts.Execution;
using UCCP.Runtime;
using UCCP.Runtime.Context;
using UCCP.Runtime.Registry;
using UCCP.Runtime.Security;

namespace UCCP.Tests
{
    public class V21McpResourcesTests
    {
        private readonly InMemoryCapabilityRegistry _registry = new InMemoryCapabilityRegistry();
        private readonly InMemoryContextEngine _engine;
        private readonly DefaultUccpRuntime _runtime;
        private readonly McpServerDispatcher _dispatcher;

        public V21McpResourcesTests()
        {
            _engine = InMemoryContextEngine.Create(new ContextEngineOptions
            {
                KeyRing = new RotatingKeyRing(new ContextHandleKey("k1", "mcp-resource-signing-secret")),
                CleanupInterval = TimeSpan.Zero
            });
            _runtime = new DefaultUccpRuntime(_registry, _engine, new AbacPolicyEngine(AbacPolicyOptions.CreateStrict()), null, new UccpRuntimeOptions());
            _registry.Register(
                new UCCP.Core.Contracts.Descriptors.CapabilityDescriptor { Id = "records.list@v1", Domain = "records" },
                new DelegateExecutor((p, c) => new ExecutionResult
                {
                    Success = true,
                    Summary = "listed",
                    RawContextPayload = new List<JObject> { new JObject { ["id"] = 1 }, new JObject { ["id"] = 2 } }
                }));
            _dispatcher = new McpServerDispatcher(_runtime, _registry, new McpServerOptions { ContextEngine = _engine });
        }

        private async Task<string> ProduceHandleAsync(ClaimsPrincipal principal)
        {
            var response = await _runtime.ExecuteAsync(new UccpRequestEnvelope { CapabilityId = "records.list@v1", Payload = new JObject() }, principal);
            Assert.Equal(ExecutionStatus.Success, response.Status);
            return response.ContextHandle;
        }

        private Task<McpResponse> ReadAsync(string uri, ClaimsPrincipal? principal)
        {
            return _dispatcher.DispatchAsync(new McpRequest { Id = 9, Method = "resources/read", Params = new JObject { ["uri"] = uri } }, principal);
        }

        private static string Uri(string handle)
        {
            return McpServerDispatcher.ContextResourcePrefix + System.Uri.EscapeDataString(handle);
        }

        [Fact]
        public async Task Initialize_NegotiatesProtocol_AndAdvertisesCapabilities()
        {
            var supported = await _dispatcher.DispatchAsync(new McpRequest { Id = 1, Method = "initialize", Params = new JObject { ["protocolVersion"] = "2025-03-26" } });
            var unknown = await _dispatcher.DispatchAsync(new McpRequest { Id = 2, Method = "initialize", Params = new JObject { ["protocolVersion"] = "1999-01-01" } });
            var plain = new McpServerDispatcher(_runtime, _registry);
            var withoutResources = await plain.DispatchAsync(new McpRequest { Id = 3, Method = "initialize" });

            var supportedResult = JObject.FromObject(supported.Result!);
            Assert.Equal("2025-03-26", (string?)supportedResult["protocolVersion"]);
            Assert.NotNull(supportedResult["capabilities"]!["tools"]);
            Assert.NotNull(supportedResult["capabilities"]!["resources"]);
            Assert.Equal("uccp", (string?)supportedResult["serverInfo"]!["name"]);
            Assert.Equal(McpServerOptions.DefaultProtocolVersion, (string?)JObject.FromObject(unknown.Result!)["protocolVersion"]);
            Assert.Null(JObject.FromObject(withoutResources.Result!)["capabilities"]!["resources"]);
        }

        [Fact]
        public async Task Resources_AreDisabledWithoutContextEngine_PreservingV20Behavior()
        {
            var plain = new McpServerDispatcher(_runtime, _registry);

            foreach (var method in new[] { "resources/list", "resources/read", "resources/templates/list" })
            {
                var response = await plain.DispatchAsync(new McpRequest { Id = 1, Method = method }, TestPrincipals.Create("user_1"));
                Assert.Equal(-32601, response.Error!.Code);
            }
        }

        [Fact]
        public async Task ResourcesList_ReturnsMetadataOnly_AndTemplatesDescribeContextUri()
        {
            var list = await _dispatcher.DispatchAsync(new McpRequest { Id = 1, Method = "resources/list" }, TestPrincipals.Create("user_1"));
            var templates = await _dispatcher.DispatchAsync(new McpRequest { Id = 2, Method = "resources/templates/list" }, TestPrincipals.Create("user_1"));

            Assert.Empty((JArray)JObject.FromObject(list.Result!)["resources"]!);
            var template = JObject.FromObject(templates.Result!)["resourceTemplates"]![0]!;
            Assert.Equal("uccp://context/{handle}", (string?)template["uriTemplate"]);
            Assert.Null(template["text"]);
        }

        [Fact]
        public async Task ResourcesRead_OwnerWithinTenant_ReceivesContent()
        {
            var owner = TestPrincipals.Create("user_1");
            var handle = await ProduceHandleAsync(owner);

            var response = await ReadAsync(Uri(handle), owner);

            Assert.Null(response.Error);
            var content = JObject.FromObject(response.Result!)["contents"]![0]!;
            Assert.Equal(Uri(handle), (string?)content["uri"]);
            Assert.Equal("application/json", (string?)content["mimeType"]);
            Assert.Equal(2, JArray.Parse((string)content["text"]!).Count);
        }

        [Fact]
        public async Task ResourcesRead_OtherPrincipalSameTenant_IsNotFound()
        {
            var handle = await ProduceHandleAsync(TestPrincipals.Create("user_1"));

            var response = await ReadAsync(Uri(handle), TestPrincipals.Create("user_2"));

            Assert.Equal(McpServerDispatcher.ResourceNotFoundErrorCode, response.Error!.Code);
            Assert.Null(response.Result);
        }

        [Fact]
        public async Task ResourcesRead_OtherTenant_IsNotFound()
        {
            var handle = await ProduceHandleAsync(TestPrincipals.Create("user_1", "tenant_a"));

            var response = await ReadAsync(Uri(handle), TestPrincipals.Create("user_1", "tenant_b"));

            Assert.Equal(McpServerDispatcher.ResourceNotFoundErrorCode, response.Error!.Code);
        }

        [Fact]
        public async Task ResourcesRead_AnonymousOrUnauthenticated_IsRejected()
        {
            var handle = await ProduceHandleAsync(TestPrincipals.Create("user_1"));

            var anonymous = await ReadAsync(Uri(handle), null);
            var unauthenticated = await ReadAsync(Uri(handle), TestPrincipals.Anonymous());

            Assert.Equal(McpServerDispatcher.UnauthorizedErrorCode, anonymous.Error!.Code);
            Assert.Equal(McpServerDispatcher.UnauthorizedErrorCode, unauthenticated.Error!.Code);
        }

        [Fact]
        public async Task ResourcesRead_ExpiredHandle_IsNotFound()
        {
            var handle = await _engine.StoreOwnedContextAsync("tenant_a", "user_1", new JObject { ["v"] = 1 }, TimeSpan.FromSeconds(-1));

            var response = await ReadAsync(Uri(handle), TestPrincipals.Create("user_1"));

            Assert.Equal(McpServerDispatcher.ResourceNotFoundErrorCode, response.Error!.Code);
        }

        [Fact]
        public async Task ResourcesRead_ForgedOrMalformedHandles_AreIndistinguishableFromMissing()
        {
            var owner = TestPrincipals.Create("user_1");
            var handle = await ProduceHandleAsync(owner);
            var tampered = handle.Substring(0, handle.Length - 2) + (handle.EndsWith("AA", StringComparison.Ordinal) ? "BB" : "AA");

            var forged = await ReadAsync(Uri(tampered), owner);
            var malformed = await ReadAsync(Uri("not-a-handle"), owner);
            var empty = await ReadAsync(McpServerDispatcher.ContextResourcePrefix, owner);

            Assert.Equal(McpServerDispatcher.ResourceNotFoundErrorCode, forged.Error!.Code);
            Assert.Equal(McpServerDispatcher.ResourceNotFoundErrorCode, malformed.Error!.Code);
            Assert.Equal(McpServerDispatcher.ResourceNotFoundErrorCode, empty.Error!.Code);
            Assert.Equal(forged.Error.Message, malformed.Error.Message);
        }

        [Fact]
        public async Task ResourcesRead_InvalidUri_IsInvalidParams()
        {
            var response = await ReadAsync("https://example.invalid/x", TestPrincipals.Create("user_1"));
            var missing = await _dispatcher.DispatchAsync(new McpRequest { Id = 1, Method = "resources/read" }, TestPrincipals.Create("user_1"));

            Assert.Equal(-32602, response.Error!.Code);
            Assert.Equal(-32602, missing.Error!.Code);
        }

        [Fact]
        public async Task ResourcesRead_EnforcesMaximumSize()
        {
            var limited = new McpServerDispatcher(_runtime, _registry, new McpServerOptions { ContextEngine = _engine, MaxResourceChars = 5 });
            var owner = TestPrincipals.Create("user_1");
            var handle = await ProduceHandleAsync(owner);

            var response = await limited.DispatchAsync(new McpRequest { Id = 1, Method = "resources/read", Params = new JObject { ["uri"] = Uri(handle) } }, owner);

            Assert.Equal(-32603, response.Error!.Code);
        }

        [Fact]
        public async Task ToolsCall_ReturnsHandle_ThatResolvesThroughResourcesRead()
        {
            var owner = TestPrincipals.Create("user_1");
            var call = await _dispatcher.DispatchAsync(
                new McpRequest { Id = 1, Method = "tools/call", Params = new JObject { ["name"] = "records.list@v1", ["arguments"] = new JObject() } },
                owner);

            var text = Assert.IsType<CallToolResult>(call.Result).Content[0].Text;
            var start = text.IndexOf("[ContextHandle: ", StringComparison.Ordinal) + "[ContextHandle: ".Length;
            var handle = text.Substring(start, text.IndexOf(']', start) - start);

            var read = await ReadAsync(Uri(handle), owner);

            Assert.Null(read.Error);
        }
    }
}
