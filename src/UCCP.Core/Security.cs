using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using UCCP.Core.Contracts.Descriptors;
using UCCP.Core.Contracts.Envelopes;

namespace UCCP.Core.Contracts.Security
{
    public class PolicyDecision
    {
        public bool IsAllowed { get; set; }
        public string DenialReason { get; set; }
        public string RemediationCode { get; set; }
        public bool RequiresHumanApproval { get; set; }
        public List<string> MaskedFields { get; set; } = new List<string>();

        /// <summary>Optional role an approver must hold to decide the resulting approval ticket.</summary>
        public string RequiredApproverRole { get; set; }

        public static PolicyDecision Allow(List<string> maskedFields = null)
        {
            return new PolicyDecision
            {
                IsAllowed = true,
                MaskedFields = maskedFields ?? new List<string>()
            };
        }

        public static PolicyDecision Deny(string reason, string remediationCode = null)
        {
            return new PolicyDecision
            {
                IsAllowed = false,
                DenialReason = reason,
                RemediationCode = remediationCode
            };
        }

        public static PolicyDecision SuspendForApproval(string reason)
        {
            return new PolicyDecision
            {
                IsAllowed = false,
                RequiresHumanApproval = true,
                DenialReason = reason
            };
        }

        public static PolicyDecision SuspendForApproval(string reason, string requiredApproverRole)
        {
            var decision = SuspendForApproval(reason);
            decision.RequiredApproverRole = requiredApproverRole;
            return decision;
        }
    }

    public interface IPolicyEngine
    {
        Task<PolicyDecision> EvaluateAsync(
            ClaimsPrincipal principal,
            CapabilityDescriptor capability,
            UccpRequestEnvelope request);
    }

    /// <summary>Base class for declarative policy rules scoped to capabilities or domains.</summary>
    public abstract class PolicyRuleBase
    {
        /// <summary>Capability identifiers the rule applies to. Empty means all capabilities.</summary>
        public List<string> CapabilityIds { get; set; } = new List<string>();

        /// <summary>Domains the rule applies to. Empty means all domains.</summary>
        public List<string> Domains { get; set; } = new List<string>();

        public bool AppliesTo(CapabilityDescriptor capability)
        {
            if (capability == null) return false;

            if (CapabilityIds != null && CapabilityIds.Count > 0 && !ContainsIgnoreCase(CapabilityIds, capability.Id))
            {
                return false;
            }

            if (Domains != null && Domains.Count > 0 && !ContainsIgnoreCase(Domains, capability.Domain))
            {
                return false;
            }

            return true;
        }

        private static bool ContainsIgnoreCase(List<string> values, string candidate)
        {
            if (candidate == null) return false;
            foreach (var value in values)
            {
                if (string.Equals(value, candidate, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
    }

    /// <summary>Masks response fields unless the caller holds an exempting permission or role.</summary>
    public class FieldMaskingRule : PolicyRuleBase
    {
        /// <summary>Response property names to mask (case-insensitive, matched at any depth).</summary>
        public List<string> Fields { get; set; } = new List<string>();

        /// <summary>Claim type carrying permissions. Defaults to <c>permission</c>.</summary>
        public string PermissionClaimType { get; set; } = "permission";

        /// <summary>Callers holding any of these permission values see unmasked data.</summary>
        public List<string> ExemptPermissions { get; set; } = new List<string>();

        /// <summary>Callers in any of these roles see unmasked data.</summary>
        public List<string> ExemptRoles { get; set; } = new List<string>();

        /// <summary>When true (default), anonymous callers are masked as well. The v1.0 preset sets this to false.</summary>
        public bool MaskAnonymousCallers { get; set; } = true;
    }

    public enum ThresholdAction
    {
        /// <summary>Deny the request when the threshold is exceeded.</summary>
        Deny,

        /// <summary>Suspend the request and raise an approval ticket when the threshold is exceeded.</summary>
        RequireApproval
    }

    /// <summary>Compares a numeric payload field against a per-caller (claim) or fixed limit.</summary>
    public class ApprovalThresholdRule : PolicyRuleBase
    {
        /// <summary>Top-level payload property holding the numeric value to compare.</summary>
        public string PayloadField { get; set; }

        /// <summary>Claim type carrying the caller limit. Takes precedence over <see cref="FixedLimit"/>.</summary>
        public string LimitClaimType { get; set; }

        /// <summary>Limit applied when the caller has no limit claim.</summary>
        public decimal? FixedLimit { get; set; }

        public ThresholdAction Action { get; set; } = ThresholdAction.Deny;

        /// <summary>Role an approver must hold when <see cref="Action"/> is <see cref="ThresholdAction.RequireApproval"/>.</summary>
        public string ApproverRole { get; set; }

        public string RemediationCode { get; set; } = "UCCP_403_LIMIT_EXCEEDED";
    }

    /// <summary>Supplies declarative policy rules. Implementations may load rules from configuration or storage.</summary>
    public interface IPolicyRuleProvider
    {
        Task<IReadOnlyList<FieldMaskingRule>> GetMaskingRulesAsync(
            CapabilityDescriptor capability,
            CancellationToken cancellationToken = default(CancellationToken));

        Task<IReadOnlyList<ApprovalThresholdRule>> GetThresholdRulesAsync(
            CapabilityDescriptor capability,
            CancellationToken cancellationToken = default(CancellationToken));
    }
}
