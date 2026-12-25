using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UCCP.Core.Contracts.Context;
using UCCP.Core.Contracts.Descriptors;
using UCCP.Core.Contracts.Envelopes;
using UCCP.Core.Contracts.Execution;
using UCCP.Core.Contracts.Security;
using UCCP.Core.Contracts.Storage;
using UCCP.Runtime.Approval;
using UCCP.Runtime.Context;
using UCCP.Runtime.Diagnostics;
using UCCP.Runtime.Registry;
using UCCP.Runtime.Security;
using UCCP.Runtime.Storage;
using UCCP.Runtime.Validation;

namespace UCCP.Runtime
{
    /// <summary>Optional v2.0 components for <see cref="DefaultUccpRuntime"/>. Every member has a safe default.</summary>
    public class UccpRuntimeOptions
    {
        /// <summary>Idempotency backing store. Defaults to <see cref="InMemoryIdempotencyStore"/>.</summary>
        public IIdempotencyStore IdempotencyStore { get; set; }

        /// <summary>Lifetime of idempotency reservations and cached responses. Defaults to 5 minutes (v1.0 value).</summary>
        public TimeSpan IdempotencyTtl { get; set; } = TimeSpan.FromMinutes(5);

        /// <summary>
        /// Input schema validator. Defaults to a <see cref="JsonSchemaValidator"/> with a 100 ms pattern timeout that
        /// tolerates the transport-level root properties <c>approvalToken</c>, <c>contextHandle</c> and <c>idempotencyKey</c>.
        /// </summary>
        public JsonSchemaValidator SchemaValidator { get; set; }

        /// <summary>
        /// Optional human-in-the-loop approval manager. When set, PendingApproval responses carry a persisted ticket and
        /// requests presenting an <c>approvalToken</c> ticket identifier are verified and redeemed exactly once.
        /// When null the v1.0 behavior (transient ticket identifier) is preserved.
        /// </summary>
        public ApprovalManager ApprovalManager { get; set; }

        /// <summary>Middleware executed in list order around the runtime core.</summary>
        public IList<IUccpMiddleware> Middleware { get; set; } = new List<IUccpMiddleware>();

        /// <summary>Lifetime of context handles produced from raw capability output. Defaults to 15 minutes.</summary>
        public TimeSpan ContextHandleTtl { get; set; } = TimeSpan.FromMinutes(15);
    }

    public class DefaultUccpRuntime : IUccpRuntime
    {
        private readonly InMemoryCapabilityRegistry _registry;
        private readonly IContextEngine _contextEngine;
        private readonly IPolicyEngine _policyEngine;
        private readonly IAuditSink _auditSink;
        private readonly IIdempotencyStore _idempotencyStore;
        private readonly TimeSpan _idempotencyTtl;
        private readonly TimeSpan _contextHandleTtl;
        private readonly JsonSchemaValidator _schemaValidator;
        private readonly ApprovalManager _approvalManager;
        private readonly IReadOnlyList<IUccpMiddleware> _middleware;
        private readonly UccpMiddlewareNext _pipeline;

        /// <summary>v1.0-compatible constructor. Uses in-memory idempotency and no approval manager or middleware.</summary>
        public DefaultUccpRuntime(
            InMemoryCapabilityRegistry registry,
            IContextEngine contextEngine,
            IPolicyEngine policyEngine,
            IAuditSink auditSink = null)
            : this(registry, contextEngine, policyEngine, auditSink, new UccpRuntimeOptions())
        {
        }

        /// <summary>v2.0 constructor accepting pluggable stores, validator, approval manager and middleware.</summary>
        public DefaultUccpRuntime(
            InMemoryCapabilityRegistry registry,
            IContextEngine contextEngine,
            IPolicyEngine policyEngine,
            IAuditSink auditSink,
            UccpRuntimeOptions options)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _contextEngine = contextEngine ?? throw new ArgumentNullException(nameof(contextEngine));
            _policyEngine = policyEngine ?? throw new ArgumentNullException(nameof(policyEngine));
            _auditSink = auditSink;

            var effective = options ?? new UccpRuntimeOptions();
            _idempotencyStore = effective.IdempotencyStore ?? new InMemoryIdempotencyStore();
            _idempotencyTtl = effective.IdempotencyTtl > TimeSpan.Zero ? effective.IdempotencyTtl : TimeSpan.FromMinutes(5);
            _contextHandleTtl = effective.ContextHandleTtl > TimeSpan.Zero ? effective.ContextHandleTtl : TimeSpan.FromMinutes(15);
            _schemaValidator = effective.SchemaValidator ?? CreateDefaultValidator();
            _approvalManager = effective.ApprovalManager;
            _middleware = (effective.Middleware ?? new List<IUccpMiddleware>()).Where(m => m != null).ToList();
            _pipeline = BuildPipeline(_middleware, ExecuteCoreAsync);
        }

        public IIdempotencyStore IdempotencyStore
        {
            get { return _idempotencyStore; }
        }

        public JsonSchemaValidator SchemaValidator
        {
            get { return _schemaValidator; }
        }

        /// <summary>The configured approval manager, or null when the v1.0 approval behavior is active.</summary>
        public ApprovalManager ApprovalManager
        {
            get { return _approvalManager; }
        }

        public IReadOnlyList<IUccpMiddleware> Middleware
        {
            get { return _middleware; }
        }

        public async Task<UccpResponseEnvelope> ExecuteAsync(
            UccpRequestEnvelope request,
            ClaimsPrincipal principal = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (request != null) ResetReservedItems(request);

            using (var scope = UccpDiagnostics.StartExecution(GetMetricCapabilityTag(request)))
            {
                UccpResponseEnvelope response;
                try
                {
                    response = await _pipeline(request, principal, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    scope.Complete(null);
                    throw;
                }

                scope.Complete(response != null ? response.Status : (ExecutionStatus?)null);
                return response;
            }
        }

        /// <summary>Only canonical registered capability identifiers become tag values, preventing case-permutation cardinality inflation.</summary>
        private string GetMetricCapabilityTag(UccpRequestEnvelope request)
        {
            var capabilityId = request != null ? request.CapabilityId : null;
            if (string.IsNullOrEmpty(capabilityId)
                || !_registry.TryGetDescriptor(capabilityId, out var descriptor)
                || _registry.GetExecutor(descriptor.Id) == null)
            {
                return UccpDiagnostics.UnregisteredCapability;
            }

            return descriptor.Id;
        }

        #region Approval flow

        /// <summary>Approves a pending ticket. Requires a configured <see cref="ApprovalManager"/>.</summary>
        public Task<ApprovalOperationResult> ApproveAsync(
            string ticketId,
            ClaimsPrincipal approver,
            string note = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (_approvalManager == null) return Task.FromResult(ApprovalNotConfigured());
            return _approvalManager.ApproveAsync(ticketId, approver, note, cancellationToken);
        }

        /// <summary>Rejects a pending ticket. Requires a configured <see cref="ApprovalManager"/>.</summary>
        public Task<ApprovalOperationResult> RejectAsync(
            string ticketId,
            ClaimsPrincipal approver,
            string note = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (_approvalManager == null) return Task.FromResult(ApprovalNotConfigured());
            return _approvalManager.RejectAsync(ticketId, approver, note, cancellationToken);
        }

        /// <summary>
        /// Re-executes the request bound to an approved ticket on behalf of <paramref name="principal"/>.
        /// The ticket is redeemed atomically, so a second resume fails with <c>UCCP_409_APPROVAL_ALREADY_USED</c>.
        /// </summary>
        public async Task<UccpResponseEnvelope> ResumeAsync(
            string ticketId,
            ClaimsPrincipal principal = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrEmpty(ticketId)) throw new ArgumentNullException(nameof(ticketId));

            if (_approvalManager == null)
            {
                return CreateFailure(null, "UCCP_501_APPROVAL_NOT_CONFIGURED", "APPROVAL",
                    "No ApprovalManager is configured on this runtime.");
            }

            var ticket = await _approvalManager.Store.GetAsync(ticketId, cancellationToken).ConfigureAwait(false);
            if (ticket == null)
            {
                return CreateFailure(null, "UCCP_404_APPROVAL_TICKET_NOT_FOUND", "APPROVAL",
                    $"Approval ticket '{ticketId}' does not exist.");
            }

            JObject payload;
            try
            {
                payload = string.IsNullOrEmpty(ticket.PayloadJson) ? new JObject() : JObject.Parse(ticket.PayloadJson);
            }
            catch (JsonException)
            {
                return CreateFailure(null, "UCCP_500_APPROVAL_TICKET_CORRUPT", "APPROVAL",
                    $"Approval ticket '{ticketId}' payload is unreadable.");
            }

            payload[UccpPayloadKeys.ApprovalToken] = ticketId;

            var request = new UccpRequestEnvelope
            {
                CapabilityId = ticket.CapabilityId,
                Payload = payload
            };

            return await ExecuteAsync(request, principal, cancellationToken).ConfigureAwait(false);
        }

        #endregion

        private async Task<UccpResponseEnvelope> ExecuteCoreAsync(
            UccpRequestEnvelope request,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken)
        {
            var sw = Stopwatch.StartNew();
            var response = new UccpResponseEnvelope
            {
                ProtocolVersion = request?.ProtocolVersion ?? "1.0",
                RequestId = request?.RequestId ?? Guid.NewGuid().ToString("D"),
                CorrelationId = request?.CorrelationId
            };

            if (request == null || string.IsNullOrWhiteSpace(request.CapabilityId))
            {
                SetError(response, "UCCP_400_BAD_REQUEST", "VALIDATION", "Request envelope is null or missing capabilityId.");
                return await CompleteAsync(request, principal, response, sw).ConfigureAwait(false);
            }

            // 1. Resolve, validate, authorize, and partition idempotency key by caller tenant + capability + actor
            string rawIdemKey = request.IdempotencyKey;
            string scopedIdemKey = null;
            bool executed = false;
            try
            {
                var prep = await PrepareAndAuthorizeAsync(request, principal, response, cancellationToken).ConfigureAwait(false);
                if (prep == null)
                {
                    return await CompleteAsync(request, principal, response, sw).ConfigureAwait(false);
                }

                if (!string.IsNullOrEmpty(rawIdemKey))
                {
                    scopedIdemKey = BuildScopedIdempotencyKey(prep.ExecContext?.TenantId, prep.Descriptor.Id, principal, rawIdemKey);
                    var replay = await TryReplayAsync(scopedIdemKey, request, cancellationToken).ConfigureAwait(false);
                    if (replay != null) return replay;

                    bool reserved = await _idempotencyStore.TryReserveAsync(scopedIdemKey, _idempotencyTtl, cancellationToken).ConfigureAwait(false);
                    if (!reserved)
                    {
                        replay = await TryReplayAsync(scopedIdemKey, request, cancellationToken).ConfigureAwait(false);
                        if (replay != null) return replay;

                        return CreateConflict(response, rawIdemKey, sw);
                    }
                }

                // Redeem approval ticket only AFTER idempotency reservation succeeds (prevents burning tickets on duplicate retries).
                if (prep.VerifiedTicket != null)
                {
                    var consumed = await _approvalManager.ConsumeAsync(prep.VerifiedTicket, cancellationToken).ConfigureAwait(false);
                    if (!consumed.Success)
                    {
                        SetError(response, consumed.ErrorCode, "APPROVAL", consumed.Message);
                        response.ApprovalTicketId = prep.VerifiedTicket.TicketId;
                        await ReleaseReservationAsync(scopedIdemKey).ConfigureAwait(false);
                        return await CompleteAsync(request, principal, response, sw).ConfigureAwait(false);
                    }
                }

                executed = await InvokeExecutorAsync(request, prep.Descriptor, prep.Executor, prep.ExecContext, prep.PolicyDecision, principal, response, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await ReleaseReservationAsync(scopedIdemKey).ConfigureAwait(false);
                throw;
            }
            catch
            {
                await ReleaseReservationAsync(scopedIdemKey).ConfigureAwait(false);
                throw;
            }

            sw.Stop();
            response.ExecutionDurationMs = sw.Elapsed.TotalMilliseconds;

            if (!string.IsNullOrEmpty(scopedIdemKey))
            {
                // Do not cache transient timeouts or caller cancellations as permanent idempotent responses.
                bool cacheable = executed && response.Error?.Category != "TIMEOUT";
                if (cacheable)
                {
                    await _idempotencyStore.SaveAsync(new IdempotencyRecord
                    {
                        Key = scopedIdemKey,
                        IsCompleted = true,
                        ResponseJson = JsonConvert.SerializeObject(response),
                        CreatedUtc = DateTime.UtcNow
                    }, _idempotencyTtl, CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    await ReleaseReservationAsync(scopedIdemKey).ConfigureAwait(false);
                }
            }

            await RecordAuditAsync(request, principal, response, sw.Elapsed.TotalMilliseconds).ConfigureAwait(false);
            return response;
        }

        private sealed class PreparedExecution
        {
            public CapabilityDescriptor Descriptor { get; set; }
            public ICapabilityExecutor Executor { get; set; }
            public ExecutionContextData ExecContext { get; set; }
            public PolicyDecision PolicyDecision { get; set; }
            public ApprovalTicket VerifiedTicket { get; set; }
        }

        /// <summary>Maximum length (UTF-16 code units) of a scoped idempotency key kept in readable form; matches <c>NVARCHAR(200)</c>.</summary>
        internal const int MaxReadableIdempotencyKeyLength = 200;

        /// <summary>Domain-separation prefix hashed in front of oversized scoped keys.</summary>
        internal const string IdempotencyHashDomain = "uccp:v2.1:idem:";

        /// <summary>
        /// Builds <c>{tenant}:{capability}:{actor}:{rawKey}</c>. Keys of at most 200 characters are returned unchanged
        /// (v2.0-compatible); longer keys become <c>"sha256:" + lowercaseHex(SHA256("uccp:v2.1:idem:" + scopedKey))</c>
        /// (71 characters), so persisted keys are never truncated and distinct scopes never collide.
        /// </summary>
        internal static string BuildScopedIdempotencyKey(string tenantId, string capabilityId, ClaimsPrincipal principal, string rawKey)
        {
            var tenant = string.IsNullOrEmpty(tenantId) ? "default" : tenantId;
            var actor = ApprovalManager.GetActorId(principal);
            var scoped = $"{tenant}:{capabilityId}:{actor}:{rawKey}";

            if (scoped.Length <= MaxReadableIdempotencyKeyLength) return scoped;

            return "sha256:" + CryptoUtilities.Sha256Hex(IdempotencyHashDomain + scoped);
        }

        /// <summary>Runs resolution, validation, approval verification, context hydration, and ABAC policy.</summary>
        private async Task<PreparedExecution> PrepareAndAuthorizeAsync(
            UccpRequestEnvelope request,
            ClaimsPrincipal principal,
            UccpResponseEnvelope response,
            CancellationToken cancellationToken)
        {
            // 2. Resolve capability
            var descriptor = await _registry.GetDescriptorAsync(request.CapabilityId).ConfigureAwait(false);
            if (descriptor == null)
            {
                SetError(response, "UCCP_404_CAPABILITY_NOT_FOUND", "NOT_FOUND", $"Capability '{request.CapabilityId}' is not registered.");
                return null;
            }

            // 3. Input schema validation (fail-fast)
            if (descriptor.InputSchema != null)
            {
                var validation = _schemaValidator.Validate(request.Payload ?? new JObject(), descriptor.InputSchema);
                if (!validation.IsValid)
                {
                    SetError(response, "UCCP_400_VALIDATION_ERROR", "VALIDATION",
                        $"Validation failed for capability '{descriptor.Id}': {string.Join("; ", validation.Errors.Select(e => e.ToString()))}");
                    response.Error.Remediation = "Correct the payload according to the capability input schema and retry.";
                    response.Error.Details = new JObject
                    {
                        ["errors"] = new JArray(validation.Errors.Select(e => new JObject
                        {
                            ["path"] = e.Path,
                            ["keyword"] = e.Keyword,
                            ["message"] = e.Message
                        }))
                    };
                    return null;
                }
            }

            var executor = _registry.GetExecutor(request.CapabilityId);
            if (executor == null)
            {
                SetError(response, "UCCP_500_EXECUTOR_MISSING", "INTERNAL_FAULT", $"No executor bound to capability '{request.CapabilityId}'.");
                return null;
            }

            // 4. Approval ticket verification (when an ApprovalManager is configured, reject unverified tokens unless ticket is valid)
            ApprovalTicket verifiedTicket = null;
            var approvalToken = ReadApprovalToken(request);
            if (_approvalManager != null && !string.IsNullOrWhiteSpace(approvalToken))
            {
                if (!ApprovalManager.IsTicketToken(approvalToken))
                {
                    SetError(response, "UCCP_403_INVALID_APPROVAL_TOKEN", "APPROVAL",
                        "Unverified approval tokens are rejected when ApprovalManager is configured.");
                    return null;
                }

                var verification = await _approvalManager
                    .VerifyForExecutionAsync(approvalToken, descriptor.Id, request.Payload, principal, cancellationToken)
                    .ConfigureAwait(false);

                if (!verification.Success)
                {
                    SetError(response, verification.ErrorCode, "APPROVAL", verification.Message);
                    response.ApprovalTicketId = approvalToken;
                    return null;
                }

                verifiedTicket = verification.Ticket;
                request.Items[UccpRequestItemKeys.ApprovalVerified] = verifiedTicket;
            }

            // 5. Hydrate execution context
            var execContext = await _contextEngine.HydrateExecutionContextAsync(principal, request.ContextHandle).ConfigureAwait(false);

            // 6. Evaluate policy (ABAC)
            var policyDecision = await _policyEngine.EvaluateAsync(principal, descriptor, request).ConfigureAwait(false);
            if (!policyDecision.IsAllowed)
            {
                if (policyDecision.RequiresHumanApproval)
                {
                    string ticketId;
                    if (_approvalManager != null)
                    {
                        var ticket = await _approvalManager.CreateTicketAsync(
                            descriptor.Id,
                            request.Payload,
                            principal,
                            policyDecision.DenialReason,
                            policyDecision.RequiredApproverRole,
                            cancellationToken).ConfigureAwait(false);
                        ticketId = ticket.TicketId;
                    }
                    else
                    {
                        ticketId = ApprovalManager.TicketIdPrefix + Guid.NewGuid().ToString("N");
                    }

                    response.Status = ExecutionStatus.PendingApproval;
                    response.Summary = $"[SUSPENDED] {policyDecision.DenialReason} Generated ticket: {ticketId}";
                    response.ContextHandle = ticketId;
                    response.ApprovalTicketId = ticketId;
                    UccpDiagnostics.RecordPendingApproval(descriptor.Id);
                    return null;
                }

                SetError(response, policyDecision.RemediationCode ?? "UCCP_403_FORBIDDEN", "AUTHORIZATION", policyDecision.DenialReason);
                UccpDiagnostics.RecordPolicyDenial(descriptor.Id);
                return null;
            }

            return new PreparedExecution
            {
                Descriptor = descriptor,
                Executor = executor,
                ExecContext = execContext,
                PolicyDecision = policyDecision,
                VerifiedTicket = verifiedTicket
            };
        }

        private async Task<bool> InvokeExecutorAsync(
            UccpRequestEnvelope request,
            CapabilityDescriptor descriptor,
            ICapabilityExecutor executor,
            ExecutionContextData execContext,
            PolicyDecision policyDecision,
            ClaimsPrincipal principal,
            UccpResponseEnvelope response,
            CancellationToken cancellationToken)
        {
            int timeoutMs = request.Options?.TimeoutMs ?? descriptor.TimeoutMs;
            if (timeoutMs < 0) timeoutMs = descriptor.TimeoutMs > 0 ? descriptor.TimeoutMs : 30000;

            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                if (timeoutMs > 0)
                {
                    cts.CancelAfter(timeoutMs);
                }

                try
                {
                    var result = await executor.ExecuteAsync(request.Payload, execContext, cts.Token).ConfigureAwait(false);

                    if (result == null || !result.Success)
                    {
                        SetError(response, result?.ErrorCode ?? "UCCP_500_EXECUTION_FAILED", "EXECUTION", result?.ErrorMessage);
                        return true;
                    }

                    response.Status = ExecutionStatus.Success;
                    response.Summary = result.Summary;
                    response.Data = result.Data ?? new JObject();

                    // Mask sensitive fields BEFORE persisting RawContextPayload into context handle store.
                    bool hasMask = policyDecision.MaskedFields != null && policyDecision.MaskedFields.Count > 0;
                    if (hasMask && response.Data != null)
                    {
                        MaskProperties(response.Data, policyDecision.MaskedFields);
                    }

                    // Context handle & token diet optimization
                    if (result.RawContextPayload != null)
                    {
                        object payloadToStore = hasMask
                            ? RedactContextPayload(result.RawContextPayload, policyDecision.MaskedFields)
                            : result.RawContextPayload;

                        // v2.1: bind the handle to the issuing actor when the engine supports it.
                        var boundEngine = _contextEngine as IPrincipalBoundContextEngine;
                        var handle = boundEngine != null
                            ? await boundEngine.StoreOwnedContextAsync(
                                execContext.TenantId,
                                ApprovalManager.GetActorId(principal),
                                payloadToStore,
                                _contextHandleTtl).ConfigureAwait(false)
                            : await _contextEngine.StoreContextAsync(
                                execContext.TenantId,
                                payloadToStore,
                                _contextHandleTtl).ConfigureAwait(false);

                        response.ContextHandle = handle;

                        if (string.IsNullOrEmpty(response.Summary) && result.RawContextPayload is ICollection collection)
                        {
                            response.Summary = $"Executed successfully. Output contains {collection.Count} records. Context handle: {handle}";
                        }
                    }

                    return true;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Caller cancelled: propagate instead of reporting/caching as 504 timeout.
                    throw;
                }
                catch (OperationCanceledException)
                {
                    response.Data = null;
                    response.Summary = null;
                    response.ContextHandle = null;
                    SetError(response, "UCCP_504_DEADLINE_EXCEEDED", "TIMEOUT", $"Capability execution timed out after {timeoutMs}ms.");
                    return false;
                }
                catch (Exception ex)
                {
                    response.Data = null;
                    response.Summary = null;
                    response.ContextHandle = null;
                    SetError(response, "UCCP_500_INTERNAL_ERROR", "INTERNAL_FAULT", ex.Message);
                    return true;
                }
            }
        }

        private static object RedactContextPayload(object rawPayload, List<string> maskedFields)
        {
            if (rawPayload == null || maskedFields == null || maskedFields.Count == 0)
            {
                return rawPayload;
            }

            try
            {
                var token = rawPayload is JToken jt ? jt.DeepClone() : JToken.FromObject(rawPayload);
                MaskProperties(token, maskedFields);
                return token;
            }
            catch
            {
                // Fail closed: never store unmasked data when redaction fails.
                return new JObject();
            }
        }

        private async Task<UccpResponseEnvelope> TryReplayAsync(string idemKey, UccpRequestEnvelope request, CancellationToken cancellationToken)
        {
            var record = await _idempotencyStore.TryGetAsync(idemKey, cancellationToken).ConfigureAwait(false);
            if (record == null || !record.IsCompleted) return null;

            UccpResponseEnvelope cached = null;
            try
            {
                if (!string.IsNullOrEmpty(record.ResponseJson))
                {
                    cached = JsonConvert.DeserializeObject<UccpResponseEnvelope>(record.ResponseJson);
                }
            }
            catch (JsonException)
            {
                cached = null;
            }

            if (cached == null)
            {
                // Unreadable cache entry: discard it and execute normally.
                await _idempotencyStore.RemoveAsync(idemKey, cancellationToken).ConfigureAwait(false);
                return null;
            }

            return new UccpResponseEnvelope
            {
                ProtocolVersion = cached.ProtocolVersion,
                RequestId = request.RequestId,
                CorrelationId = request.CorrelationId,
                Status = cached.Status,
                ExecutionDurationMs = 0.0,
                ContextHandle = cached.ContextHandle,
                Summary = cached.Summary,
                Data = cached.Data,
                Error = cached.Error,
                ApprovalTicketId = cached.ApprovalTicketId
            };
        }

        private static UccpResponseEnvelope CreateConflict(UccpResponseEnvelope response, string idemKey, Stopwatch sw)
        {
            SetError(response, "UCCP_409_CONCURRENT_CONFLICT", "CONFLICT", $"Concurrent request in progress for idempotency key '{idemKey}'.");
            response.Error.Retryable = true;
            sw.Stop();
            response.ExecutionDurationMs = sw.Elapsed.TotalMilliseconds;
            return response;
        }

        private async Task ReleaseReservationAsync(string idemKey)
        {
            if (string.IsNullOrEmpty(idemKey)) return;

            try
            {
                await _idempotencyStore.RemoveAsync(idemKey, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // The reservation expires on its own; never mask the original outcome.
            }
        }

        private async Task<UccpResponseEnvelope> CompleteAsync(
            UccpRequestEnvelope request,
            ClaimsPrincipal principal,
            UccpResponseEnvelope response,
            Stopwatch sw)
        {
            sw.Stop();
            response.ExecutionDurationMs = sw.Elapsed.TotalMilliseconds;
            await RecordAuditAsync(request, principal, response, sw.Elapsed.TotalMilliseconds).ConfigureAwait(false);
            return response;
        }

        private async Task RecordAuditAsync(
            UccpRequestEnvelope request,
            ClaimsPrincipal principal,
            UccpResponseEnvelope response,
            double durationMs)
        {
            if (_auditSink == null) return;

            try
            {
                var auditEvent = new AuditEvent
                {
                    RequestId = response.RequestId,
                    CorrelationId = response.CorrelationId,
                    CapabilityId = request?.CapabilityId,
                    ActorId = principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? principal?.Identity?.Name ?? "anonymous",
                    TenantId = principal?.FindFirst("tenant_id")?.Value ?? "default",
                    Status = response.Status,
                    DurationMs = durationMs,
                    Summary = response.Summary,
                    ErrorCode = response.Error?.Code
                };

                await _auditSink.RecordAsync(auditEvent).ConfigureAwait(false);
            }
            catch
            {
                // Never fail the main business path if audit logging encounters a transient error
            }
        }

        private static UccpMiddlewareNext BuildPipeline(IReadOnlyList<IUccpMiddleware> middleware, UccpMiddlewareNext terminal)
        {
            var next = terminal;
            for (int i = middleware.Count - 1; i >= 0; i--)
            {
                var current = middleware[i];
                var downstream = next;
                next = (req, principal, ct) => current.InvokeAsync(req, principal, downstream, ct);
            }
            return next;
        }

        private static JsonSchemaValidator CreateDefaultValidator()
        {
            var options = new JsonSchemaValidatorOptions();
            options.ReservedRootProperties.Add("contextHandle");
            options.ReservedRootProperties.Add("idempotencyKey");
            return new JsonSchemaValidator(options);
        }

        private static void ResetReservedItems(UccpRequestEnvelope request)
        {
            if (request.Items == null || request.Items.Count == 0) return;

            var reserved = request.Items.Keys
                .Where(k => k != null && k.StartsWith(UccpRequestItemKeys.ReservedPrefix, StringComparison.Ordinal))
                .ToList();

            foreach (var key in reserved)
            {
                request.Items.Remove(key);
            }
        }

        private static string ReadApprovalToken(UccpRequestEnvelope request)
        {
            var token = request.Payload?[UccpPayloadKeys.ApprovalToken];
            return token != null && token.Type == JTokenType.String ? token.ToString() : null;
        }

        private static ApprovalOperationResult ApprovalNotConfigured()
        {
            return ApprovalOperationResult.Fail("UCCP_501_APPROVAL_NOT_CONFIGURED", "No ApprovalManager is configured on this runtime.");
        }

        private static UccpResponseEnvelope CreateFailure(UccpRequestEnvelope request, string code, string category, string message)
        {
            var response = new UccpResponseEnvelope
            {
                RequestId = request?.RequestId ?? Guid.NewGuid().ToString("D"),
                CorrelationId = request?.CorrelationId
            };
            SetError(response, code, category, message);
            return response;
        }

        private static void SetError(UccpResponseEnvelope response, string code, string category, string message)
        {
            response.Status = ExecutionStatus.Failed;
            response.Error = new UccpError
            {
                Code = code,
                Category = category,
                Message = message
            };
        }

        private static void MaskProperties(JToken token, List<string> maskedFields)
        {
            if (token is JObject obj)
            {
                foreach (var prop in obj.Properties())
                {
                    if (maskedFields.Contains(prop.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        prop.Value = "[CONFIDENTIAL_MASKED]";
                    }
                    else
                    {
                        MaskProperties(prop.Value, maskedFields);
                    }
                }
            }
            else if (token is JArray arr)
            {
                foreach (var item in arr)
                {
                    MaskProperties(item, maskedFields);
                }
            }
        }
    }
}
