using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UCCP.Core.Contracts.Descriptors;
using UCCP.Core.Contracts.Envelopes;
using UCCP.Core.Contracts.Execution;
using UCCP.Runtime.Approval;
using UCCP.Runtime.Context;
using UCCP.Runtime.Registry;

namespace UCCP.Adapters.Mcp
{
    public class McpServerDispatcher
    {
        private const int DefaultSearchResults = 10;
        private const int MaxSearchResults = 50;

        /// <summary>URI prefix of context handle resources.</summary>
        public const string ContextResourcePrefix = "uccp://context/";

        /// <summary>JSON-RPC error code returned when the caller is not authenticated for a resource operation.</summary>
        public const int UnauthorizedErrorCode = -32001;

        /// <summary>JSON-RPC error code returned for unknown, expired, forged or foreign resources (deliberately indistinguishable).</summary>
        public const int ResourceNotFoundErrorCode = -32002;

        private readonly IUccpRuntime _runtime;
        private readonly InMemoryCapabilityRegistry _registry;
        private readonly McpServerOptions _options;

        public McpServerDispatcher(IUccpRuntime runtime, InMemoryCapabilityRegistry registry)
            : this(runtime, registry, null)
        {
        }

        /// <summary>v2.1 constructor. Supplying <see cref="McpServerOptions.ContextEngine"/> enables <c>resources/*</c>.</summary>
        public McpServerDispatcher(IUccpRuntime runtime, InMemoryCapabilityRegistry registry, McpServerOptions options)
        {
            _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _options = options ?? new McpServerOptions();
        }

        public McpServerOptions Options
        {
            get { return _options; }
        }

        private bool ResourcesEnabled
        {
            get { return _options.ContextEngine != null; }
        }

        public async Task<McpResponse> DispatchAsync(
            McpRequest request,
            ClaimsPrincipal principal = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (request == null)
            {
                return new McpResponse
                {
                    Error = new McpError { Code = -32600, Message = "Invalid Request: request object is null" }
                };
            }

            try
            {
                switch (request.Method)
                {
                    case "initialize":
                        return new McpResponse
                        {
                            Id = request.Id,
                            Result = HandleInitialize(request.Params)
                        };

                    case "resources/list":
                        if (!ResourcesEnabled) return MethodNotFound(request);
                        return new McpResponse
                        {
                            Id = request.Id,
                            Result = new JObject { ["resources"] = new JArray() }
                        };

                    case "resources/templates/list":
                        if (!ResourcesEnabled) return MethodNotFound(request);
                        return new McpResponse
                        {
                            Id = request.Id,
                            Result = new JObject { ["resourceTemplates"] = new JArray(BuildContextTemplate()) }
                        };

                    case "resources/read":
                        if (!ResourcesEnabled) return MethodNotFound(request);
                        return await HandleResourcesReadAsync(request, principal, cancellationToken).ConfigureAwait(false);

                    case "tools/list":
                        var tools = await HandleToolsListAsync(principal).ConfigureAwait(false);
                        return new McpResponse
                        {
                            Id = request.Id,
                            Result = new { tools = tools }
                        };

                    case "tools/call":
                        var callResult = await HandleToolsCallAsync(request.Params, principal, cancellationToken).ConfigureAwait(false);
                        return new McpResponse
                        {
                            Id = request.Id,
                            Result = callResult
                        };

                    default:
                        return MethodNotFound(request);
                }
            }
            catch (Exception ex)
            {
                return new McpResponse
                {
                    Id = request.Id,
                    Error = new McpError { Code = -32603, Message = $"Internal error: {ex.Message}" }
                };
            }
        }

        private Task<List<McpTool>> HandleToolsListAsync(ClaimsPrincipal principal)
        {
            var tools = new List<McpTool>
            {
                // Progressive Discovery Stage 1: List domains
                new McpTool
                {
                    Name = "uccp_list_domains",
                    Description = "Progressive Discovery Stage 1: Returns all available enterprise business domains and their capability counts.",
                    InputSchema = JObject.Parse(@"{
                        ""type"": ""object"",
                        ""properties"": {}
                    }")
                },
                // Progressive Discovery Stage 2: Search capabilities
                new McpTool
                {
                    Name = "uccp_search_capabilities",
                    Description = "Progressive Discovery Stage 2: Searches for relevant enterprise capabilities by business domain or keywords without bloating prompts.",
                    InputSchema = JObject.Parse(@"{
                        ""type"": ""object"",
                        ""properties"": {
                            ""domain"": { ""type"": ""string"", ""description"": ""Target business domain (e.g. 'documents', 'notifications') or '*' for all."" },
                            ""query"": { ""type"": ""string"", ""description"": ""Keywords describing user intent (e.g. 'search records', 'send message')."" },
                            ""maxResults"": { ""type"": ""integer"", ""minimum"": 1, ""maximum"": 50, ""description"": ""Maximum number of capabilities returned (default 10)."" }
                        },
                        ""required"": [""domain""]
                    }")
                },
                // Progressive Discovery Stage 3: Lazy Schema Hydration
                new McpTool
                {
                    Name = "uccp_get_capability_schema",
                    Description = "Progressive Discovery Stage 3: Retrieves the detailed input and output JSON schema for a target capability before calling it.",
                    InputSchema = JObject.Parse(@"{
                        ""type"": ""object"",
                        ""properties"": {
                            ""capabilityId"": { ""type"": ""string"", ""description"": ""Target capability identifier (e.g. 'documents.record.search@v1.0')."" }
                        },
                        ""required"": [""capabilityId""]
                    }")
                }
            };

            return Task.FromResult(tools);
        }

        private async Task<CallToolResult> HandleToolsCallAsync(
            JObject parameters,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken)
        {
            if (parameters == null)
            {
                return new CallToolResult
                {
                    IsError = true,
                    Content = new List<ContentBlock> { new ContentBlock { Text = "Parameters object is missing." } }
                };
            }

            var toolName = parameters["name"]?.ToString();
            var arguments = parameters["arguments"] as JObject ?? new JObject();

            if (string.IsNullOrEmpty(toolName))
            {
                return new CallToolResult
                {
                    IsError = true,
                    Content = new List<ContentBlock> { new ContentBlock { Text = "Tool name is required." } }
                };
            }

            // Handle Meta-Tool 1: List Domains
            if (toolName.Equals("uccp_list_domains", StringComparison.OrdinalIgnoreCase))
            {
                var domains = await _registry.GetDomainsAsync(principal).ConfigureAwait(false);
                var text = Newtonsoft.Json.JsonConvert.SerializeObject(domains, Newtonsoft.Json.Formatting.Indented);
                return new CallToolResult
                {
                    Content = new List<ContentBlock> { new ContentBlock { Text = text } }
                };
            }

            // Handle Meta-Tool 2: Search Capabilities
            if (toolName.Equals("uccp_search_capabilities", StringComparison.OrdinalIgnoreCase))
            {
                var domain = arguments["domain"]?.ToString();
                var query = arguments["query"]?.ToString();

                int maxResults = DefaultSearchResults;
                var maxToken = arguments["maxResults"];
                if (maxToken != null && (maxToken.Type == JTokenType.Integer || maxToken.Type == JTokenType.Float))
                {
                    var requested = maxToken.Value<double>();
                    maxResults = requested < 1 ? 1 : requested > MaxSearchResults ? MaxSearchResults : (int)requested;
                }

                var capabilities = await _registry.SearchCapabilitiesAsync(domain, query, principal, maxResults).ConfigureAwait(false);
                var text = Newtonsoft.Json.JsonConvert.SerializeObject(capabilities, Newtonsoft.Json.Formatting.Indented);
                return new CallToolResult
                {
                    Content = new List<ContentBlock> { new ContentBlock { Text = text } }
                };
            }

            // Handle Meta-Tool 3: Get Schema on-demand
            if (toolName.Equals("uccp_get_capability_schema", StringComparison.OrdinalIgnoreCase))
            {
                var capId = arguments["capabilityId"]?.ToString();
                if (string.IsNullOrEmpty(capId))
                {
                    return new CallToolResult
                    {
                        IsError = true,
                        Content = new List<ContentBlock> { new ContentBlock { Text = "capabilityId parameter is required." } }
                    };
                }

                var descriptor = await _registry.GetDescriptorAsync(capId).ConfigureAwait(false);
                if (descriptor == null || !IsVisibleTo(descriptor, principal))
                {
                    return new CallToolResult
                    {
                        IsError = true,
                        Content = new List<ContentBlock> { new ContentBlock { Text = $"Capability '{capId}' not found." } }
                    };
                }

                var schemaDoc = new JObject
                {
                    ["id"] = descriptor.Id,
                    ["name"] = descriptor.Name,
                    ["domain"] = descriptor.Domain,
                    ["description"] = descriptor.Description,
                    ["action"] = descriptor.Action.ToString(),
                    ["inputSchema"] = descriptor.InputSchema ?? new JObject(),
                    ["outputSchema"] = descriptor.OutputSchema ?? new JObject()
                };

                return new CallToolResult
                {
                    Content = new List<ContentBlock> { new ContentBlock { Text = Newtonsoft.Json.JsonConvert.SerializeObject(schemaDoc, Newtonsoft.Json.Formatting.Indented) } }
                };
            }

            // Handle Concrete UCCP Capability Invocation
            var uccpRequest = new UccpRequestEnvelope
            {
                CapabilityId = toolName,
                Payload = arguments,
                ContextHandle = arguments["contextHandle"]?.ToString(),
                IdempotencyKey = arguments["idempotencyKey"]?.ToString()
            };

            var response = await _runtime.ExecuteAsync(uccpRequest, principal, cancellationToken).ConfigureAwait(false);

            if (response.Status == ExecutionStatus.Success)
            {
                var sb = new System.Text.StringBuilder();
                if (!string.IsNullOrEmpty(response.Summary))
                {
                    sb.AppendLine(response.Summary);
                }

                if (!string.IsNullOrEmpty(response.ContextHandle))
                {
                    sb.AppendLine($"[ContextHandle: {response.ContextHandle}]");
                }

                if (response.Data != null && response.Data.Count > 0)
                {
                    sb.AppendLine($"[Data: {Newtonsoft.Json.JsonConvert.SerializeObject(response.Data)}]");
                }

                var outputText = sb.Length > 0 ? sb.ToString().TrimEnd() : "Execution completed successfully.";

                return new CallToolResult
                {
                    Content = new List<ContentBlock>
                    {
                        new ContentBlock { Text = outputText }
                    }
                };
            }

            if (response.Status == ExecutionStatus.PendingApproval)
            {
                var pendingText = response.Summary ?? "Execution suspended pending human approval.";
                if (!string.IsNullOrEmpty(response.ApprovalTicketId)
                    && pendingText.IndexOf(response.ApprovalTicketId, StringComparison.Ordinal) < 0)
                {
                    pendingText += $" [ApprovalTicket: {response.ApprovalTicketId}]";
                }

                return new CallToolResult
                {
                    Content = new List<ContentBlock>
                    {
                        new ContentBlock { Text = pendingText }
                    }
                };
            }

            return new CallToolResult
            {
                IsError = true,
                Content = new List<ContentBlock>
                {
                    new ContentBlock { Text = $"[Execution Failed: {response.Error?.Code}] {response.Error?.Message}" }
                }
            };
        }

        /// <summary>
        /// Uses the registry discovery filter (shared <c>CapabilityVisibility</c> helper): a capability whose roles or
        /// permissions the caller does not satisfy is reported as not found by stage 3, so schema hydration cannot be
        /// used to enumerate hidden capabilities.
        /// </summary>
        private bool IsVisibleTo(CapabilityDescriptor descriptor, ClaimsPrincipal principal)
        {
            return _registry.IsVisibleTo(descriptor, principal);
        }

        private static McpResponse MethodNotFound(McpRequest request)
        {
            return new McpResponse
            {
                Id = request.Id,
                Error = new McpError { Code = -32601, Message = $"Method not found: {request.Method}" }
            };
        }

        private static McpResponse Fail(McpRequest request, int code, string message)
        {
            return new McpResponse
            {
                Id = request.Id,
                Error = new McpError { Code = code, Message = message }
            };
        }

        private JObject HandleInitialize(JObject parameters)
        {
            var supported = (_options.SupportedProtocolVersions ?? new List<string>())
                .Where(v => !string.IsNullOrEmpty(v))
                .ToList();
            var fallback = supported.Count > 0 ? supported[0] : McpServerOptions.DefaultProtocolVersion;

            var requested = parameters != null ? parameters["protocolVersion"] : null;
            var requestedText = requested != null && requested.Type == JTokenType.String ? requested.ToString() : null;
            var negotiated = requestedText != null && supported.Contains(requestedText, StringComparer.Ordinal)
                ? requestedText
                : fallback;

            var capabilities = new JObject
            {
                ["tools"] = new JObject { ["listChanged"] = false }
            };

            if (ResourcesEnabled)
            {
                capabilities["resources"] = new JObject { ["subscribe"] = false, ["listChanged"] = false };
            }

            var result = new JObject
            {
                ["protocolVersion"] = negotiated,
                ["capabilities"] = capabilities,
                ["serverInfo"] = new JObject
                {
                    ["name"] = _options.ServerName ?? "uccp",
                    ["version"] = _options.ServerVersion ?? "2.1.0"
                }
            };

            if (!string.IsNullOrEmpty(_options.Instructions)) result["instructions"] = _options.Instructions;
            return result;
        }

        private static JObject BuildContextTemplate()
        {
            return new JObject
            {
                ["uriTemplate"] = ContextResourcePrefix + "{handle}",
                ["name"] = "uccp-context",
                ["description"] = "Context handle produced by a capability call. Readable only by the issuing principal within its tenant until the handle expires.",
                ["mimeType"] = "application/json"
            };
        }

        /// <summary>
        /// Resolves <c>uccp://context/{handle}</c>. The tenant always comes from the authenticated principal (never from
        /// the URI); signature, tenant, owner and TTL are verified, and every failure maps to the same not-found error so
        /// the endpoint cannot be used as a handle oracle.
        /// </summary>
        private async Task<McpResponse> HandleResourcesReadAsync(
            McpRequest request,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken)
        {
            var uriToken = request.Params != null ? request.Params["uri"] : null;
            var uri = uriToken != null && uriToken.Type == JTokenType.String ? uriToken.ToString() : null;
            if (string.IsNullOrEmpty(uri) || !uri.StartsWith(ContextResourcePrefix, StringComparison.Ordinal))
            {
                return Fail(request, -32602, $"Invalid params: 'uri' must start with '{ContextResourcePrefix}'.");
            }

            if (principal == null || principal.Identity == null || !principal.Identity.IsAuthenticated)
            {
                return Fail(request, UnauthorizedErrorCode, "Unauthorized: resources/read requires an authenticated principal.");
            }

            string handle;
            try
            {
                handle = Uri.UnescapeDataString(uri.Substring(ContextResourcePrefix.Length));
            }
            catch (UriFormatException)
            {
                return Fail(request, ResourceNotFoundErrorCode, "Resource not found.");
            }

            if (string.IsNullOrEmpty(handle))
            {
                return Fail(request, ResourceNotFoundErrorCode, "Resource not found.");
            }

            var tenantId = principal.FindFirst(_options.TenantClaimType ?? "tenant_id")?.Value;
            if (string.IsNullOrEmpty(tenantId)) tenantId = "default";

            JToken content;
            try
            {
                content = await ResolveResourceAsync(tenantId, principal, handle, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is UnauthorizedAccessException || ex is FormatException || ex is Newtonsoft.Json.JsonException)
            {
                content = null;
            }

            if (content == null)
            {
                return Fail(request, ResourceNotFoundErrorCode, "Resource not found.");
            }

            var text = content.ToString(Newtonsoft.Json.Formatting.None);
            if (_options.MaxResourceChars > 0 && text.Length > _options.MaxResourceChars)
            {
                return Fail(request, -32603, "Resource exceeds the maximum readable size.");
            }

            return new McpResponse
            {
                Id = request.Id,
                Result = new JObject
                {
                    ["contents"] = new JArray(new JObject
                    {
                        ["uri"] = uri,
                        ["mimeType"] = "application/json",
                        ["text"] = text
                    })
                }
            };
        }

        private async Task<JToken> ResolveResourceAsync(string tenantId, ClaimsPrincipal principal, string handle, CancellationToken cancellationToken)
        {
            var bound = _options.ContextEngine as IPrincipalBoundContextEngine;
            if (bound != null)
            {
                var actorId = ApprovalManager.GetActorId(principal);
                if (principal != null
                    && principal.Identity?.IsAuthenticated == true
                    && string.Equals(actorId, "anonymous", StringComparison.Ordinal))
                {
                    return null;
                }

                var entry = await bound
                    .ResolveEntryForOwnerAsync(tenantId, actorId, handle, cancellationToken)
                    .ConfigureAwait(false);

                // Defense in depth: re-check expiry even if a custom store forgot to.
                if (entry == null || entry.IsExpired(DateTime.UtcNow) || entry.Data == null) return null;
                return entry.Data as JToken ?? JToken.FromObject(entry.Data);
            }

            return await _options.ContextEngine.ResolveContextAsync<JToken>(tenantId, handle).ConfigureAwait(false);
        }
    }
}
