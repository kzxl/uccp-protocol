using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UCCP.Core.Contracts.Descriptors;
using UCCP.Core.Contracts.Envelopes;
using UCCP.Core.Contracts.Security;
using UCCP.Runtime.Approval;

namespace UCCP.Runtime.Security
{
    /// <summary>
    /// Attribute-based access control engine driven by declarative <see cref="AbacPolicyOptions"/>.
    /// Evaluation order: authentication, roles, permissions, human approval gate, thresholds, field masking.
    /// </summary>
    public class AbacPolicyEngine : IPolicyEngine
    {
        private readonly AbacPolicyOptions _options;
        private readonly IPolicyRuleProvider _ruleProvider;

        /// <summary>v1.0-compatible constructor using <see cref="AbacPolicyOptions.CreateDefaultEnterprisePreset"/>.</summary>
        public AbacPolicyEngine()
            : this(AbacPolicyOptions.CreateDefaultEnterprisePreset())
        {
        }

        public AbacPolicyEngine(AbacPolicyOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _ruleProvider = options.RuleProvider ?? new StaticPolicyRuleProvider(options.MaskingRules, options.ThresholdRules);
        }

        public AbacPolicyOptions Options
        {
            get { return _options; }
        }

        public async Task<PolicyDecision> EvaluateAsync(
            ClaimsPrincipal principal,
            CapabilityDescriptor capability,
            UccpRequestEnvelope request)
        {
            if (capability == null) throw new ArgumentNullException(nameof(capability));

            var security = capability.Security ?? new SecurityMetadata();
            var requiredRoles = security.RequiredRoles ?? new List<string>();
            var requiredPermissions = security.RequiredPermissions ?? new List<string>();
            bool isAuthenticated = principal != null && principal.Identity != null && principal.Identity.IsAuthenticated;

            // 1. Authentication for protected capabilities
            if (_options.RequireAuthenticationForProtectedCapabilities
                && (requiredRoles.Count > 0 || requiredPermissions.Count > 0)
                && !isAuthenticated)
            {
                return PolicyDecision.Deny(
                    "Authentication required: Request missing valid credentials.",
                    "UCCP_401_UNAUTHENTICATED");
            }

            // 2. Role-based check (any-of)
            if (_options.EnforceRequiredRoles && requiredRoles.Count > 0 && principal != null)
            {
                if (!requiredRoles.Any(principal.IsInRole))
                {
                    return PolicyDecision.Deny(
                        $"Insufficient privileges: Required one of roles [{string.Join(", ", requiredRoles)}].",
                        "UCCP_403_ROLE_DENIED");
                }
            }

            // 3. Permission check (all-of)
            if (_options.EnforceRequiredPermissions && requiredPermissions.Count > 0 && principal != null)
            {
                var missing = requiredPermissions
                    .Where(p => !principal.HasClaim(_options.PermissionClaimType, p))
                    .ToList();

                if (missing.Count > 0)
                {
                    return PolicyDecision.Deny(
                        $"Insufficient privileges: Missing permissions [{string.Join(", ", missing)}].",
                        "UCCP_403_PERMISSION_DENIED");
                }
            }

            bool approvalSatisfied = IsApprovalSatisfied(request);
            string approverRole = !string.IsNullOrEmpty(security.ApproverRole) ? security.ApproverRole : _options.DefaultApproverRole;

            // 4. Human approval gate
            if (security.HumanApprovalRequired && !approvalSatisfied)
            {
                return PolicyDecision.SuspendForApproval(
                    $"Capability '{capability.Id}' requires explicit human confirmation.",
                    approverRole);
            }

            // 5. Threshold rules
            var thresholdRules = await _ruleProvider.GetThresholdRulesAsync(capability, CancellationToken.None).ConfigureAwait(false)
                ?? new List<ApprovalThresholdRule>();

            foreach (var rule in thresholdRules)
            {
                if (rule == null || string.IsNullOrEmpty(rule.PayloadField) || !rule.AppliesTo(capability)) continue;

                var decision = EvaluateThreshold(rule, principal, request, approvalSatisfied, approverRole);
                if (decision != null) return decision;
            }

            // 6. Field-level masking
            var maskingRules = await _ruleProvider.GetMaskingRulesAsync(capability, CancellationToken.None).ConfigureAwait(false)
                ?? new List<FieldMaskingRule>();

            var maskedFields = new List<string>();
            foreach (var rule in maskingRules)
            {
                if (rule == null || rule.Fields == null || !rule.AppliesTo(capability)) continue;
                if (IsExemptFromMasking(rule, principal)) continue;

                foreach (var field in rule.Fields)
                {
                    if (!string.IsNullOrEmpty(field) && !maskedFields.Contains(field, StringComparer.OrdinalIgnoreCase))
                    {
                        maskedFields.Add(field);
                    }
                }
            }

            return PolicyDecision.Allow(maskedFields);
        }

        private bool IsApprovalSatisfied(UccpRequestEnvelope request)
        {
            if (request == null) return false;

            object verified;
            if (request.Items != null
                && request.Items.TryGetValue(UccpRequestItemKeys.ApprovalVerified, out verified)
                && verified != null)
            {
                return true;
            }

            if (!_options.AcceptUnverifiedApprovalTokens) return false;

            var token = request.Payload?[UccpPayloadKeys.ApprovalToken];
            if (token == null || token.Type != JTokenType.String) return false;

            var value = token.ToString();
            return !string.IsNullOrWhiteSpace(value) && !ApprovalManager.IsTicketToken(value);
        }

        private static PolicyDecision EvaluateThreshold(
            ApprovalThresholdRule rule,
            ClaimsPrincipal principal,
            UccpRequestEnvelope request,
            bool approvalSatisfied,
            string fallbackApproverRole)
        {
            var token = request?.Payload?.GetValue(rule.PayloadField, StringComparison.OrdinalIgnoreCase);
            if (token == null || token.Type == JTokenType.Null) return null;

            decimal? limit = null;
            if (!string.IsNullOrEmpty(rule.LimitClaimType) && principal != null)
            {
                decimal claimLimit;
                var claimValue = principal.FindFirst(rule.LimitClaimType)?.Value;
                if (decimal.TryParse(claimValue, NumberStyles.Number, CultureInfo.InvariantCulture, out claimLimit))
                {
                    limit = claimLimit;
                }
            }

            if (!limit.HasValue) limit = rule.FixedLimit;
            if (!limit.HasValue) return null;

            decimal amount;
            if (!TryReadDecimal(token, out amount))
            {
                return PolicyDecision.Deny(
                    $"Threshold field '{rule.PayloadField}' must be numeric.",
                    "UCCP_400_INVALID_THRESHOLD_VALUE");
            }

            if (amount <= limit.Value) return null;

            if (rule.Action == ThresholdAction.RequireApproval)
            {
                if (approvalSatisfied) return null;

                return PolicyDecision.SuspendForApproval(
                    $"Value of '{rule.PayloadField}' ({amount.ToString(CultureInfo.InvariantCulture)}) exceeds the auto-approval threshold ({limit.Value.ToString(CultureInfo.InvariantCulture)}).",
                    !string.IsNullOrEmpty(rule.ApproverRole) ? rule.ApproverRole : fallbackApproverRole);
            }

            return PolicyDecision.Deny(
                $"Approval limit exceeded: Operation amount (${amount.ToString(CultureInfo.InvariantCulture)}) exceeds user authorized threshold (${limit.Value.ToString(CultureInfo.InvariantCulture)}).",
                rule.RemediationCode ?? "UCCP_403_LIMIT_EXCEEDED");
        }

        private static bool TryReadDecimal(JToken token, out decimal value)
        {
            value = 0m;
            try
            {
                switch (token.Type)
                {
                    case JTokenType.Integer:
                    case JTokenType.Float:
                        value = token.Value<decimal>();
                        return true;
                    case JTokenType.String:
                        return decimal.TryParse(token.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out value);
                    default:
                        return false;
                }
            }
            catch (OverflowException)
            {
                return false;
            }
        }

        private static bool IsExemptFromMasking(FieldMaskingRule rule, ClaimsPrincipal principal)
        {
            if (principal == null) return !rule.MaskAnonymousCallers;

            var claimType = string.IsNullOrEmpty(rule.PermissionClaimType) ? "permission" : rule.PermissionClaimType;
            if (rule.ExemptPermissions != null && rule.ExemptPermissions.Any(p => principal.HasClaim(claimType, p)))
            {
                return true;
            }

            if (rule.ExemptRoles != null && rule.ExemptRoles.Any(principal.IsInRole))
            {
                return true;
            }

            return false;
        }
    }
}
