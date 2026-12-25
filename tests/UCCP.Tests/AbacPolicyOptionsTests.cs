using System.Security.Claims;
using Newtonsoft.Json.Linq;
using UCCP.Core.Contracts.Descriptors;
using UCCP.Core.Contracts.Envelopes;
using UCCP.Core.Contracts.Security;
using UCCP.Runtime.Security;

namespace UCCP.Tests
{
    public class AbacPolicyOptionsTests
    {
        private static CapabilityDescriptor Capability(string id = "documents.record.read@v1", Action<SecurityMetadata>? security = null)
        {
            var descriptor = new CapabilityDescriptor { Id = id, Domain = id.Split('.')[0] };
            security?.Invoke(descriptor.Security);
            return descriptor;
        }

        private static UccpRequestEnvelope Request(string capabilityId, JObject? payload = null)
        {
            return new UccpRequestEnvelope { CapabilityId = capabilityId, Payload = payload ?? new JObject() };
        }

        [Fact]
        public async Task Masking_AppliesUnlessCallerHoldsExemptRole()
        {
            var options = new AbacPolicyOptions
            {
                MaskingRules = { new FieldMaskingRule { Fields = { "secretNote" }, ExemptRoles = { "Auditor" } } }
            };
            var engine = new AbacPolicyEngine(options);
            var capability = Capability();

            var regular = await engine.EvaluateAsync(TestPrincipals.Create("user_1"), capability, Request(capability.Id));
            var auditor = await engine.EvaluateAsync(TestPrincipals.Create("user_2", "tenant_a", "Auditor"), capability, Request(capability.Id));

            Assert.True(regular.IsAllowed);
            Assert.Contains("secretNote", regular.MaskedFields);
            Assert.True(auditor.IsAllowed);
            Assert.Empty(auditor.MaskedFields);
        }

        [Fact]
        public async Task Masking_ExemptPermissionClaimDisablesMask()
        {
            var options = new AbacPolicyOptions
            {
                MaskingRules = { new FieldMaskingRule { Fields = { "score" }, ExemptPermissions = { "records.view_score" } } }
            };
            var engine = new AbacPolicyEngine(options);
            var capability = Capability();
            var privileged = TestPrincipals.WithClaims("user_1", "tenant_a", new[] { new Claim("permission", "records.view_score") });

            var decision = await engine.EvaluateAsync(privileged, capability, Request(capability.Id));

            Assert.Empty(decision.MaskedFields);
        }

        [Fact]
        public async Task Masking_AnonymousCallersMaskedByDefault_AndRulesScopedByCapability()
        {
            var options = new AbacPolicyOptions
            {
                MaskingRules = { new FieldMaskingRule { Fields = { "token" }, CapabilityIds = { "documents.record.read@v1" } } }
            };
            var engine = new AbacPolicyEngine(options);

            var scoped = await engine.EvaluateAsync(null!, Capability(), Request("documents.record.read@v1"));
            var other = await engine.EvaluateAsync(null!, Capability("documents.record.list@v1"), Request("documents.record.list@v1"));

            Assert.Contains("token", scoped.MaskedFields);
            Assert.Empty(other.MaskedFields);
        }

        [Fact]
        public async Task Threshold_RequireApproval_SuspendsAboveFixedLimitWithApproverRole()
        {
            var options = new AbacPolicyOptions
            {
                ThresholdRules =
                {
                    new ApprovalThresholdRule
                    {
                        PayloadField = "quantity",
                        FixedLimit = 100m,
                        Action = ThresholdAction.RequireApproval,
                        ApproverRole = "Supervisor"
                    }
                }
            };
            var engine = new AbacPolicyEngine(options);
            var capability = Capability("jobs.batch.submit@v1");
            var principal = TestPrincipals.Create("user_1");

            var above = await engine.EvaluateAsync(principal, capability, Request(capability.Id, new JObject { ["quantity"] = 500 }));
            var below = await engine.EvaluateAsync(principal, capability, Request(capability.Id, new JObject { ["quantity"] = 50 }));

            Assert.False(above.IsAllowed);
            Assert.True(above.RequiresHumanApproval);
            Assert.Equal("Supervisor", above.RequiredApproverRole);
            Assert.True(below.IsAllowed);
        }

        [Fact]
        public async Task Threshold_RequireApproval_SatisfiedByVerifiedApprovalItem()
        {
            var options = new AbacPolicyOptions
            {
                ThresholdRules = { new ApprovalThresholdRule { PayloadField = "quantity", FixedLimit = 10m, Action = ThresholdAction.RequireApproval } }
            };
            var engine = new AbacPolicyEngine(options);
            var capability = Capability("jobs.batch.submit@v1");
            var request = Request(capability.Id, new JObject { ["quantity"] = 99 });
            request.Items[UccpRequestItemKeys.ApprovalVerified] = new object();

            var decision = await engine.EvaluateAsync(TestPrincipals.Create("user_1"), capability, request);

            Assert.True(decision.IsAllowed);
        }

        [Fact]
        public async Task Threshold_DenyUsesClaimLimitAndRemediationCode()
        {
            var options = new AbacPolicyOptions
            {
                ThresholdRules =
                {
                    new ApprovalThresholdRule
                    {
                        PayloadField = "units",
                        LimitClaimType = "units_limit",
                        Action = ThresholdAction.Deny,
                        RemediationCode = "UCCP_403_UNITS_LIMIT"
                    }
                }
            };
            var engine = new AbacPolicyEngine(options);
            var capability = Capability("jobs.batch.submit@v1");
            var principal = TestPrincipals.WithClaims("user_1", "tenant_a", new[] { new Claim("units_limit", "20") });

            var denied = await engine.EvaluateAsync(principal, capability, Request(capability.Id, new JObject { ["units"] = 21 }));
            var allowed = await engine.EvaluateAsync(principal, capability, Request(capability.Id, new JObject { ["units"] = "20" }));

            Assert.False(denied.IsAllowed);
            Assert.False(denied.RequiresHumanApproval);
            Assert.Equal("UCCP_403_UNITS_LIMIT", denied.RemediationCode);
            Assert.True(allowed.IsAllowed);
        }

        [Fact]
        public async Task Threshold_NonNumericValue_IsDenied()
        {
            var options = new AbacPolicyOptions
            {
                ThresholdRules = { new ApprovalThresholdRule { PayloadField = "units", FixedLimit = 1m } }
            };
            var engine = new AbacPolicyEngine(options);
            var capability = Capability();

            var decision = await engine.EvaluateAsync(TestPrincipals.Create("user_1"), capability, Request(capability.Id, new JObject { ["units"] = "many" }));

            Assert.False(decision.IsAllowed);
            Assert.Equal("UCCP_400_INVALID_THRESHOLD_VALUE", decision.RemediationCode);
        }

        [Fact]
        public async Task StrictPreset_EnforcesPermissions_AndRejectsUnverifiedApprovalTokens()
        {
            var engine = new AbacPolicyEngine(AbacPolicyOptions.CreateStrict());
            var protectedCapability = Capability("documents.record.delete@v1", s => s.RequiredPermissions = new List<string> { "records.delete" });
            var gatedCapability = Capability("documents.record.publish@v1", s => s.HumanApprovalRequired = true);
            var principal = TestPrincipals.Create("user_1");

            var permissionDecision = await engine.EvaluateAsync(principal, protectedCapability, Request(protectedCapability.Id));
            var gatedDecision = await engine.EvaluateAsync(
                principal,
                gatedCapability,
                Request(gatedCapability.Id, new JObject { ["approvalToken"] = "free-form-token" }));

            Assert.Equal("UCCP_403_PERMISSION_DENIED", permissionDecision.RemediationCode);
            Assert.True(gatedDecision.RequiresHumanApproval);
        }

        [Fact]
        public async Task RuleProvider_ReplacesInlineRules()
        {
            var options = new AbacPolicyOptions
            {
                MaskingRules = { new FieldMaskingRule { Fields = { "inlineField" } } },
                RuleProvider = new StaticPolicyRuleProvider(
                    new[] { new FieldMaskingRule { Fields = { "providerField" } } },
                    Array.Empty<ApprovalThresholdRule>())
            };
            var engine = new AbacPolicyEngine(options);
            var capability = Capability();

            var decision = await engine.EvaluateAsync(TestPrincipals.Create("user_1"), capability, Request(capability.Id));

            Assert.Contains("providerField", decision.MaskedFields);
            Assert.DoesNotContain("inlineField", decision.MaskedFields);
        }
    }
}
