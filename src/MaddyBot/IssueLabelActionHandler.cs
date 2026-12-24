// Copyright (c) Barry Dorrans. All rights reserved.
// Licensed under the MIT License.

using System.Net;
using System.Text.Json;

using idunno.AtProto;
using idunno.AtProto.Labels;
using idunno.Bluesky.BotSdk;
using idunno.Bluesky.Labeler;
using idunno.Bluesky.Labeler.Agent;

namespace MaddyBot;

/// <summary>Contains the observable outcome of one labeler operation or receipt lookup.</summary>
/// <param name="Succeeded">Whether the protocol request succeeded.</param>
/// <param name="StatusCode">The HTTP status returned by the labeler.</param>
/// <param name="Error">The protocol error identifier, if the request was refused.</param>
/// <param name="Receipt">The durable operation receipt, when one was returned.</param>
internal sealed record LabelerOperationResult(
    bool Succeeded,
    HttpStatusCode StatusCode,
    string? Error,
    LabelerOperationReceipt? Receipt);

/// <summary>Contains the bot-facing details of a confirmed label operation.</summary>
/// <param name="OperationId">The identifier used to recover the outcome.</param>
/// <param name="Sequence">The published stream sequence, or <see langword="null"/> for a no-op.</param>
internal sealed record LabelerOperationReceipt(string OperationId, long? Sequence);

/// <summary>Creates borrowed labeler clients using the bot runtime's protected, accounted agent.</summary>
internal interface ILabelerClientFactory
{
    /// <summary>Creates a client for one labeler service without taking ownership of the bot agent.</summary>
    /// <param name="remote">The active bot transport.</param>
    /// <param name="service">The labeler's HTTPS origin.</param>
    /// <param name="issuerDid">The expected labeler issuer DID.</param>
    /// <returns>A client that borrows the runtime-owned agent.</returns>
    ILabelerClient Create(IBotActionRemote remote, Uri service, Did issuerDid);
}

/// <summary>Exposes only the remote label operations needed by the durable handler.</summary>
internal interface ILabelerClient : IDisposable
{
    /// <summary>Reads one page of labels published for an account by the configured labeler.</summary>
    /// <param name="account">The account DID.</param>
    /// <param name="cursor">The continuation from the previous page, if any.</param>
    /// <param name="cancellationToken">The operation cancellation token.</param>
    /// <returns>The protocol result for the label lookup.</returns>
    Task<AtProtoHttpResult<PagedReadOnlyCollection<Label>>> GetAccountLabelsAsync(
        Did account,
        string? cursor,
        CancellationToken cancellationToken);

    /// <summary>Reads a saved operation receipt to reconcile an uncertain write.</summary>
    /// <param name="operationId">The original stable operation identifier.</param>
    /// <param name="cancellationToken">The operation cancellation token.</param>
    /// <returns>The protocol result for the receipt lookup.</returns>
    Task<LabelerOperationResult> GetReceiptAsync(
        string operationId,
        CancellationToken cancellationToken);

    /// <summary>Issues the saved label intent using its stable operation identifier.</summary>
    /// <param name="operationId">The original stable operation identifier.</param>
    /// <param name="target">The account or exact post version to label.</param>
    /// <param name="value">The declared label value.</param>
    /// <param name="reason">The saved audit reason.</param>
    /// <param name="cancellationToken">The operation cancellation token.</param>
    /// <returns>The protocol result for label issuance.</returns>
    Task<LabelerOperationResult> IssueLabelAsync(
        string operationId,
        LabelTarget target,
        string value,
        string reason,
        CancellationToken cancellationToken);
}

/// <summary>Creates borrowed <see cref="LabelerAgent"/> instances for the bot's durable label actions.</summary>
internal sealed class LabelerClientFactory : ILabelerClientFactory
{
    private const string ReceiptReason = "Reconcile a saved MaddyBot label operation.";

    /// <inheritdoc/>
    public ILabelerClient Create(IBotActionRemote remote, Uri service, Did issuerDid)
    {
        LabelerAgent agent = LabelerAgentBuilder.Create()
            .WithLabelerService(service, issuerDid)
            .WithAccountAgent(remote.Agent)
            .Build();

        return new LabelerClient(agent);
    }

    /// <summary>Adapts the SDK client to the small interface used by action handlers and tests.</summary>
    /// <param name="agent">The client that borrows the runtime-owned agent.</param>
    private sealed class LabelerClient(LabelerAgent agent) : ILabelerClient
    {
        /// <inheritdoc/>
        public Task<AtProtoHttpResult<PagedReadOnlyCollection<Label>>> GetAccountLabelsAsync(
            Did account,
            string? cursor,
            CancellationToken cancellationToken) =>
            agent.GetAppliedLabels(account, cursor: cursor, cancellationToken: cancellationToken);

        /// <inheritdoc/>
        public async Task<LabelerOperationResult> GetReceiptAsync(
            string operationId,
            CancellationToken cancellationToken) =>
            ToOperationResult(await agent.GetLabelOperationReceipt(
                operationId,
                reason: ReceiptReason,
                cancellationToken: cancellationToken));

        /// <inheritdoc/>
        public async Task<LabelerOperationResult> IssueLabelAsync(
            string operationId,
            LabelTarget target,
            string value,
            string reason,
            CancellationToken cancellationToken) =>
            ToOperationResult(await agent.IssueLabel(
                operationId,
                target,
                value,
                reason,
                expiresAt: null,
                cancellationToken: cancellationToken));

        /// <inheritdoc/>
        public void Dispose() => agent.Dispose();

        /// <summary>Copies the SDK response into a small bot-owned result that can be tested without fabricating SDK types.</summary>
        /// <param name="result">The SDK response.</param>
        /// <returns>The protocol outcome and only the receipt fields used by the bot.</returns>
        private static LabelerOperationResult ToOperationResult(AtProtoHttpResult<LabelOperationReceipt> result) =>
            new(
                result.Succeeded,
                result.StatusCode,
                result.AtErrorDetail?.Error,
                result.Result is { } receipt
                    ? new LabelerOperationReceipt(receipt.OperationId, receipt.Sequence)
                    : null);
    }
}

/// <summary>Issues or reconciles one versioned label action through the configured remote labeler.</summary>
/// <param name="options">The bot's current author exclusions.</param>
/// <param name="clients">The factory for borrowing the SDK-accounted bot agent.</param>
/// <param name="logger">The logger for host refusals and transport failures.</param>
internal sealed class IssueLabelActionHandler(
    BotOptions options,
    ILabelerClientFactory clients,
    ILogger<IssueLabelActionHandler> logger) : IBotActionHandler
{
    // Target refusals that cannot succeed if the unchanged saved intent is retried.
    // TargetResolutionFailed is deliberately absent: hosts also use it for temporary
    // DID, PLC or PDS failures. Request and access refusals such as InvalidRequest
    // and Forbidden also keep retrying, because an operator can often fix them.
    // TargetAccountUnavailable covers deactivated, suspended or taken-down accounts;
    // the sample closes those rather than waiting indefinitely. Add new terminal host
    // codes here.
    private static readonly HashSet<string> s_permanentIssuanceErrors = new(StringComparer.Ordinal)
    {
        "TargetNotFound",
        "CidMismatch",
        "TargetAccountDeleted",
        "TargetAccountUnavailable",
    };

    /// <inheritdoc/>
    public string Kind => "issue-label";

    /// <inheritdoc/>
    public int PayloadVersion => 1;

    /// <inheritdoc/>
    public void Validate(BotAction action)
    {
        if (action.ActionKind != Kind || action.PayloadVersion != PayloadVersion)
        {
            throw new InvalidDataException("The saved label action kind or payload version is not supported.");
        }

        _ = ReadPayload(action);
    }

    /// <inheritdoc/>
    public async Task<BotActionResult?> ReconcileAsync(
        BotAction action,
        IBotActionRemote remote,
        CancellationToken cancellationToken)
    {
        (LabelActionPayload payload, bool usesLegacyOperationId) = ReadPayload(action);
        bool excluded = options.Excludes(action.SourceDid);

        if (!string.Equals(action.Status, "uncertain", StringComparison.Ordinal))
        {
            return excluded
                ? new(false, null, "excluded author")
                : await CheckAccountLabelAsync(action, remote, payload, cancellationToken);
        }

        using ILabelerClient client = CreateClient(remote, payload);
        LabelerOperationResult result;

        try
        {
            result = await client.GetReceiptAsync(payload.OperationId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsRemoteFailure(exception))
        {
            LogRemoteFailure(action, exception);
            throw new RemoteFailureException("The label operation receipt could not be checked.", exception);
        }

        if (result.Succeeded &&
            result.Receipt is { } receipt &&
            string.Equals(receipt.OperationId, payload.OperationId, StringComparison.Ordinal))
        {
            if (!usesLegacyOperationId)
            {
                return ToResult(receipt);
            }

            // Legacy receipts identify the operation but not the source post version. Let
            // the runtime retry the unchanged request so the host can compare the full intent.
            if (!excluded && !action.TargetDeleted)
            {
                return null;
            }

            logger.LogError(
                "The legacy label receipt for {SourceUri} cannot confirm the saved source post version, and the target no longer allows issuance.",
                action.SourceUri);
            throw new RemoteFailureException("The legacy label receipt cannot confirm the saved source post version.");
        }

        if (string.Equals(result.Error, "OperationNotFound", StringComparison.Ordinal))
        {
            return excluded
                ? new(false, null, "excluded author")
                : await CheckAccountLabelAsync(action, remote, payload, cancellationToken);
        }

        return ThrowRetryableRefusal(action, result.StatusCode, result.Error);
    }

    /// <summary>Skips issuance when the labeler already publishes the saved account label.</summary>
    /// <param name="action">The persisted action.</param>
    /// <param name="remote">The runtime-owned bot transport.</param>
    /// <param name="payload">The validated label intent.</param>
    /// <param name="cancellationToken">The operation cancellation token.</param>
    /// <returns>A not-sent result for an active matching label, or <see langword="null"/> to continue.</returns>
    private async Task<BotActionResult?> CheckAccountLabelAsync(
        BotAction action,
        IBotActionRemote remote,
        LabelActionPayload payload,
        CancellationToken cancellationToken)
    {
        if (payload.TargetKind != LabelActionTargetKind.Account || action.TargetDeleted)
        {
            return null;
        }

        ValidateIssuer(remote, payload);
        using ILabelerClient client = CreateClient(remote, payload);
        Did account = new(payload.AccountDid!);
        Did issuer = new(payload.IssuerDid);
        HashSet<string> seenCursors = new(StringComparer.Ordinal);
        string? cursor = null;

        try
        {
            do
            {
                AtProtoHttpResult<PagedReadOnlyCollection<Label>> result =
                    await client.GetAccountLabelsAsync(account, cursor, cancellationToken);
                if (!result.Succeeded)
                {
                    return ThrowRetryableRefusal(action, result.StatusCode, result.AtErrorDetail?.Error);
                }

                PagedReadOnlyCollection<Label> labels =
                    result.Result ?? throw new InvalidDataException("The account label lookup returned no page.");
                // The labeler returns the latest published state for each label, including removals and expiry.
                if (labels.Any(label =>
                    label.Source == issuer &&
                    string.Equals(label.Uri, account.Value, StringComparison.Ordinal) &&
                    label.Cid is null &&
                    string.Equals(label.Value, payload.LabelValue, StringComparison.Ordinal) &&
                    !label.IsNegationLabel &&
                    (label.ExpiresAt is null || label.ExpiresAt > DateTimeOffset.UtcNow)))
                {
                    return new(false, null, "account label already active");
                }

                cursor = labels.Cursor;
                if (cursor is not null && !seenCursors.Add(cursor))
                {
                    throw new InvalidDataException("The account label lookup repeated a continuation cursor.");
                }
            }
            while (cursor is not null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsRemoteFailure(exception))
        {
            LogRemoteFailure(action, exception);
            throw new RemoteFailureException("The account's existing labels could not be checked.", exception);
        }

        return null;
    }

    /// <inheritdoc/>
    public async Task<BotActionResult> ExecuteAsync(
        BotAction action,
        IBotActionRemote remote,
        CancellationToken cancellationToken)
    {
        (LabelActionPayload payload, _) = ReadPayload(action);
        if (options.Excludes(action.SourceDid))
        {
            return new(false, null, "excluded author");
        }

        ValidateIssuer(remote, payload);

        using ILabelerClient client = CreateClient(remote, payload);
        LabelerOperationResult result;

        try
        {
            result = await client.IssueLabelAsync(
                payload.OperationId,
                GetTarget(payload),
                payload.LabelValue,
                payload.Reason,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsRemoteFailure(exception))
        {
            LogRemoteFailure(action, exception);
            throw new RemoteFailureException("The label service did not confirm the saved operation.", exception);
        }

        if (result.Succeeded && result.Receipt is { } receipt &&
            string.Equals(receipt.OperationId, payload.OperationId, StringComparison.Ordinal))
        {
            return ToResult(receipt);
        }

        if (!result.Succeeded &&
            (int)result.StatusCode is >= 400 and < 500 &&
            result.StatusCode != HttpStatusCode.TooManyRequests &&
            result.Error is not null &&
            s_permanentIssuanceErrors.Contains(result.Error))
        {
            logger.LogError(
                "Labeler refused action {ActionKey} for {SourceUri}: HTTP {StatusCode} ({Error}); the saved action will not be retried.",
                action.ActionKey,
                action.SourceUri,
                (int)result.StatusCode,
                result.Error);

            return new(false, null, $"Labeler refused issuance: HTTP {(int)result.StatusCode} ({result.Error}).");
        }

        return ThrowRetryableRefusal(action, result.StatusCode, result.Error);
    }

    /// <summary>Deserializes and validates a queued payload without making a network request.</summary>
    /// <param name="action">The persisted action.</param>
    /// <returns>The complete label intent and whether it uses a legacy identifier that omits the source CID.</returns>
    /// <exception cref="InvalidDataException">The payload is missing, malformed, or inconsistent with its action identity.</exception>
    private static (LabelActionPayload Payload, bool UsesLegacyOperationId) ReadPayload(BotAction action)
    {
        LabelActionPayload payload;

        try
        {
            payload = JsonSerializer.Deserialize(action.RecordJson, MaddyBotJsonContext.Default.LabelActionPayload)
                ?? throw new JsonException("The payload is null.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The saved label action payload is invalid.", exception);
        }

        if (payload.Version != 1 ||
            string.IsNullOrWhiteSpace(payload.IssuerDid) ||
            !Did.TryParse(payload.IssuerDid, out _) ||
            !Uri.TryCreate(payload.Service, UriKind.Absolute, out Uri? service) ||
            service.Scheme != Uri.UriSchemeHttps ||
            service.UserInfo.Length != 0 ||
            service.AbsolutePath != "/" ||
            service.Query.Length != 0 ||
            service.Fragment.Length != 0 ||
            !BotLabelerOptions.IsValidLabelValue(payload.LabelValue) ||
            string.IsNullOrWhiteSpace(payload.Reason))
        {
            throw new InvalidDataException("The saved label action payload failed validation.");
        }

        Cid? sourceCid = null;
        bool validTarget = payload.TargetKind switch
        {
            LabelActionTargetKind.Account =>
                action.ActionKey == "account" &&
                !string.IsNullOrWhiteSpace(payload.AccountDid) &&
                string.Equals(payload.AccountDid, action.SourceDid, StringComparison.Ordinal) &&
                Did.TryParse(payload.AccountDid, out _) &&
                payload.RecordUri is null &&
                payload.RecordCid is null &&
                (payload.SourceCid is null || Cid.TryParse(payload.SourceCid, out sourceCid)),
            LabelActionTargetKind.Record =>
                action.ActionKey == "post" &&
                payload.AccountDid is null &&
                payload.SourceCid is null &&
                !string.IsNullOrWhiteSpace(payload.RecordUri) &&
                AtUri.TryParse(payload.RecordUri, out AtUri? uri) &&
                !string.IsNullOrWhiteSpace(payload.RecordCid) &&
                uri?.ToString() == action.SourceUri.ToString() &&
                Cid.TryParse(payload.RecordCid, out sourceCid),
            _ => false
        };

        if (!validTarget)
        {
            throw new InvalidDataException("The saved label action target is inconsistent with its identity.");
        }

        if (sourceCid is not null &&
            string.Equals(
            payload.OperationId,
            LabelActions.CreateOperationId(action.SourceUri, action.ActionKey, payload.LabelValue, sourceCid),
            StringComparison.Ordinal))
        {
            return (payload, false);
        }

        // Keep original keys on older queued actions: an earlier send may have reached the host.
        // Such receipts cannot confirm which version of the source post caused the decision.
        bool canUseLegacyOperationId = payload.TargetKind switch
        {
            LabelActionTargetKind.Account => sourceCid is null,
            LabelActionTargetKind.Record => sourceCid is not null,
            _ => false
        };
        if (canUseLegacyOperationId &&
            string.Equals(
                payload.OperationId,
                LabelActions.CreateOperationId(action.SourceUri, action.ActionKey, payload.LabelValue),
                StringComparison.Ordinal))
        {
            return (payload, true);
        }

        throw new InvalidDataException("The saved label operation identifier is inconsistent with its target.");
    }

    /// <summary>Creates the exact target encoded in the durable payload.</summary>
    /// <param name="payload">The validated label intent.</param>
    /// <returns>The account or CID-pinned record target.</returns>
    private static LabelTarget GetTarget(LabelActionPayload payload) =>
        payload.TargetKind switch
        {
            LabelActionTargetKind.Account => LabelTarget.Account(new Did(payload.AccountDid!)),
            LabelActionTargetKind.Record => LabelTarget.Record(
                new AtUri(payload.RecordUri!),
                new Cid(payload.RecordCid!)),
            _ => throw new InvalidDataException("The saved label action target kind is unsupported.")
        };

    /// <summary>Creates the borrowed SDK client for a validated action.</summary>
    /// <param name="remote">The runtime-owned bot transport.</param>
    /// <param name="payload">The validated label intent.</param>
    /// <returns>A disposable wrapper that does not own the bot agent.</returns>
    private ILabelerClient CreateClient(IBotActionRemote remote, LabelActionPayload payload) =>
        clients.Create(remote, new Uri(payload.Service, UriKind.Absolute), new Did(payload.IssuerDid));

    /// <summary>Checks that the bot is using the issuer saved with the label intent.</summary>
    /// <param name="remote">The authenticated bot transport.</param>
    /// <param name="payload">The validated label intent.</param>
    /// <exception cref="InvalidDataException">The authenticated DID does not match the saved issuer.</exception>
    private static void ValidateIssuer(IBotActionRemote remote, LabelActionPayload payload)
    {
        if (!string.Equals(remote.BotDid, payload.IssuerDid, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The saved label action issuer does not match the authenticated bot.");
        }
    }

    /// <summary>Converts a confirmed operation receipt into the SDK's terminal action result.</summary>
    /// <param name="receipt">The confirmed label operation receipt.</param>
    /// <returns>A successful result, including when the host reports an already-applied no-op.</returns>
    private static BotActionResult ToResult(LabelerOperationReceipt receipt) =>
        new(true, receipt.Sequence is { } sequence ? $"labeler-sequence:{sequence}" : "labeler-no-op", "label decision confirmed");

    /// <summary>Logs a retryable labeler refusal and throws the SDK's retry-classified exception.</summary>
    /// <param name="action">The durable intent being processed.</param>
    /// <param name="statusCode">The observed response status.</param>
    /// <param name="error">The protocol error identifier.</param>
    /// <returns>This method never returns.</returns>
    private BotActionResult ThrowRetryableRefusal(
        BotAction action,
        System.Net.HttpStatusCode statusCode,
        string? error)
    {
        logger.LogError(
            "Labeler refused action {ActionKey} for {SourceUri}: HTTP {StatusCode} ({Error}); the saved action will be retried.",
            action.ActionKey,
            action.SourceUri,
            (int)statusCode,
            error ?? "no protocol error");

        throw new RemoteFailureException(
            $"The labeler refused action {action.ActionKey} with HTTP {(int)statusCode} ({error ?? "unknown"}).");
    }

    /// <summary>Identifies transport and SDK request failures that can be retried without hiding programming errors.</summary>
    /// <param name="exception">The exception raised by the remote client.</param>
    /// <returns><see langword="true"/> when the exception represents a remote call failure.</returns>
    private static bool IsRemoteFailure(Exception exception) =>
        exception is HttpRequestException or TimeoutException or IOException or OperationCanceledException or
            AtProtoHttpRequestException or AuthenticationRequiredException or InvalidDataException;

    /// <summary>Logs a remote exception while preserving its stack and inner exception details.</summary>
    /// <param name="action">The durable intent being processed.</param>
    /// <param name="exception">The remote failure.</param>
    private void LogRemoteFailure(BotAction action, Exception exception) =>
        logger.LogError(
            exception,
            "Labeler call failed for action {ActionKey} and source {SourceUri}; the saved action will be retried.",
            action.ActionKey,
            action.SourceUri);
}