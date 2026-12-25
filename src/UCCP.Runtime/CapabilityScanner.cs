using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCCP.Core.Contracts.Attributes;
using UCCP.Core.Contracts.Context;
using UCCP.Core.Contracts.Descriptors;
using UCCP.Core.Contracts.Execution;

namespace UCCP.Runtime.Registry
{
    /// <summary>A capability discovered by <see cref="CapabilityScanner"/>.</summary>
    public class ScannedCapability
    {
        public ScannedCapability(CapabilityDescriptor descriptor, ICapabilityExecutor executor)
        {
            Descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
            Executor = executor ?? throw new ArgumentNullException(nameof(executor));
        }

        public CapabilityDescriptor Descriptor { get; }
        public ICapabilityExecutor Executor { get; }
    }

    /// <summary>
    /// Discovers <see cref="UccpCapabilityAttribute"/>-annotated public methods on service instances and wraps
    /// each one in an <see cref="ICapabilityExecutor"/>. Supported parameters: <see cref="JObject"/> (raw payload),
    /// <see cref="ExecutionContextData"/>, <see cref="CancellationToken"/>, and any JSON-bindable type bound by
    /// name (case-insensitive) from the payload. Supported returns: <see cref="ExecutionResult"/>, any object,
    /// <c>void</c>, and their <see cref="Task"/> / <see cref="Task{TResult}"/> forms.
    /// </summary>
    public static class CapabilityScanner
    {
        private const BindingFlags MethodFlags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;

        public static IReadOnlyList<ScannedCapability> Scan(object service)
        {
            if (service == null) throw new ArgumentNullException(nameof(service));
            return ScanType(service.GetType(), service);
        }

        /// <summary>Scans static methods of a type, or instance methods when <paramref name="instance"/> is supplied.</summary>
        public static IReadOnlyList<ScannedCapability> ScanType(Type type, object instance = null)
        {
            if (type == null) throw new ArgumentNullException(nameof(type));

            var results = new List<ScannedCapability>();
            foreach (var method in type.GetMethods(MethodFlags).OrderBy(m => m.Name, StringComparer.Ordinal))
            {
                var capAttr = method.GetCustomAttribute<UccpCapabilityAttribute>();
                if (capAttr == null) continue;

                if (!method.IsStatic && instance == null)
                {
                    throw new InvalidOperationException($"Method '{type.Name}.{method.Name}' is an instance method; supply a service instance.");
                }

                if (method.IsGenericMethodDefinition)
                {
                    throw new InvalidOperationException($"Method '{type.Name}.{method.Name}' is generic and cannot be exposed as a capability.");
                }

                var secAttr = method.GetCustomAttribute<UccpSecurityAttribute>();
                var descriptor = BuildDescriptor(capAttr, secAttr, method.Name);
                descriptor.InputSchema = BuildInputSchema(method);

                results.Add(new ScannedCapability(descriptor, new MethodCapabilityExecutor(method.IsStatic ? null : instance, method)));
            }

            return results;
        }

        /// <summary>Scans <paramref name="service"/> and registers every discovered capability. Returns the descriptors.</summary>
        public static IReadOnlyList<CapabilityDescriptor> RegisterAll(ICapabilityRegistry registry, object service)
        {
            if (registry == null) throw new ArgumentNullException(nameof(registry));

            var scanned = Scan(service);
            foreach (var item in scanned)
            {
                registry.Register(item.Descriptor, item.Executor);
            }

            return scanned.Select(s => s.Descriptor).ToList();
        }

        /// <summary>Builds a descriptor from capability and security attributes (shared with assembly registration).</summary>
        public static CapabilityDescriptor BuildDescriptor(UccpCapabilityAttribute capAttr, UccpSecurityAttribute secAttr, string fallbackName = null)
        {
            if (capAttr == null) throw new ArgumentNullException(nameof(capAttr));
            if (string.IsNullOrWhiteSpace(capAttr.CapabilityId))
            {
                throw new InvalidOperationException($"[UccpCapability] on '{fallbackName}' is missing CapabilityId.");
            }

            var descriptor = new CapabilityDescriptor
            {
                Id = capAttr.CapabilityId,
                Name = capAttr.Name ?? fallbackName ?? capAttr.CapabilityId,
                Domain = capAttr.Domain ?? "common",
                Subdomain = capAttr.Subdomain,
                Description = capAttr.Description,
                Action = capAttr.Action,
                Idempotent = capAttr.Idempotent,
                TimeoutMs = capAttr.TimeoutMs,
                RiskLevel = capAttr.RiskLevel,
                Tags = capAttr.Tags != null ? new List<string>(capAttr.Tags) : new List<string>()
            };

            var roles = new List<string>();
            AddDistinct(roles, capAttr.RequiredRoles);

            descriptor.Security.HumanApprovalRequired = capAttr.RequiresApproval;

            if (secAttr != null)
            {
                AddDistinct(roles, secAttr.RequiredRoles);
                descriptor.Security.RequiredPermissions = secAttr.RequiredPermissions != null
                    ? new List<string>(secAttr.RequiredPermissions)
                    : new List<string>();
                descriptor.Security.HumanApprovalRequired = descriptor.Security.HumanApprovalRequired || secAttr.HumanApprovalRequired;
                descriptor.Security.RequiresAuditLog = secAttr.RequiresAuditLog;
                descriptor.Security.ApproverRole = secAttr.ApproverRole;
            }

            descriptor.Security.RequiredRoles = roles;
            return descriptor;
        }

        private static void AddDistinct(List<string> target, IEnumerable<string> values)
        {
            if (values == null) return;
            foreach (var value in values)
            {
                if (!string.IsNullOrWhiteSpace(value) && !target.Contains(value, StringComparer.OrdinalIgnoreCase))
                {
                    target.Add(value);
                }
            }
        }

        private static JObject BuildInputSchema(MethodInfo method)
        {
            var properties = new JObject();
            var required = new JArray();
            bool acceptsRawPayload = false;

            foreach (var parameter in method.GetParameters())
            {
                var type = parameter.ParameterType;
                if (type == typeof(JObject))
                {
                    acceptsRawPayload = true;
                    continue;
                }

                if (type == typeof(CancellationToken) || type == typeof(ExecutionContextData)) continue;

                properties[parameter.Name] = DescribeType(type);
                if (!parameter.IsOptional && !IsNullable(type)) required.Add(parameter.Name);
            }

            var schema = new JObject
            {
                ["type"] = "object",
                ["properties"] = properties
            };

            if (required.Count > 0) schema["required"] = required;
            if (!acceptsRawPayload && properties.Count > 0) schema["additionalProperties"] = false;
            return schema;
        }

        private static bool IsNullable(Type type)
        {
            return Nullable.GetUnderlyingType(type) != null;
        }

        private static JObject DescribeType(Type type)
        {
            var underlying = Nullable.GetUnderlyingType(type) ?? type;

            if (underlying == typeof(string) || underlying == typeof(Guid) || underlying == typeof(DateTime)
                || underlying == typeof(DateTimeOffset) || underlying == typeof(TimeSpan) || underlying.IsEnum)
            {
                var schema = new JObject { ["type"] = "string" };
                if (underlying.IsEnum) schema["enum"] = new JArray(Enum.GetNames(underlying));
                return schema;
            }

            if (underlying == typeof(bool)) return new JObject { ["type"] = "boolean" };

            if (underlying == typeof(int) || underlying == typeof(long) || underlying == typeof(short)
                || underlying == typeof(byte) || underlying == typeof(uint) || underlying == typeof(ulong)
                || underlying == typeof(ushort) || underlying == typeof(sbyte))
            {
                return new JObject { ["type"] = "integer" };
            }

            if (underlying == typeof(decimal) || underlying == typeof(double) || underlying == typeof(float))
            {
                return new JObject { ["type"] = "number" };
            }

            if (underlying != typeof(string) && typeof(IEnumerable).IsAssignableFrom(underlying)
                && !typeof(IDictionary).IsAssignableFrom(underlying) && underlying != typeof(JObject))
            {
                return new JObject { ["type"] = "array" };
            }

            return new JObject { ["type"] = "object" };
        }

        /// <summary>Executor that binds a JSON payload onto a method's parameters and normalizes its return value.</summary>
        private sealed class MethodCapabilityExecutor : ICapabilityExecutor
        {
            private static readonly JsonSerializer Serializer = JsonSerializer.CreateDefault();

            private readonly object _target;
            private readonly MethodInfo _method;
            private readonly ParameterInfo[] _parameters;

            public MethodCapabilityExecutor(object target, MethodInfo method)
            {
                _target = target;
                _method = method;
                _parameters = method.GetParameters();
            }

            public async Task<ExecutionResult> ExecuteAsync(JObject payload, ExecutionContextData context, CancellationToken cancellationToken)
            {
                payload = payload ?? new JObject();

                object[] args;
                string bindingError;
                if (!TryBindArguments(payload, context, cancellationToken, out args, out bindingError))
                {
                    return new ExecutionResult
                    {
                        Success = false,
                        ErrorCode = "UCCP_400_PARAMETER_BINDING_FAILED",
                        ErrorMessage = bindingError
                    };
                }

                object returnValue;
                try
                {
                    returnValue = _method.Invoke(_target, args);
                }
                catch (TargetInvocationException tie) when (tie.InnerException != null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
                    throw; // Unreachable; satisfies definite assignment.
                }

                var task = returnValue as Task;
                if (task != null)
                {
                    await task.ConfigureAwait(false);
                    returnValue = GetTaskResult(task);
                }

                return ToExecutionResult(returnValue);
            }

            private bool TryBindArguments(
                JObject payload,
                ExecutionContextData context,
                CancellationToken cancellationToken,
                out object[] args,
                out string error)
            {
                args = new object[_parameters.Length];
                error = null;

                for (int i = 0; i < _parameters.Length; i++)
                {
                    var parameter = _parameters[i];
                    var type = parameter.ParameterType;

                    if (type == typeof(JObject)) { args[i] = payload; continue; }
                    if (type == typeof(CancellationToken)) { args[i] = cancellationToken; continue; }
                    if (type == typeof(ExecutionContextData)) { args[i] = context; continue; }

                    var token = payload.GetValue(parameter.Name, StringComparison.OrdinalIgnoreCase);
                    if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Undefined)
                    {
                        if (parameter.IsOptional)
                        {
                            args[i] = parameter.DefaultValue is DBNull || parameter.DefaultValue == Missing.Value
                                ? GetDefault(type)
                                : parameter.DefaultValue;
                            continue;
                        }

                        if (IsNullable(type) || (!type.IsValueType && token != null))
                        {
                            args[i] = null;
                            continue;
                        }

                        error = $"Missing required parameter '{parameter.Name}'.";
                        return false;
                    }

                    try
                    {
                        args[i] = token.ToObject(type, Serializer);
                    }
                    catch (Exception ex) when (ex is JsonException || ex is ArgumentException || ex is FormatException || ex is InvalidCastException || ex is OverflowException)
                    {
                        error = $"Parameter '{parameter.Name}' cannot be converted to {type.Name}: {ex.Message}";
                        return false;
                    }
                }

                return true;
            }

            private static object GetDefault(Type type)
            {
                return type.IsValueType ? Activator.CreateInstance(type) : null;
            }

            private static object GetTaskResult(Task task)
            {
                var type = task.GetType();
                if (!type.IsGenericType) return null;

                var resultProperty = type.GetProperty("Result");
                if (resultProperty == null) return null;

                // Task<VoidTaskResult> (returned for async Task methods) exposes an internal result type.
                var resultType = resultProperty.PropertyType;
                if (resultType.FullName == "System.Threading.Tasks.VoidTaskResult") return null;

                return resultProperty.GetValue(task);
            }

            private static ExecutionResult ToExecutionResult(object value)
            {
                var direct = value as ExecutionResult;
                if (direct != null) return direct;

                if (value == null) return new ExecutionResult { Success = true, Data = new JObject() };

                var token = value as JToken ?? JToken.FromObject(value, Serializer);
                var obj = token as JObject;
                if (obj != null)
                {
                    return new ExecutionResult { Success = true, Data = obj };
                }

                var result = new ExecutionResult { Success = true, Data = new JObject { ["result"] = token } };
                if (value is ICollection) result.RawContextPayload = value;
                return result;
            }
        }
    }
}
