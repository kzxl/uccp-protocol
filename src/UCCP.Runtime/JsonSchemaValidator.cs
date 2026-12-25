using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace UCCP.Runtime.Validation
{
    public class JsonSchemaValidationError
    {
        /// <summary>JSON path of the offending value, e.g. <c>$.items[2].name</c>.</summary>
        public string Path { get; set; }

        /// <summary>Schema keyword that failed (required, type, enum, pattern, ...).</summary>
        public string Keyword { get; set; }

        public string Message { get; set; }

        public override string ToString()
        {
            return $"{Path}: {Message}";
        }
    }

    public class JsonSchemaValidationResult
    {
        public static readonly JsonSchemaValidationResult Success = new JsonSchemaValidationResult(new List<JsonSchemaValidationError>());

        public JsonSchemaValidationResult(IReadOnlyList<JsonSchemaValidationError> errors)
        {
            Errors = errors ?? new List<JsonSchemaValidationError>();
        }

        public bool IsValid
        {
            get { return Errors.Count == 0; }
        }

        public IReadOnlyList<JsonSchemaValidationError> Errors { get; }
    }

    public class JsonSchemaValidatorOptions
    {
        /// <summary>Timeout for each <c>pattern</c> evaluation (ReDoS protection). Defaults to 100 ms.</summary>
        public TimeSpan RegexTimeout { get; set; } = TimeSpan.FromMilliseconds(100);

        /// <summary>Maximum number of errors collected before validation stops.</summary>
        public int MaxErrors { get; set; } = 20;

        /// <summary>Maximum schema nesting depth evaluated.</summary>
        public int MaxDepth { get; set; } = 32;

        /// <summary>Top-level payload properties always allowed by <c>additionalProperties: false</c>.</summary>
        public ISet<string> ReservedRootProperties { get; set; } =
            new HashSet<string>(StringComparer.Ordinal) { "approvalToken" };
    }

    /// <summary>
    /// Dependency-free JSON Schema validator covering the keywords UCCP capabilities rely on:
    /// type, required, properties, additionalProperties, items, enum, const, minimum, maximum,
    /// exclusiveMinimum, exclusiveMaximum (draft-4 boolean and draft-6+ numeric forms), multipleOf,
    /// minLength, maxLength, pattern, minItems, maxItems, uniqueItems, minProperties, maxProperties.
    /// Unknown keywords are ignored.
    /// </summary>
    public class JsonSchemaValidator
    {
        private readonly JsonSchemaValidatorOptions _options;
        private readonly ConcurrentDictionary<string, Regex> _regexCache = new ConcurrentDictionary<string, Regex>(StringComparer.Ordinal);

        public JsonSchemaValidator()
            : this(new JsonSchemaValidatorOptions())
        {
        }

        public JsonSchemaValidator(JsonSchemaValidatorOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
        }

        public JsonSchemaValidationResult Validate(JToken instance, JObject schema)
        {
            if (schema == null) return JsonSchemaValidationResult.Success;

            var errors = new List<JsonSchemaValidationError>();
            ValidateNode(instance ?? JValue.CreateNull(), schema, "$", 0, errors, isRoot: true);
            return errors.Count == 0 ? JsonSchemaValidationResult.Success : new JsonSchemaValidationResult(errors);
        }

        private void ValidateNode(JToken instance, JObject schema, string path, int depth, List<JsonSchemaValidationError> errors, bool isRoot)
        {
            if (schema == null || IsFull(errors)) return;

            if (depth > _options.MaxDepth)
            {
                AddError(errors, path, "depth", $"Schema nesting exceeds the maximum depth of {_options.MaxDepth}.");
                return;
            }

            // type
            var typeToken = schema["type"];
            if (typeToken != null)
            {
                var allowed = typeToken.Type == JTokenType.Array
                    ? typeToken.Values<string>().ToList()
                    : new List<string> { typeToken.ToString() };

                if (allowed.Count > 0 && !allowed.Any(t => MatchesType(instance, t)))
                {
                    AddError(errors, path, "type", $"Expected type '{string.Join("|", allowed)}' but found '{DescribeType(instance)}'.");
                    return; // Further keyword checks are meaningless on a type mismatch.
                }
            }

            // enum / const
            if (schema["enum"] is JArray enumValues && !enumValues.Any(v => JsonEquals(v, instance)))
            {
                AddError(errors, path, "enum", $"Value must be one of [{string.Join(", ", enumValues.Select(v => v.ToString(Newtonsoft.Json.Formatting.None)))}].");
            }

            var constToken = schema["const"];
            if (constToken != null && !JsonEquals(constToken, instance))
            {
                AddError(errors, path, "const", $"Value must equal {constToken.ToString(Newtonsoft.Json.Formatting.None)}.");
            }

            switch (instance.Type)
            {
                case JTokenType.Integer:
                case JTokenType.Float:
                    ValidateNumber(instance, schema, path, errors);
                    break;
                case JTokenType.String:
                    ValidateString(instance.ToString(), schema, path, errors);
                    break;
                case JTokenType.Array:
                    ValidateArray((JArray)instance, schema, path, depth, errors);
                    break;
                case JTokenType.Object:
                    ValidateObject((JObject)instance, schema, path, depth, errors, isRoot);
                    break;
            }
        }

        private static void ValidateNumber(JToken instance, JObject schema, string path, List<JsonSchemaValidationError> errors)
        {
            double value = instance.Value<double>();

            double bound;
            if (TryGetNumber(schema, "minimum", out bound))
            {
                bool exclusive = schema["exclusiveMinimum"]?.Type == JTokenType.Boolean && schema.Value<bool>("exclusiveMinimum");
                if (exclusive ? value <= bound : value < bound)
                {
                    AddError(errors, path, "minimum", $"Value {Format(value)} must be {(exclusive ? "greater than" : "at least")} {Format(bound)}.");
                }
            }

            if (TryGetNumber(schema, "maximum", out bound))
            {
                bool exclusive = schema["exclusiveMaximum"]?.Type == JTokenType.Boolean && schema.Value<bool>("exclusiveMaximum");
                if (exclusive ? value >= bound : value > bound)
                {
                    AddError(errors, path, "maximum", $"Value {Format(value)} must be {(exclusive ? "less than" : "at most")} {Format(bound)}.");
                }
            }

            if (TryGetNumber(schema, "exclusiveMinimum", out bound) && value <= bound)
            {
                AddError(errors, path, "exclusiveMinimum", $"Value {Format(value)} must be greater than {Format(bound)}.");
            }

            if (TryGetNumber(schema, "exclusiveMaximum", out bound) && value >= bound)
            {
                AddError(errors, path, "exclusiveMaximum", $"Value {Format(value)} must be less than {Format(bound)}.");
            }

            if (TryGetNumber(schema, "multipleOf", out bound) && bound > 0)
            {
                double quotient = value / bound;
                if (Math.Abs(quotient - Math.Round(quotient)) > 1e-9)
                {
                    AddError(errors, path, "multipleOf", $"Value {Format(value)} must be a multiple of {Format(bound)}.");
                }
            }
        }

        private void ValidateString(string value, JObject schema, string path, List<JsonSchemaValidationError> errors)
        {
            // Length is measured in Unicode code points, as required by the JSON Schema specification.
            int length = CountCodePoints(value);

            int limit;
            if (TryGetInt(schema, "minLength", out limit) && length < limit)
            {
                AddError(errors, path, "minLength", $"String length {length} is shorter than the minimum length {limit}.");
            }

            if (TryGetInt(schema, "maxLength", out limit) && length > limit)
            {
                AddError(errors, path, "maxLength", $"String length {length} exceeds the maximum length {limit}.");
            }

            var patternToken = schema["pattern"];
            if (patternToken != null && patternToken.Type == JTokenType.String)
            {
                var pattern = patternToken.ToString();
                Regex regex;
                try
                {
                    regex = _regexCache.GetOrAdd(pattern, p => new Regex(p, RegexOptions.CultureInvariant, _options.RegexTimeout));
                }
                catch (ArgumentException ex)
                {
                    AddError(errors, path, "pattern", $"Schema pattern '{pattern}' is not a valid regular expression: {ex.Message}");
                    return;
                }

                try
                {
                    if (!regex.IsMatch(value))
                    {
                        AddError(errors, path, "pattern", $"String does not match pattern '{pattern}'.");
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                    AddError(errors, path, "pattern", $"Pattern evaluation exceeded the {_options.RegexTimeout.TotalMilliseconds.ToString(CultureInfo.InvariantCulture)} ms safety timeout.");
                }
            }
        }

        private void ValidateArray(JArray array, JObject schema, string path, int depth, List<JsonSchemaValidationError> errors)
        {
            int limit;
            if (TryGetInt(schema, "minItems", out limit) && array.Count < limit)
            {
                AddError(errors, path, "minItems", $"Array contains {array.Count} items; at least {limit} required.");
            }

            if (TryGetInt(schema, "maxItems", out limit) && array.Count > limit)
            {
                AddError(errors, path, "maxItems", $"Array contains {array.Count} items; at most {limit} allowed.");
            }

            if (schema["uniqueItems"]?.Type == JTokenType.Boolean && schema.Value<bool>("uniqueItems"))
            {
                for (int i = 0; i < array.Count && !IsFull(errors); i++)
                {
                    for (int j = i + 1; j < array.Count; j++)
                    {
                        if (JsonEquals(array[i], array[j]))
                        {
                            AddError(errors, path, "uniqueItems", $"Array items at index {i} and {j} are duplicates.");
                            i = array.Count;
                            break;
                        }
                    }
                }
            }

            var items = schema["items"];
            if (items is JObject itemSchema)
            {
                for (int i = 0; i < array.Count && !IsFull(errors); i++)
                {
                    ValidateNode(array[i], itemSchema, $"{path}[{i}]", depth + 1, errors, isRoot: false);
                }
            }
            else if (items is JArray tupleSchemas)
            {
                for (int i = 0; i < array.Count && i < tupleSchemas.Count && !IsFull(errors); i++)
                {
                    ValidateNode(array[i], tupleSchemas[i] as JObject, $"{path}[{i}]", depth + 1, errors, isRoot: false);
                }
            }
        }

        private void ValidateObject(JObject obj, JObject schema, string path, int depth, List<JsonSchemaValidationError> errors, bool isRoot)
        {
            if (schema["required"] is JArray required)
            {
                foreach (var field in required)
                {
                    var name = field.ToString();
                    if (obj[name] == null)
                    {
                        var scope = isRoot ? string.Empty : $" at '{path}'";
                        AddError(errors, JoinPath(path, name), "required", $"Missing required property '{name}'{scope}.");
                    }
                }
            }

            int limit;
            if (TryGetInt(schema, "minProperties", out limit) && obj.Count < limit)
            {
                AddError(errors, path, "minProperties", $"Object has {obj.Count} properties; at least {limit} required.");
            }

            if (TryGetInt(schema, "maxProperties", out limit) && obj.Count > limit)
            {
                AddError(errors, path, "maxProperties", $"Object has {obj.Count} properties; at most {limit} allowed.");
            }

            var properties = schema["properties"] as JObject;
            var additional = schema["additionalProperties"];

            foreach (var prop in obj.Properties())
            {
                if (IsFull(errors)) return;

                var propertySchema = properties?[prop.Name] as JObject;
                if (propertySchema != null)
                {
                    ValidateNode(prop.Value, propertySchema, JoinPath(path, prop.Name), depth + 1, errors, isRoot: false);
                    continue;
                }

                if (properties != null && properties[prop.Name] != null) continue; // e.g. "prop": true

                if (isRoot && _options.ReservedRootProperties != null && _options.ReservedRootProperties.Contains(prop.Name)) continue;

                if (additional != null && additional.Type == JTokenType.Boolean && !additional.Value<bool>())
                {
                    AddError(errors, JoinPath(path, prop.Name), "additionalProperties", $"Property '{prop.Name}' is not allowed.");
                }
                else if (additional is JObject additionalSchema)
                {
                    ValidateNode(prop.Value, additionalSchema, JoinPath(path, prop.Name), depth + 1, errors, isRoot: false);
                }
            }
        }

        private static bool MatchesType(JToken instance, string type)
        {
            switch (type)
            {
                case "string": return instance.Type == JTokenType.String;
                case "integer":
                    if (instance.Type == JTokenType.Integer) return true;
                    if (instance.Type == JTokenType.Float)
                    {
                        double d = instance.Value<double>();
                        return !double.IsInfinity(d) && Math.Floor(d) == d;
                    }
                    return false;
                case "number": return instance.Type == JTokenType.Integer || instance.Type == JTokenType.Float;
                case "boolean": return instance.Type == JTokenType.Boolean;
                case "array": return instance.Type == JTokenType.Array;
                case "object": return instance.Type == JTokenType.Object;
                case "null": return instance.Type == JTokenType.Null;
                default: return true; // Unknown type keywords are permissive.
            }
        }

        private static string DescribeType(JToken instance)
        {
            switch (instance.Type)
            {
                case JTokenType.String: return "string";
                case JTokenType.Integer: return "integer";
                case JTokenType.Float: return "number";
                case JTokenType.Boolean: return "boolean";
                case JTokenType.Array: return "array";
                case JTokenType.Object: return "object";
                case JTokenType.Null:
                case JTokenType.Undefined: return "null";
                default: return instance.Type.ToString().ToLowerInvariant();
            }
        }

        private static bool JsonEquals(JToken a, JToken b)
        {
            if ((a.Type == JTokenType.Integer || a.Type == JTokenType.Float)
                && (b.Type == JTokenType.Integer || b.Type == JTokenType.Float))
            {
                return a.Value<double>() == b.Value<double>();
            }

            return JToken.DeepEquals(a, b);
        }

        private static bool TryGetNumber(JObject schema, string keyword, out double value)
        {
            value = 0;
            var token = schema[keyword];
            if (token == null || (token.Type != JTokenType.Integer && token.Type != JTokenType.Float)) return false;
            value = token.Value<double>();
            return true;
        }

        private static bool TryGetInt(JObject schema, string keyword, out int value)
        {
            value = 0;
            double number;
            if (!TryGetNumber(schema, keyword, out number) || number < 0) return false;
            value = number > int.MaxValue ? int.MaxValue : (int)number;
            return true;
        }

        private static int CountCodePoints(string value)
        {
            int count = 0;
            for (int i = 0; i < value.Length; i++)
            {
                if (char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1])) i++;
                count++;
            }
            return count;
        }

        private static string JoinPath(string path, string name)
        {
            return $"{path}.{name}";
        }

        private static string Format(double value)
        {
            return value.ToString("R", CultureInfo.InvariantCulture);
        }

        private bool IsFull(List<JsonSchemaValidationError> errors)
        {
            return _options.MaxErrors > 0 && errors.Count >= _options.MaxErrors;
        }

        private static void AddError(List<JsonSchemaValidationError> errors, string path, string keyword, string message)
        {
            errors.Add(new JsonSchemaValidationError { Path = path, Keyword = keyword, Message = message });
        }
    }
}
