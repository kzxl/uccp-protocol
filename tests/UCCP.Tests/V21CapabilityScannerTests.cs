using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCCP.Core.Contracts.Attributes;
using UCCP.Core.Contracts.Context;
using UCCP.Core.Contracts.Envelopes;
using UCCP.Runtime.Registry;

namespace UCCP.Tests
{
    public enum ShippingSpeed
    {
        Standard,
        Express
    }

    public class PostalAddress
    {
        public string Street { get; set; } = string.Empty;

        [JsonProperty("postal_code", Required = Required.Always)]
        public string PostalCode { get; set; } = string.Empty;

        [JsonIgnore]
        public string InternalNote { get; set; } = string.Empty;
    }

    public class ContactCard
    {
        public string Name { get; set; } = string.Empty;
        public PostalAddress Address { get; set; } = new PostalAddress();
        public List<PostalAddress> PreviousAddresses { get; set; } = new List<PostalAddress>();
        public int[] Scores { get; set; } = Array.Empty<int>();
        public Dictionary<string, string> Labels { get; set; } = new Dictionary<string, string>();
    }

    public class TreeNode
    {
        public string Label { get; set; } = string.Empty;
        public TreeNode? Parent { get; set; }
        public List<TreeNode> Children { get; set; } = new List<TreeNode>();
    }

    public class DeepLevel
    {
        public DeepLevel2 Next { get; set; } = new DeepLevel2();
    }

    public class DeepLevel2
    {
        public DeepLevel3 Next { get; set; } = new DeepLevel3();
    }

    public class DeepLevel3
    {
        public DeepLevel4 Next { get; set; } = new DeepLevel4();
    }

    public class DeepLevel4
    {
        public DeepLevel5 Next { get; set; } = new DeepLevel5();
    }

    public class DeepLevel5
    {
        public DeepLevel6 Next { get; set; } = new DeepLevel6();
    }

    public class DeepLevel6
    {
        public DeepLevel7 Next { get; set; } = new DeepLevel7();
    }

    public class DeepLevel7
    {
        public DeepLevel8 Next { get; set; } = new DeepLevel8();
    }

    public class DeepLevel8
    {
        public DeepLevel9 Next { get; set; } = new DeepLevel9();
    }

    public class DeepLevel9
    {
        public string Value { get; set; } = string.Empty;
    }

    public class StructuredService
    {
        [UccpCapability("contacts.save@v1", Domain = "contacts")]
        public string Save(ContactCard card)
        {
            return card.Address.PostalCode;
        }

        [UccpCapability("tree.walk@v1", Domain = "tree")]
        public int Walk(TreeNode root)
        {
            return root.Children.Count;
        }

        [UccpCapability("deep.read@v1", Domain = "deep")]
        public string Deep(DeepLevel level)
        {
            return "ok";
        }

        [UccpCapability("orders.ship@v1", Domain = "orders")]
        public string Ship(string reference, ShippingSpeed speed = ShippingSpeed.Express, DateTime? notBefore = null, long priority = 5)
        {
            return $"{reference}:{speed}:{priority}:{notBefore.HasValue}";
        }

        [UccpCapability("faults.throw@v1", Domain = "faults")]
        public string Throw()
        {
            throw new InvalidOperationException("direct failure");
        }

        [UccpCapability("faults.async@v1", Domain = "faults")]
        public async Task ThrowAsync()
        {
            await Task.Yield();
            throw new FormatException("async failure");
        }

        [UccpCapability("static.sum@v1", Domain = "static")]
        public static int Sum(int a, int b)
        {
            return a + b;
        }
    }

    public class V21CapabilityScannerTests
    {
        private static JObject Schema(string capabilityId)
        {
            return CapabilityScanner.Scan(new StructuredService()).Single(c => c.Descriptor.Id == capabilityId).Descriptor.InputSchema;
        }

        private static UCCP.Core.Contracts.Execution.ICapabilityExecutor Executor(string capabilityId)
        {
            return CapabilityScanner.Scan(new StructuredService()).Single(c => c.Descriptor.Id == capabilityId).Executor;
        }

        [Fact]
        public void NestedDto_IsExpandedRecursively_HonoringJsonAttributes()
        {
            var card = (JObject)Schema("contacts.save@v1")["properties"]!["card"]!;

            Assert.Equal("object", (string?)card["type"]);
            var address = (JObject)card["properties"]!["Address"]!;
            Assert.Equal("object", (string?)address["type"]);
            Assert.Equal("string", (string?)address["properties"]!["postal_code"]!["type"]);
            Assert.Null(address["properties"]!["InternalNote"]);
            Assert.Equal(new[] { "postal_code" }, address["required"]!.Values<string>().ToArray());

            var previous = (JObject)card["properties"]!["PreviousAddresses"]!;
            Assert.Equal("array", (string?)previous["type"]);
            Assert.Equal("object", (string?)previous["items"]!["type"]);
            Assert.Equal("integer", (string?)card["properties"]!["Scores"]!["items"]!["type"]);
            Assert.Equal("object", (string?)card["properties"]!["Labels"]!["type"]);
        }

        [Fact]
        public void SelfReferencingDto_UsesRefWithDefinitions()
        {
            var schema = Schema("tree.walk@v1");
            var root = (JObject)schema["properties"]!["root"]!;

            Assert.Equal("#/definitions/TreeNode", (string?)root["properties"]!["Parent"]!["$ref"]);
            Assert.Equal("#/definitions/TreeNode", (string?)root["properties"]!["Children"]!["items"]!["$ref"]);
            var definition = (JObject)schema["definitions"]!["TreeNode"]!;
            Assert.Equal("object", (string?)definition["type"]);
            Assert.Equal("#/definitions/TreeNode", (string?)definition["properties"]!["Parent"]!["$ref"]);
        }

        [Fact]
        public void DeepDto_StopsAtMaxDepth()
        {
            var node = Schema("deep.read@v1")["properties"]!["level"]!;
            int depth = 0;
            while (node["properties"]?["Next"] != null)
            {
                node = node["properties"]!["Next"]!;
                depth++;
            }

            Assert.True(depth <= CapabilityScanner.MaxSchemaDepth);
            Assert.Equal("object", (string?)node["type"]);
            Assert.Null(node["properties"]);
        }

        [Fact]
        public async Task NestedSchema_StillValidatesThroughRuntime()
        {
            var fixture = new RuntimeFixture();
            fixture.Registry.RegisterService(new StructuredService());

            var ok = await fixture.Runtime.ExecuteAsync(
                new UccpRequestEnvelope
                {
                    CapabilityId = "contacts.save@v1",
                    Payload = new JObject { ["card"] = new JObject { ["Name"] = "n", ["Address"] = new JObject { ["postal_code"] = "70000" } } }
                },
                TestPrincipals.Create("user_1"));
            var invalid = await fixture.Runtime.ExecuteAsync(
                new UccpRequestEnvelope
                {
                    CapabilityId = "contacts.save@v1",
                    Payload = new JObject { ["card"] = new JObject { ["Address"] = new JObject { ["Street"] = "x" } } }
                },
                TestPrincipals.Create("user_1"));

            Assert.Equal(ExecutionStatus.Success, ok.Status);
            Assert.Equal("70000", (string?)ok.Data["result"]);
            Assert.Equal("UCCP_400_VALIDATION_ERROR", invalid.Error.Code);
        }

        [Fact]
        public async Task CompiledInvoker_AppliesOptionalDefaults_ForEnumNullableAndWideningTypes()
        {
            var result = await Executor("orders.ship@v1").ExecuteAsync(new JObject { ["reference"] = "R1" }, new ExecutionContextData(), CancellationToken.None);

            Assert.True(result.Success);
            Assert.Equal("R1:Express:5:False", (string?)result.Data["result"]);
        }

        [Fact]
        public async Task CompiledInvoker_PropagatesOriginalExceptions()
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Executor("faults.throw@v1").ExecuteAsync(new JObject(), new ExecutionContextData(), CancellationToken.None));
            await Assert.ThrowsAsync<FormatException>(() =>
                Executor("faults.async@v1").ExecuteAsync(new JObject(), new ExecutionContextData(), CancellationToken.None));
        }

        [Fact]
        public async Task CompiledInvoker_SupportsStaticMethods()
        {
            var scanned = CapabilityScanner.ScanType(typeof(StructuredService), new StructuredService());
            var sum = scanned.Single(c => c.Descriptor.Id == "static.sum@v1").Executor;

            var result = await sum.ExecuteAsync(new JObject { ["a"] = 2, ["b"] = 3 }, new ExecutionContextData(), CancellationToken.None);

            Assert.Equal(5, (int)result.Data["result"]!);
        }

        [Fact]
        public async Task CompiledInvoker_IsReusedAcrossManyCalls()
        {
            var executor = Executor("static.sum@v1");

            for (int i = 0; i < 1000; i++)
            {
                var result = await executor.ExecuteAsync(new JObject { ["a"] = i, ["b"] = 1 }, new ExecutionContextData(), CancellationToken.None);
                Assert.Equal(i + 1, (int)result.Data["result"]!);
            }
        }
    }
}
