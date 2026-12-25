using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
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

        /// <summary>Maximum nesting depth of generated DTO schemas. Deeper members are described as plain objects.</summary>
        public const int MaxSchemaDepth = 8;

        private static JObject BuildInputSchema(MethodInfo method)
        {
            var properties = new JObject();
            var required = new JArray();
            bool acceptsRawPayload = false;
            var builder = new SchemaBuilder();

            foreach (var parameter in method.GetParameters())
            {
                var type = parameter.ParameterType;
                if (type == typeof(JObject))
                {
                    acceptsRawPayload = true;
                    continue;
                }

                if (type == typeof(CancellationToken) || type == typeof(ExecutionContextData)) continue;

                properties[parameter.Name] = builder.Describe(type, 0);
                if (!parameter.IsOptional && !IsNullable(type)) required.Add(parameter.Name);
            }

            var schema = new JObject
            {
                ["type"] = "object",
                ["properties"] = properties
            };

            if (required.Count > 0) schema["required"] = required;
            if (!acceptsRawPayload && properties.Count > 0) schema["additionalProperties"] = false;
            if (builder.Definitions.Count > 0) schema["definitions"] = builder.Definitions;
            return schema;
        }

        private static bool IsNullable(Type type)
        {
            return Nullable.GetUnderlyingType(type) != null;
        }

        /// <summary>
        /// Generates JSON Schema for parameter types. Nested DTOs are expanded inline (using the same contract resolver
        /// that binds payloads, so <c>[JsonProperty]</c> and <c>[JsonIgnore]</c> are honored). A type that references
        /// itself (directly or indirectly) is emitted once under <c>definitions</c> and referenced with <c>$ref</c>;
        /// expansion stops at <see cref="MaxSchemaDepth"/>.
        /// </summary>
        private sealed class SchemaBuilder
        {
            private readonly IContractResolver _resolver = JsonSerializer.CreateDefault().ContractResolver;
            private readonly HashSet<Type> _inProgress = new HashSet<Type>();
            private readonly Dictionary<Type, string> _definitionNames = new Dictionary<Type, string>();

            public JObject Definitions { get; } = new JObject();

            public JObject Describe(Type type, int depth)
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

                if (typeof(JToken).IsAssignableFrom(underlying) || underlying == typeof(object))
                {
                    return underlying == typeof(JArray) ? new JObject { ["type"] = "array" } : new JObject { ["type"] = "object" };
                }

                if (typeof(IDictionary).IsAssignableFrom(underlying) || IsGenericDictionary(underlying))
                {
                    return new JObject { ["type"] = "object" };
                }

                if (typeof(IEnumerable).IsAssignableFrom(underlying))
                {
                    var array = new JObject { ["type"] = "array" };
                    var elementType = GetElementType(underlying);
                    if (elementType != null && depth < MaxSchemaDepth)
                    {
                        array["items"] = Describe(elementType, depth + 1);
                    }

                    return array;
                }

                return DescribeObject(underlying, depth);
            }

            private JObject DescribeObject(Type type, int depth)
            {
                JsonObjectContract contract;
                try
                {
                    contract = _resolver.ResolveContract(type) as JsonObjectContract;
                }
                catch (Exception ex) when (ex is JsonException || ex is ArgumentException || ex is InvalidOperationException)
                {
                    contract = null;
                }

                if (contract == null || depth >= MaxSchemaDepth)
                {
                    return new JObject { ["type"] = "object" };
                }

                if (_inProgress.Contains(type))
                {
                    return new JObject { ["$ref"] = "#/definitions/" + EnsureDefinition(type, contract) };
                }

                return BuildObjectSchema(type, contract, depth);
            }

            private JObject BuildObjectSchema(Type type, JsonObjectContract contract, int depth)
            {
                _inProgress.Add(type);
                try
                {
                    var properties = new JObject();
                    var required = new JArray();

                    foreach (var property in contract.Properties)
                    {
                        if (property.Ignored || (!property.Readable && !property.Writable) || property.PropertyType == null) continue;
                        if (string.IsNullOrEmpty(property.PropertyName) || properties[property.PropertyName] != null) continue;

                        properties[property.PropertyName] = Describe(property.PropertyType, depth + 1);

                        var requirement = property.Required;
                        if (requirement == Required.Always || requirement == Required.AllowNull)
                        {
                            required.Add(property.PropertyName);
                        }
                    }

                    var schema = new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = properties
                    };

                    if (required.Count > 0) schema["required"] = required;
                    return schema;
                }
                finally
                {
                    _inProgress.Remove(type);
                }
            }

            private string EnsureDefinition(Type type, JsonObjectContract contract)
            {
                string name;
                if (_definitionNames.TryGetValue(type, out name)) return name;

                name = type.Name;
                int suffix = 2;
                while (_definitionNames.ContainsValue(name))
                {
                    name = type.Name + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    suffix++;
                }

                _definitionNames[type] = name;
                Definitions[name] = new JObject { ["type"] = "object" };

                // Build the definition from a fresh path so the self-reference resolves to this same entry.
                var saved = new HashSet<Type>(_inProgress);
                _inProgress.Clear();
                try
                {
                    Definitions[name] = BuildObjectSchema(type, contract, 1);
                }
                finally
                {
                    _inProgress.Clear();
                    _inProgress.UnionWith(saved);
                }

                return name;
            }

            private static bool IsGenericDictionary(Type type)
            {
                foreach (var candidate in new[] { type }.Concat(type.GetInterfaces()))
                {
                    if (!candidate.IsGenericType) continue;
                    var definition = candidate.GetGenericTypeDefinition();
                    if (definition == typeof(IDictionary<,>) || definition == typeof(IReadOnlyDictionary<,>)) return true;
                }

                return false;
            }

            private static Type GetElementType(Type type)
            {
                if (type.IsArray) return type.GetElementType();

                foreach (var candidate in new[] { type }.Concat(type.GetInterfaces()))
                {
                    if (candidate.IsGenericType && candidate.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                    {
                        return candidate.GetGenericArguments()[0];
                    }
                }

                return null;
            }
        }

        /// <summary>Executor that binds a JSON payload onto a method's parameters and normalizes its return value.</summary>
        private sealed class MethodCapabilityExecutor : ICapabilityExecutor
        {
            private static readonly JsonSerializer Serializer = JsonSerializer.CreateDefault();

            private readonly object _target;
            private readonly MethodInfo _method;
            private readonly ParameterInfo[] _parameters;
            private readonly Func<object, object[], object> _invoker;
            private readonly Func<Task, object> _taskResultGetter;
            private readonly bool _returnsPlainTask;

            public MethodCapabilityExecutor(object target, MethodInfo method)
            {
                _target = target;
                _method = method;
                _parameters = method.GetParameters();
                _invoker = CompileInvoker(method, _parameters);
                _returnsPlainTask = method.ReturnType == typeof(Task);
                _taskResultGetter = CompileTaskResultGetter(method.ReturnType);
            }

            /// <summary>True when invocation uses a compiled delegate rather than <see cref="MethodBase.Invoke(object, object[])"/>.</summary>
            internal bool UsesCompiledInvoker
            {
                get { return _invoker != null; }
            }

            /// <summary>
            /// Compiles <c>(target, args) =&gt; (object)((TDeclaring)target).Method((T0)args[0], ...)</c> once per capability.
            /// Returns null (reflection fallback) for by-ref parameters or when compilation is not possible.
            /// </summary>
            private static Func<object, object[], object> CompileInvoker(MethodInfo method, ParameterInfo[] parameters)
            {
                try
                {
                    if (parameters.Any(p => p.ParameterType.IsByRef) || method.ReturnType.IsByRef || method.DeclaringType == null)
                    {
                        return null;
                    }

                    var targetParameter = Expression.Parameter(typeof(object), "target");
                    var argsParameter = Expression.Parameter(typeof(object[]), "args");

                    var arguments = new Expression[parameters.Length];
                    for (int i = 0; i < parameters.Length; i++)
                    {
                        var element = Expression.ArrayIndex(argsParameter, Expression.Constant(i));
                        arguments[i] = Expression.Convert(element, parameters[i].ParameterType);
                    }

                    Expression call = method.IsStatic
                        ? Expression.Call(method, arguments)
                        : Expression.Call(Expression.Convert(targetParameter, method.DeclaringType), method, arguments);

                    Expression body = method.ReturnType == typeof(void)
                        ? (Expression)Expression.Block(call, Expression.Constant(null, typeof(object)))
                        : Expression.Convert(call, typeof(object));

                    return Expression.Lambda<Func<object, object[], object>>(body, targetParameter, argsParameter).Compile();
                }
                catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is NotSupportedException)
                {
                    return null;
                }
            }

            /// <summary>Compiles <c>task =&gt; (object)((Task&lt;T&gt;)task).Result</c> when the declared return type is <c>Task&lt;T&gt;</c>.</summary>
            private static Func<Task, object> CompileTaskResultGetter(Type returnType)
            {
                if (returnType == null || !returnType.IsGenericType || returnType.GetGenericTypeDefinition() != typeof(Task<>))
                {
                    return null;
                }

                try
                {
                    var taskParameter = Expression.Parameter(typeof(Task), "task");
                    var result = Expression.Property(Expression.Convert(taskParameter, returnType), "Result");
                    return Expression.Lambda<Func<Task, object>>(Expression.Convert(result, typeof(object)), taskParameter).Compile();
                }
                catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is NotSupportedException)
                {
                    return null;
                }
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
                if (_invoker != null)
                {
                    // Hot path: compiled delegate, exceptions surface directly without TargetInvocationException.
                    returnValue = _invoker(_target, args);
                }
                else
                {
                    try
                    {
                        returnValue = _method.Invoke(_target, args);
                    }
                    catch (TargetInvocationException tie) when (tie.InnerException != null)
                    {
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
                        throw; // Unreachable; satisfies definite assignment.
                    }
                }

                var task = returnValue as Task;
                if (task != null)
                {
                    await task.ConfigureAwait(false);
                    if (_returnsPlainTask)
                    {
                        returnValue = null;
                    }
                    else if (_taskResultGetter != null)
                    {
                        returnValue = _taskResultGetter(task);
                    }
                    else
                    {
                        returnValue = GetTaskResult(task);
                    }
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
                            args[i] = NormalizeDefault(type, parameter.DefaultValue);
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

            /// <summary>
            /// Produces a default argument the compiled delegate can unbox safely: missing or null defaults of value types
            /// become <c>default(T)</c> and raw enum constants become enum values (matching <see cref="MethodBase.Invoke(object, object[])"/>).
            /// </summary>
            private static object NormalizeDefault(Type type, object defaultValue)
            {
                if (defaultValue is DBNull || defaultValue == Missing.Value || defaultValue == null)
                {
                    return GetDefault(type);
                }

                var underlying = Nullable.GetUnderlyingType(type) ?? type;
                if (underlying.IsInstanceOfType(defaultValue)) return defaultValue;

                try
                {
                    if (underlying.IsEnum) return Enum.ToObject(underlying, defaultValue);
                    return Convert.ChangeType(defaultValue, underlying, System.Globalization.CultureInfo.InvariantCulture);
                }
                catch (Exception ex) when (ex is InvalidCastException || ex is FormatException || ex is OverflowException || ex is ArgumentException)
                {
                    return defaultValue;
                }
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
