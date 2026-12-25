using System;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UCCP.Core.Contracts.Attributes;
using UCCP.Core.Contracts.Envelopes;
using UCCP.Runtime;
using UCCP.Runtime.Context;
using UCCP.Runtime.Registry;
using UCCP.Runtime.Security;

namespace UCCP.Sample;

internal sealed class MathCapabilities
{
    [UccpCapability("math.add", Domain = "math", Description = "Adds two numbers.")]
    public Task<JObject> AddAsync(int a, int b)
    {
        return Task.FromResult(new JObject { ["sum"] = a + b });
    }
}

internal static class Program
{
    private static async Task Main()
    {
        var registry = new InMemoryCapabilityRegistry();
        foreach (var cap in CapabilityScanner.Scan(new MathCapabilities()))
        {
            registry.Register(cap.Descriptor, cap.Executor);
        }

        var runtime = new DefaultUccpRuntime(
            registry,
            new InMemoryContextEngine(),
            new AbacPolicyEngine(new AbacPolicyOptions()));

        var response = await runtime.ExecuteAsync(new UccpRequestEnvelope
        {
            CapabilityId = "math.add",
            Payload = new JObject { ["a"] = 7, ["b"] = 35 }
        }).ConfigureAwait(false);

        Console.WriteLine($"Status={response.Status}, Data={response.Data}");
    }
}
