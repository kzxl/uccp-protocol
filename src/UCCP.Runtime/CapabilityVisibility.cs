using System;
using System.Collections.Generic;
using System.Security.Claims;
using UCCP.Core.Contracts.Descriptors;

namespace UCCP.Runtime.Security
{
    /// <summary>
    /// Single source of truth for capability discovery visibility. Used identically by the registry discovery
    /// filters (stage 1 and stage 2) and by MCP schema hydration (stage 3), so a capability hidden from one stage is
    /// hidden from every stage.
    /// </summary>
    /// <remarks>
    /// Semantics mirror <see cref="AbacPolicyEngine"/>:
    /// <list type="bullet">
    /// <item><description>No required roles and no required permissions: visible to every caller, including anonymous callers.</description></item>
    /// <item><description>Otherwise a null principal is never authorized.</description></item>
    /// <item><description>Required roles (when non-empty): the principal must hold at least one of them.</description></item>
    /// <item><description>Required permissions (when non-empty): the principal must hold all of them as claims of the configured
    /// permission claim type. Claim type matching is case-insensitive and claim value matching is ordinal, exactly as
    /// <see cref="ClaimsPrincipal.HasClaim(string, string)"/> evaluates them in the policy engine.</description></item>
    /// <item><description>Roles and permissions are combined with AND semantics.</description></item>
    /// <item><description>Null or blank entries can never be satisfied (fail closed).</description></item>
    /// </list>
    /// </remarks>
    public static class CapabilityVisibility
    {
        /// <summary>Default claim type carrying permissions, identical to <see cref="AbacPolicyOptions.PermissionClaimType"/>.</summary>
        public const string DefaultPermissionClaimType = "permission";

        /// <summary>Returns true when <paramref name="principal"/> may discover <paramref name="descriptor"/>.</summary>
        public static bool IsVisibleTo(
            CapabilityDescriptor descriptor,
            ClaimsPrincipal principal,
            string permissionClaimType = DefaultPermissionClaimType)
        {
            if (descriptor == null) return false;

            var roles = descriptor.Security != null ? descriptor.Security.RequiredRoles : null;
            var permissions = descriptor.Security != null ? descriptor.Security.RequiredPermissions : null;
            bool hasRoles = roles != null && roles.Count > 0;
            bool hasPermissions = permissions != null && permissions.Count > 0;

            if (!hasRoles && !hasPermissions) return true;
            if (principal == null || principal.Identity?.IsAuthenticated != true) return false;

            if (hasRoles && !HoldsAnyRole(principal, roles)) return false;

            if (hasPermissions)
            {
                var claimType = string.IsNullOrEmpty(permissionClaimType) ? DefaultPermissionClaimType : permissionClaimType;
                if (!HoldsAllPermissions(principal, permissions, claimType)) return false;
            }

            return true;
        }

        private static bool HoldsAnyRole(ClaimsPrincipal principal, IEnumerable<string> roles)
        {
            foreach (var role in roles)
            {
                if (!string.IsNullOrWhiteSpace(role) && principal.IsInRole(role)) return true;
            }

            return false;
        }

        private static bool HoldsAllPermissions(ClaimsPrincipal principal, IEnumerable<string> permissions, string claimType)
        {
            foreach (var permission in permissions)
            {
                if (string.IsNullOrWhiteSpace(permission)) return false;
                if (!principal.HasClaim(claimType, permission)) return false;
            }

            return true;
        }
    }
}
