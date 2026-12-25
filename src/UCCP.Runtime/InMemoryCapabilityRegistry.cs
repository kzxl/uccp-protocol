using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using UCCP.Core.Contracts.Attributes;
using UCCP.Core.Contracts.Descriptors;
using UCCP.Core.Contracts.Execution;
using UCCP.Runtime.Security;

namespace UCCP.Runtime.Registry
{
    public class InMemoryCapabilityRegistry : ICapabilityRegistry
    {
        private readonly ConcurrentDictionary<string, CapabilityDescriptor> _descriptors =
            new ConcurrentDictionary<string, CapabilityDescriptor>(StringComparer.OrdinalIgnoreCase);

        private readonly ConcurrentDictionary<string, ICapabilityExecutor> _executors =
            new ConcurrentDictionary<string, ICapabilityExecutor>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Claim type evaluated for <see cref="SecurityMetadata.RequiredPermissions"/> during discovery. Keep it equal to
        /// <see cref="AbacPolicyOptions.PermissionClaimType"/> so discovery and execution agree. Defaults to <c>permission</c>.
        /// </summary>
        public string PermissionClaimType { get; set; } = CapabilityVisibility.DefaultPermissionClaimType;

        public void Register(CapabilityDescriptor descriptor, ICapabilityExecutor executor)
        {
            if (descriptor == null) throw new ArgumentNullException(nameof(descriptor));
            if (executor == null) throw new ArgumentNullException(nameof(executor));

            _descriptors[descriptor.Id] = descriptor;
            _executors[descriptor.Id] = executor;
        }

        public void RegisterFromAssembly(Assembly assembly, Func<Type, object> resolver = null)
        {
            if (assembly == null) throw new ArgumentNullException(nameof(assembly));

            var executorTypes = assembly.GetTypes()
                .Where(t => !t.IsAbstract && !t.IsInterface && typeof(ICapabilityExecutor).IsAssignableFrom(t));

            foreach (var type in executorTypes)
            {
                var capAttr = type.GetCustomAttribute<UccpCapabilityAttribute>();
                if (capAttr == null) continue;

                var secAttr = type.GetCustomAttribute<UccpSecurityAttribute>();
                var descriptor = CapabilityScanner.BuildDescriptor(capAttr, secAttr);

                ICapabilityExecutor executor;
                if (resolver != null)
                {
                    executor = (ICapabilityExecutor)resolver(type);
                }
                else
                {
                    executor = (ICapabilityExecutor)Activator.CreateInstance(type);
                }

                Register(descriptor, executor);
            }
        }

        /// <summary>
        /// Registers every <see cref="UccpCapabilityAttribute"/>-annotated method of <paramref name="service"/>
        /// via <see cref="CapabilityScanner"/>. Returns the registered descriptors.
        /// </summary>
        public IReadOnlyList<CapabilityDescriptor> RegisterService(object service)
        {
            return CapabilityScanner.RegisterAll(this, service);
        }

        public Task<CapabilityDescriptor> GetDescriptorAsync(string capabilityId)
        {
            if (string.IsNullOrEmpty(capabilityId)) return Task.FromResult<CapabilityDescriptor>(null);

            _descriptors.TryGetValue(capabilityId, out var descriptor);
            return Task.FromResult(descriptor);
        }

        public ICapabilityExecutor GetExecutor(string capabilityId)
        {
            if (string.IsNullOrEmpty(capabilityId)) return null;
            _executors.TryGetValue(capabilityId, out var executor);
            return executor;
        }

        /// <summary>Returns the registered descriptor using its canonical identifier, or false if unregistered.</summary>
        public bool TryGetDescriptor(string capabilityId, out CapabilityDescriptor descriptor)
        {
            descriptor = null;
            if (string.IsNullOrEmpty(capabilityId)) return false;
            return _descriptors.TryGetValue(capabilityId, out descriptor);
        }

        public Task<IReadOnlyList<DomainSummary>> GetDomainsAsync(ClaimsPrincipal principal = null)
        {
            var accessible = FilterByPrincipal(_descriptors.Values, principal);

            var domains = accessible
                .GroupBy(d => d.Domain, StringComparer.OrdinalIgnoreCase)
                .Select(g => new DomainSummary
                {
                    Domain = g.Key,
                    CapabilityCount = g.Count(),
                    Summary = $"Domain {g.Key} providing {g.Count()} operations."
                })
                .OrderBy(d => d.Domain)
                .ToList();

            return Task.FromResult<IReadOnlyList<DomainSummary>>(domains);
        }

        public Task<IReadOnlyList<CapabilitySummary>> SearchCapabilitiesAsync(
            string domain,
            string query,
            ClaimsPrincipal principal = null,
            int maxResults = 10)
        {
            var candidates = _descriptors.Values.AsEnumerable();

            if (!string.IsNullOrEmpty(domain) && !domain.Equals("*", StringComparison.OrdinalIgnoreCase))
            {
                candidates = candidates.Where(c => c.Domain.Equals(domain, StringComparison.OrdinalIgnoreCase));
            }

            candidates = FilterByPrincipal(candidates, principal);

            if (!string.IsNullOrWhiteSpace(query))
            {
                var queryTokens = query.Split(new[] { ' ', '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);

                candidates = candidates
                    .Select(c => new
                    {
                        Capability = c,
                        Score = CalculateRelevanceScore(c, queryTokens)
                    })
                    .Where(x => x.Score > 0)
                    .OrderByDescending(x => x.Score)
                    .Select(x => x.Capability);
            }

            var summaries = candidates
                .Take(maxResults)
                .Select(c => new CapabilitySummary
                {
                    Id = c.Id,
                    Name = c.Name,
                    Domain = c.Domain,
                    Description = c.Description,
                    Action = c.Action
                })
                .ToList();

            return Task.FromResult<IReadOnlyList<CapabilitySummary>>(summaries);
        }

        private static int CalculateRelevanceScore(CapabilityDescriptor c, string[] queryTokens)
        {
            int score = 0;
            var text = $"{c.Id} {c.Name} {c.Description} {string.Join(" ", c.Tags)}".ToLowerInvariant();

            foreach (var token in queryTokens)
            {
                var t = token.ToLowerInvariant();
                if (c.Id.ToLowerInvariant().Contains(t)) score += 10;
                if (c.Name != null && c.Name.ToLowerInvariant().Contains(t)) score += 5;
                if (c.Tags != null && c.Tags.Any(tag => tag.Equals(t, StringComparison.OrdinalIgnoreCase))) score += 4;
                if (text.Contains(t)) score += 1;
            }

            return score;
        }

        /// <summary>
        /// Returns true when <paramref name="principal"/> may discover <paramref name="descriptor"/>, using
        /// <see cref="CapabilityVisibility"/> with this registry's <see cref="PermissionClaimType"/>.
        /// </summary>
        public bool IsVisibleTo(CapabilityDescriptor descriptor, ClaimsPrincipal principal)
        {
            return CapabilityVisibility.IsVisibleTo(descriptor, principal, PermissionClaimType);
        }

        private IEnumerable<CapabilityDescriptor> FilterByPrincipal(
            IEnumerable<CapabilityDescriptor> list,
            ClaimsPrincipal principal)
        {
            return list.Where(c => IsVisibleTo(c, principal));
        }
    }
}
