using System;
using System.Collections.Generic;
using UCCP.Core.Contracts.Descriptors;

namespace UCCP.Core.Contracts.Attributes
{
    /// <summary>
    /// Declares a UCCP capability. Applied to an <c>ICapabilityExecutor</c> class (v1.0 style)
    /// or to an individual method that the <c>CapabilityScanner</c> wraps into an executor (v2.0).
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
    public class UccpCapabilityAttribute : Attribute
    {
        private string _id;

        /// <summary>Capability identifier (v1.0 name). Mirrors <see cref="CapabilityId"/>.</summary>
        public string Id
        {
            get { return _id; }
        }

        /// <summary>Capability identifier (v2.0 name). Settable to support the parameterless constructor.</summary>
        public string CapabilityId
        {
            get { return _id; }
            set { _id = value; }
        }

        public string Name { get; set; }
        public string Domain { get; set; }
        public string Subdomain { get; set; }
        public string Description { get; set; }
        public ActionKind Action { get; set; } = ActionKind.Execute;
        public bool Idempotent { get; set; } = true;
        public int TimeoutMs { get; set; } = 10000;
        public string[] Tags { get; set; } = new string[0];

        /// <summary>Declared operational risk of the capability.</summary>
        public RiskLevel RiskLevel { get; set; } = RiskLevel.Low;

        /// <summary>When true the runtime suspends execution until a human approves an approval ticket.</summary>
        public bool RequiresApproval { get; set; }

        /// <summary>Roles allowed to invoke the capability (any-of semantics).</summary>
        public string[] RequiredRoles { get; set; } = new string[0];

        public UccpCapabilityAttribute()
        {
        }

        public UccpCapabilityAttribute(string id)
        {
            _id = id ?? throw new ArgumentNullException(nameof(id));
        }
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
    public class UccpSecurityAttribute : Attribute
    {
        public string[] RequiredRoles { get; set; } = new string[0];
        public string[] RequiredPermissions { get; set; } = new string[0];
        public bool HumanApprovalRequired { get; set; } = false;
        public bool RequiresAuditLog { get; set; } = true;

        /// <summary>Optional role an approver must hold to approve tickets raised for this capability.</summary>
        public string ApproverRole { get; set; }

        public UccpSecurityAttribute()
        {
        }

        public UccpSecurityAttribute(params string[] requiredRoles)
        {
            RequiredRoles = requiredRoles ?? new string[0];
        }
    }
}
