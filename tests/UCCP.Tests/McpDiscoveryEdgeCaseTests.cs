using System.Security.Claims;
using Newtonsoft.Json.Linq;
using UCCP.Adapters.Mcp;
using UCCP.Runtime;
using UCCP.Runtime.Approval;

namespace UCCP.Tests
{
    public class McpDiscoveryEdgeCaseTests
    {
        private readonly RuntimeFixture _fixture;
        private readonly McpServerDispatcher _dispatcher;

        public McpDiscoveryEdgeCaseTests()
        {
            _fixture = new RuntimeFixture(new UccpRuntimeOptions { ApprovalManager = new ApprovalManager() });
            _fixture.Register("documents.record.search@v1", configure: d => d.Tags = new List<string> { "search", "records" });
            _fixture.Register("documents.record.archive@v1", configure: d => d.Tags = new List<string> { "archive", "records" });
            _fixture.Register("documents.record.publish@v1", configure: d =>
            {
                d.Tags = new List<string> { "publish" };
                d.Security.HumanApprovalRequired = true;
            });
            _fixture.Register("admin.settings.read@v1", configure: d =>
            {
                d.Tags = new List<string> { "settings" };
                d.Security.RequiredRoles = new List<string> { "Administrator" };
            });
            _dispatcher = new McpServerDispatcher(_fixture.Runtime, _fixture.Registry);
        }

        private Task<McpResponse> CallAsync(string tool, object? arguments, ClaimsPrincipal? principal = null)
        {
            var parameters = new JObject { ["name"] = tool };
            if (arguments != null) parameters["arguments"] = JObject.FromObject(arguments);
            return _dispatcher.DispatchAsync(new McpRequest { Id = 1, Method = "tools/call", Params = parameters }, principal);
        }

        private static CallToolResult AsCallResult(McpResponse response)
        {
            Assert.Null(response.Error);
            return Assert.IsType<CallToolResult>(response.Result);
        }

        [Fact]
        public async Task Dispatch_NullRequestAndUnknownMethod_ReturnJsonRpcErrors()
        {
            var nullResponse = await _dispatcher.DispatchAsync(null!);
            var unknown = await _dispatcher.DispatchAsync(new McpRequest { Id = 7, Method = "resources/list" });

            Assert.Equal(-32600, nullResponse.Error!.Code);
            Assert.Equal(-32601, unknown.Error!.Code);
            Assert.Equal(7, unknown.Id);
        }

        [Fact]
        public async Task ToolsList_ExposesExactlyThreeDiscoveryMetaTools()
        {
            var response = await _dispatcher.DispatchAsync(new McpRequest { Id = 2, Method = "tools/list" });

            var tools = (JArray)JObject.FromObject(response.Result!)["tools"]!;
            var names = tools.Select(t => (string?)t["name"]).ToList();

            Assert.Equal(new[] { "uccp_list_domains", "uccp_search_capabilities", "uccp_get_capability_schema" }, names);
        }

        [Fact]
        public async Task ToolsCall_MissingParamsOrToolName_ReturnsToolError()
        {
            var noParams = await _dispatcher.DispatchAsync(new McpRequest { Id = 3, Method = "tools/call" });
            var noName = await _dispatcher.DispatchAsync(new McpRequest { Id = 4, Method = "tools/call", Params = new JObject() });

            Assert.True(AsCallResult(noParams).IsError);
            Assert.True(AsCallResult(noName).IsError);
        }

        [Fact]
        public async Task Stage1_ListDomains_FiltersByCallerRoles()
        {
            var regular = AsCallResult(await CallAsync("uccp_list_domains", null, TestPrincipals.Create("user_1")));
            var admin = AsCallResult(await CallAsync("uccp_list_domains", null, TestPrincipals.Create("admin_1", "tenant_a", "Administrator")));

            var regularDomains = JArray.Parse(regular.Content[0].Text).Select(d => (string?)d["Domain"]).ToList();
            var adminDomains = JArray.Parse(admin.Content[0].Text).Select(d => (string?)d["Domain"]).ToList();

            Assert.DoesNotContain("admin", regularDomains);
            Assert.Contains("admin", adminDomains);
        }

        [Fact]
        public async Task Stage2_Search_WildcardDomainHonorsMaxResults()
        {
            var limited = AsCallResult(await CallAsync("uccp_search_capabilities", new { domain = "*", query = "records", maxResults = 1 }));
            var unlimited = AsCallResult(await CallAsync("uccp_search_capabilities", new { domain = "*", query = "records" }));
            var noMatch = AsCallResult(await CallAsync("uccp_search_capabilities", new { domain = "documents", query = "zzzz-nothing" }));

            Assert.Single(JArray.Parse(limited.Content[0].Text));
            Assert.Equal(2, JArray.Parse(unlimited.Content[0].Text).Count);
            Assert.Empty(JArray.Parse(noMatch.Content[0].Text));
        }

        [Fact]
        public async Task Stage3_Schema_MissingOrUnknownCapability_ReturnsToolError()
        {
            var missingId = AsCallResult(await CallAsync("uccp_get_capability_schema", new { }));
            var unknown = AsCallResult(await CallAsync("uccp_get_capability_schema", new { capabilityId = "documents.unknown@v9" }));

            Assert.True(missingId.IsError);
            Assert.Contains("capabilityId", missingId.Content[0].Text);
            Assert.True(unknown.IsError);
            Assert.Contains("not found", unknown.Content[0].Text);
        }

        [Fact]
        public async Task Stage3_Schema_HiddenFromCallersWithoutRequiredRole()
        {
            var hidden = AsCallResult(await CallAsync("uccp_get_capability_schema", new { capabilityId = "admin.settings.read@v1" }, TestPrincipals.Create("user_1")));
            var visible = AsCallResult(await CallAsync(
                "uccp_get_capability_schema",
                new { capabilityId = "admin.settings.read@v1" },
                TestPrincipals.Create("admin_1", "tenant_a", "Administrator")));

            Assert.True(hidden.IsError);
            Assert.False(visible.IsError);
            Assert.Contains("admin.settings.read@v1", visible.Content[0].Text);
        }

        [Fact]
        public async Task ConcreteCall_PendingApprovalIncludesTicket_AndUnknownCapabilityFails()
        {
            var pending = AsCallResult(await CallAsync("documents.record.publish@v1", new { recordId = "R-1" }, TestPrincipals.Create("user_1")));
            var unknown = AsCallResult(await CallAsync("documents.unknown@v9", new { }, TestPrincipals.Create("user_1")));

            Assert.False(pending.IsError);
            Assert.Contains("appr_ticket:", pending.Content[0].Text);
            Assert.Single(await _fixture.Runtime.ApprovalManager.ListPendingAsync("tenant_a"));
            Assert.True(unknown.IsError);
            Assert.Contains("UCCP_404_CAPABILITY_NOT_FOUND", unknown.Content[0].Text);
        }
    }
}
