using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UCCP.Core.Contracts.Descriptors;
using UCCP.Core.Contracts.Security;

namespace UCCP.Runtime.Security
{
    /// <summary>Declarative configuration for <see cref="AbacPolicyEngine"/>.</summary>
    public class AbacPolicyOptions
    {
        /// <summary>Deny anonymous callers on capabilities that declare roles or permissions.</summary>
        public bool RequireAuthenticationForProtectedCapabilities { get; set; } = true;

        /// <summary>Require callers to hold one of <see cref="SecurityMetadata.RequiredRoles"/>.</summary>
        public bool EnforceRequiredRoles { get; set; } = true;

        /// <summary>Require callers to hold all <see cref="SecurityMetadata.RequiredPermissions"/>.</summary>
        public bool EnforceRequiredPermissions { get; set; } = true;

        /// <summary>Claim type carrying permissions.</summary>
        public string PermissionClaimType { get; set; } = "permission";

        /// <summary>
        /// When true any non-empty <c>approvalToken</c> that is not an approval ticket identifier satisfies the
        /// human approval gate (v1.0 behavior). When false only tickets verified by the runtime are accepted.
        /// </summary>
        public bool AcceptUnverifiedApprovalTokens { get; set; }

        /// <summary>Approver role used when a capability does not declare <see cref="SecurityMetadata.ApproverRole"/>.</summary>
        public string DefaultApproverRole { get; set; }

        public List<FieldMaskingRule> MaskingRules { get; set; } = new List<FieldMaskingRule>();

        public List<ApprovalThresholdRule> ThresholdRules { get; set; } = new List<ApprovalThresholdRule>();

        /// <summary>Optional external rule source. When set it replaces <see cref="MaskingRules"/> and <see cref="ThresholdRules"/>.</summary>
        public IPolicyRuleProvider RuleProvider { get; set; }

        /// <summary>
        /// Preset reproducing the v1.0 default behavior of <see cref="AbacPolicyEngine"/>: confidential cost
        /// fields masked unless the caller holds <c>finance.view_unit_cost</c>, a <c>totalAmount</c> limit
        /// checked against the <c>approval_limit</c> claim, permissive approval tokens, and no permission
        /// enforcement. Prefer an explicit configuration for new deployments.
        /// </summary>
        public static AbacPolicyOptions CreateDefaultEnterprisePreset()
        {
            return new AbacPolicyOptions
            {
                EnforceRequiredPermissions = false,
                AcceptUnverifiedApprovalTokens = true,
                MaskingRules = new List<FieldMaskingRule>
                {
                    new FieldMaskingRule
                    {
                        Fields = new List<string> { "unitCost", "profitMargin", "totalCost" },
                        ExemptPermissions = new List<string> { "finance.view_unit_cost" },
                        MaskAnonymousCallers = false
                    }
                },
                ThresholdRules = new List<ApprovalThresholdRule>
                {
                    new ApprovalThresholdRule
                    {
                        PayloadField = "totalAmount",
                        LimitClaimType = "approval_limit",
                        Action = ThresholdAction.Deny,
                        RemediationCode = "UCCP_403_LIMIT_EXCEEDED"
                    }
                }
            };
        }

        /// <summary>Strict preset: no masking or threshold rules, permissions enforced, only verified approval tickets.</summary>
        public static AbacPolicyOptions CreateStrict()
        {
            return new AbacPolicyOptions();
        }
    }

    /// <summary><see cref="IPolicyRuleProvider"/> backed by in-memory rule lists.</summary>
    public class StaticPolicyRuleProvider : IPolicyRuleProvider
    {
        private readonly IReadOnlyList<FieldMaskingRule> _maskingRules;
        private readonly IReadOnlyList<ApprovalThresholdRule> _thresholdRules;

        public StaticPolicyRuleProvider(
            IEnumerable<FieldMaskingRule> maskingRules,
            IEnumerable<ApprovalThresholdRule> thresholdRules)
        {
            _maskingRules = (maskingRules ?? Enumerable.Empty<FieldMaskingRule>()).Where(r => r != null).ToList();
            _thresholdRules = (thresholdRules ?? Enumerable.Empty<ApprovalThresholdRule>()).Where(r => r != null).ToList();
        }

        public Task<IReadOnlyList<FieldMaskingRule>> GetMaskingRulesAsync(
            CapabilityDescriptor capability,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            IReadOnlyList<FieldMaskingRule> rules = _maskingRules.Where(r => r.AppliesTo(capability)).ToList();
            return Task.FromResult(rules);
        }

        public Task<IReadOnlyList<ApprovalThresholdRule>> GetThresholdRulesAsync(
            CapabilityDescriptor capability,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            IReadOnlyList<ApprovalThresholdRule> rules = _thresholdRules.Where(r => r.AppliesTo(capability)).ToList();
            return Task.FromResult(rules);
        }
    }
}
