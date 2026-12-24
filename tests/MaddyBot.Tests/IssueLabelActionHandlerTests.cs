// Copyright (c) Barry Dorrans. All rights reserved.
// Licensed under the MIT License.

using System.IO;
using System.Net;
using System.Text.Json;

using idunno.AtProto;
using idunno.AtProto.Labels;
using idunno.AtProto.Repo;
using idunno.Bluesky;
using idunno.Bluesky.BotSdk;
using idunno.Bluesky.Feed;
using idunno.Bluesky.Labeler;
using idunno.Bluesky.Labeler.Agent;

using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace MaddyBot.Tests;

/// <summary>Checks durable label issuance and host refusal handling without remote services.</summary>
public sealed class IssueLabelActionHandlerTests
{
    private const string RecreatedPostCid = "bafyreigwnxqttkhzha2ig4io6wwht3qiugtor4ruglceyfdbnyq53a55fa";
    private const string LegacyPostOperationId =
        "maddybot:label:aef8152ec2066e99cb90f36ec0f0b25d0d89ef8476143b8f2bd398052e82941b";

    /// <summary>Issues the saved label target through the injected client without reply preflight reads.</summary>
    [Fact]
    public async Task ExecutesLabelActionWithoutReplyTargetRead()
    {
        BotOptions options = OptionsWithLabeler();
        BotAction action = LabelAction(options, "account");
        FakeClient client = new(Success(action));
        FakeRemote remote = new();
        FakeFactory factory = new(client);
        IssueLabelActionHandler handler = new(options, factory, NullLogger<IssueLabelActionHandler>.Instance);

        handler.Validate(action);
        BotActionResult result = await handler.ExecuteAsync(action, remote, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal("labeler-sequence:42", result.RemoteReference);
        Assert.Equal(1, client.Issuances);
        Assert.Equal(0, remote.TargetReads);
        Assert.Equal("not-dotnet-aspire", client.Value);
        Assert.Equal("Matched the configured watch phrase \".NET Aspire\".", client.Reason);
        Assert.Equal(LabelTargetKind.Account, client.Target!.Kind);
        Assert.Equal(new Did(TestRecords.AuthorDid), client.Target.Repository);
        Assert.Null(client.Target.RecordUri);
        Assert.Equal(new Uri("https://labels.example.test/"), factory.Service);
        Assert.Equal(new Did(TestRecords.BotDid), factory.IssuerDid);
    }

    /// <summary>Skips issuance when a later page confirms the issuer's active account label.</summary>
    [Fact]
    public async Task SkipsAlreadyLabelledAccountAcrossPages()
    {
        BotOptions options = OptionsWithLabeler();
        BotAction action = LabelAction(options, "account");
        FakeClient client = new(Success(action));
        client.AccountLabelPages.Enqueue(LabelPage("next"));
        client.AccountLabelPages.Enqueue(LabelPage(null, AccountLabel()));
        IssueLabelActionHandler handler = new(options, new FakeFactory(client), NullLogger<IssueLabelActionHandler>.Instance);

        BotActionResult? result = await handler.ReconcileAsync(action, new FakeRemote(), CancellationToken.None);

        Assert.NotNull(result);
        Assert.False(result.Succeeded);
        Assert.Equal("account label already active", result.Reason);
        Assert.Equal([(new Did(TestRecords.AuthorDid), (string?)null), (new Did(TestRecords.AuthorDid), "next")], client.AccountLabelReads);
        Assert.Equal(0, client.Issuances);
    }

    /// <summary>Continues to issuance when published labels do not establish an active matching account label.</summary>
    [Fact]
    public async Task DoesNotSkipInactiveOrUnrelatedLabels()
    {
        BotOptions options = OptionsWithLabeler();
        BotAction action = LabelAction(options, "account");
        FakeClient client = new(Success(action));
        client.AccountLabelPages.Enqueue(LabelPage(
            null,
            AccountLabel() with { IsNegationLabel = true },
            AccountLabel() with { ExpiresAt = DateTimeOffset.UnixEpoch },
            AccountLabel() with { Source = new Did(TestRecords.AuthorDid) },
            AccountLabel() with { Value = "another-label" },
            AccountLabel() with { Uri = action.SourceUri.ToString() }));
        IssueLabelActionHandler handler = new(options, new FakeFactory(client), NullLogger<IssueLabelActionHandler>.Instance);
        FakeRemote remote = new();

        Assert.Null(await handler.ReconcileAsync(action, remote, CancellationToken.None));
        Assert.True((await handler.ExecuteAsync(action, remote, CancellationToken.None)).Succeeded);
        Assert.Single(client.AccountLabelReads);
        Assert.Equal(1, client.Issuances);
    }

    /// <summary>Retries a failed lookup instead of treating it as an unlabelled account.</summary>
    [Fact]
    public async Task RetriesAccountLabelLookupFailureWithoutIssuing()
    {
        BotOptions options = OptionsWithLabeler();
        BotAction action = LabelAction(options, "account");
        FakeClient client = new(Success(action));
        client.AccountLabelPages.Enqueue(LabelPage("next"));
        client.AccountLabelPages.Enqueue(new(null, HttpStatusCode.ServiceUnavailable, null));
        IssueLabelActionHandler handler = new(options, new FakeFactory(client), NullLogger<IssueLabelActionHandler>.Instance);

        await Assert.ThrowsAsync<RemoteFailureException>(() =>
            handler.ReconcileAsync(action, new FakeRemote(), CancellationToken.None));

        Assert.Equal(2, client.AccountLabelReads.Count);
        Assert.Equal(0, client.Issuances);
    }

    /// <summary>Checks existing account labels only after confirming that an uncertain write has no receipt.</summary>
    [Fact]
    public async Task ChecksAlreadyLabelledAccountAfterMissingReceipt()
    {
        BotOptions options = OptionsWithLabeler();
        BotAction action = LabelAction(options, "account") with { Status = "uncertain" };
        FakeClient client = new(Success(action), Failure(HttpStatusCode.NotFound, "OperationNotFound"));
        client.AccountLabelPages.Enqueue(LabelPage(null, AccountLabel()));
        IssueLabelActionHandler handler = new(options, new FakeFactory(client), NullLogger<IssueLabelActionHandler>.Instance);

        BotActionResult? result = await handler.ReconcileAsync(action, new FakeRemote(), CancellationToken.None);

        Assert.NotNull(result);
        Assert.False(result.Succeeded);
        Assert.Equal("account label already active", result.Reason);
        Assert.Single(client.AccountLabelReads);
        Assert.Equal(0, client.Issuances);
    }

    /// <summary>Retries host refusals through the runtime's durable backoff path.</summary>
    [Fact]
    public async Task RetriesHostRefusal()
    {
        BotOptions options = OptionsWithLabeler();
        BotAction action = LabelAction(options, "post");
        FakeClient client = new(Failure(HttpStatusCode.Forbidden));
        FakeRemote remote = new();
        IssueLabelActionHandler handler = new(
            options,
            new FakeFactory(client),
            NullLogger<IssueLabelActionHandler>.Instance);

        Assert.Null(await handler.ReconcileAsync(action, remote, CancellationToken.None));
        await Assert.ThrowsAsync<RemoteFailureException>(() =>
            handler.ExecuteAsync(action, remote, CancellationToken.None));

        Assert.Empty(client.AccountLabelReads);
        Assert.Equal(1, client.Issuances);
        Assert.Equal(LabelTargetKind.Record, client.Target!.Kind);
        Assert.Equal(action.SourceUri.ToString(), client.Target.RecordUri?.ToString());
        Assert.Equal(TestRecords.CidValue, client.Target.Cid?.ToString());
        Assert.Equal(0, remote.TargetReads);
    }

    /// <summary>Completes confirmed permanent issuance refusals as not sent.</summary>
    /// <param name="statusCode">The HTTP status returned by the host.</param>
    /// <param name="error">The protocol error returned by the host.</param>
    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "TargetNotFound")]
    [InlineData(HttpStatusCode.BadRequest, "CidMismatch")]
    [InlineData(HttpStatusCode.BadRequest, "TargetAccountDeleted")]
    [InlineData(HttpStatusCode.BadRequest, "TargetAccountUnavailable")]
    public async Task CompletesPermanentIssuanceRefusalAsNotSent(HttpStatusCode statusCode, string error)
    {
        BotOptions options = OptionsWithLabeler();
        BotAction action = LabelAction(options, "post");
        FakeClient client = new(Failure(statusCode, error));
        IssueLabelActionHandler handler = new(
            options,
            new FakeFactory(client),
            NullLogger<IssueLabelActionHandler>.Instance);

        BotActionResult result = await handler.ExecuteAsync(action, new FakeRemote(), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Null(result.RemoteReference);
        Assert.Contains(error, result.Reason);
    }

    /// <summary>Retries transient and unclassified issuance refusals.</summary>
    /// <param name="statusCode">The HTTP status returned by the host.</param>
    /// <param name="error">The protocol error returned by the host.</param>
    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "TargetResolutionFailed")]
    [InlineData(HttpStatusCode.BadRequest, "InvalidRequest")]
    [InlineData(HttpStatusCode.Forbidden, "Forbidden")]
    [InlineData(HttpStatusCode.BadRequest, "SomeFutureError")]
    [InlineData(HttpStatusCode.Conflict, "IdempotencyConflict")]
    [InlineData(HttpStatusCode.TooManyRequests, "RateLimitExceeded")]
    [InlineData(HttpStatusCode.TooManyRequests, "Forbidden")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "TargetNotFound")]
    public async Task RetriesTransientOrUnclassifiedIssuanceRefusal(HttpStatusCode statusCode, string error)
    {
        BotOptions options = OptionsWithLabeler();
        BotAction action = LabelAction(options, "account");
        FakeClient client = new(Failure(statusCode, error));
        IssueLabelActionHandler handler = new(
            options,
            new FakeFactory(client),
            NullLogger<IssueLabelActionHandler>.Instance);

        await Assert.ThrowsAsync<RemoteFailureException>(() =>
            handler.ExecuteAsync(action, new FakeRemote(), CancellationToken.None));

        Assert.Equal(1, client.Issuances);
    }

    /// <summary>Keeps an operation uncertain when a refusal prevents reading its receipt.</summary>
    /// <param name="statusCode">The HTTP status returned by the receipt lookup.</param>
    /// <param name="error">The protocol error returned by the receipt lookup.</param>
    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "TargetNotFound")]
    [InlineData(HttpStatusCode.BadRequest, "TargetAccountDeleted")]
    [InlineData(HttpStatusCode.BadRequest, "TargetAccountUnavailable")]
    public async Task ReceiptRefusalDoesNotCompleteUncertainLabel(HttpStatusCode statusCode, string error)
    {
        BotOptions options = OptionsWithLabeler();
        BotAction action = LabelAction(options, "post") with { Status = "uncertain" };
        FakeClient client = new(Success(action), Failure(statusCode, error));
        IssueLabelActionHandler handler = new(
            options,
            new FakeFactory(client),
            NullLogger<IssueLabelActionHandler>.Instance);

        await Assert.ThrowsAsync<RemoteFailureException>(() =>
            handler.ReconcileAsync(action, new FakeRemote(), CancellationToken.None));

        Assert.Equal(0, client.Issuances);
    }

    /// <summary>Recognizes a previously accepted label before retrying an uncertain action.</summary>
    /// <param name="actionKey">The kind of label target.</param>
    [Theory]
    [InlineData("account")]
    [InlineData("post")]
    public async Task ReconcilesUncertainLabelFromReceipt(string actionKey)
    {
        BotOptions options = OptionsWithLabeler();
        BotAction action = LabelAction(options, actionKey) with { Status = "uncertain" };
        FakeClient client = new(Success(action), Success(action));
        IssueLabelActionHandler handler = new(
            options,
            new FakeFactory(client),
            NullLogger<IssueLabelActionHandler>.Instance);

        BotActionResult? result = await handler.ReconcileAsync(action, new FakeRemote(), CancellationToken.None);

        Assert.True(result!.Succeeded);
        Assert.Equal("labeler-sequence:42", result.RemoteReference);
        Assert.Empty(client.AccountLabelReads);
        Assert.Equal(0, client.Issuances);
    }

    /// <summary>Does not complete a recreated post's label from the earlier post's receipt.</summary>
    [Fact]
    public async Task RecreatedPostDoesNotReconcileFromPreviousVersionReceipt()
    {
        BotOptions options = OptionsWithLabeler();
        BotAction earlier = LabelAction(options, "post");
        BotAction recreated = LabelActions.ForRecord(
            new StrongReference(earlier.SourceUri, new Cid(RecreatedPostCid)),
            earlier.SourceSequence + 1,
            options.Did,
            ".NET Aspire",
            options.Labeler!) with
        {
            Status = "uncertain"
        };
        FakeClient client = new(Success(recreated), Success(earlier));
        IssueLabelActionHandler handler = new(
            options,
            new FakeFactory(client),
            NullLogger<IssueLabelActionHandler>.Instance);

        handler.Validate(recreated);
        await Assert.ThrowsAsync<RemoteFailureException>(() =>
            handler.ReconcileAsync(recreated, new FakeRemote(), CancellationToken.None));

        Assert.Equal(0, client.Issuances);
    }

    /// <summary>Does not complete a recreated account label from the earlier source post's receipt.</summary>
    [Fact]
    public async Task RecreatedAccountDoesNotReconcileFromPreviousVersionReceipt()
    {
        BotOptions options = OptionsWithLabeler();
        BotAction earlier = LabelAction(options, "account");
        BotAction recreated = LabelActions.ForAccount(
            new StrongReference(earlier.SourceUri, new Cid(RecreatedPostCid)),
            earlier.SourceSequence + 1,
            TestRecords.AuthorDid,
            options.Did,
            ".NET Aspire",
            options.Labeler!) with
        {
            Status = "uncertain"
        };
        FakeClient client = new(Success(recreated), Success(earlier));
        IssueLabelActionHandler handler = new(
            options,
            new FakeFactory(client),
            NullLogger<IssueLabelActionHandler>.Instance);

        handler.Validate(recreated);
        await Assert.ThrowsAsync<RemoteFailureException>(() =>
            handler.ReconcileAsync(recreated, new FakeRemote(), CancellationToken.None));

        Assert.NotEqual(
            JsonSerializer.Deserialize(
                earlier.RecordJson,
                MaddyBotJsonContext.Default.LabelActionPayload)!.OperationId,
            JsonSerializer.Deserialize(
                recreated.RecordJson,
                MaddyBotJsonContext.Default.LabelActionPayload)!.OperationId);
        Assert.Equal(0, client.Issuances);
    }

    /// <summary>Resubmits a legacy account action when its old receipt cannot identify the source version.</summary>
    [Fact]
    public async Task LegacyAccountReceiptRequiresResubmittingSavedIntent()
    {
        BotOptions options = OptionsWithLabeler();
        BotAction action = LegacyAccountAction(options);
        FakeClient client = new(Success(action), Success(action));
        IssueLabelActionHandler handler = new(
            options,
            new FakeFactory(client),
            NullLogger<IssueLabelActionHandler>.Instance);
        FakeRemote remote = new();

        handler.Validate(action);
        Assert.Null(await handler.ReconcileAsync(action, remote, CancellationToken.None));
        BotActionResult issued = await handler.ExecuteAsync(action, remote, CancellationToken.None);

        Assert.True(issued.Succeeded);
        Assert.Equal(
            JsonSerializer.Deserialize(
                action.RecordJson,
                MaddyBotJsonContext.Default.LabelActionPayload)!.OperationId,
            client.IssuedOperationId);
    }

    /// <summary>Keeps legacy account receipts uncertain when the saved action may no longer be issued.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyAccountReceiptDoesNotBypassExclusionOrDeletion(bool deleted)
    {
        BotOptions options = OptionsWithLabeler();
        BotAction action = LegacyAccountAction(options) with { TargetDeleted = deleted };
        if (!deleted)
        {
            options.NeverReplyToDids = [TestRecords.AuthorDid];
        }

        FakeClient client = new(Success(action), Success(action));
        IssueLabelActionHandler handler = new(
            options,
            new FakeFactory(client),
            NullLogger<IssueLabelActionHandler>.Instance);

        await Assert.ThrowsAsync<RemoteFailureException>(() =>
            handler.ReconcileAsync(action, new FakeRemote(), CancellationToken.None));

        Assert.Equal(0, client.Issuances);
    }

    /// <summary>Uses the unchanged saved operation when the legacy receipt cannot confirm the exact post version.</summary>
    [Fact]
    public async Task LegacyPostReceiptRequiresResubmittingSavedIntent()
    {
        BotOptions options = OptionsWithLabeler();
        BotAction action = LegacyPostAction(options);
        FakeClient client = new(Success(action), Success(action));
        IssueLabelActionHandler handler = new(
            options,
            new FakeFactory(client),
            NullLogger<IssueLabelActionHandler>.Instance);
        FakeRemote remote = new();

        handler.Validate(action);
        Assert.Null(await handler.ReconcileAsync(action, remote, CancellationToken.None));
        BotActionResult issued = await handler.ExecuteAsync(action, remote, CancellationToken.None);

        Assert.True(issued.Succeeded);
        Assert.Equal(LegacyPostOperationId, client.IssuedOperationId);
        Assert.Equal(new Cid(TestRecords.CidValue), client.Target?.Cid);
    }

    /// <summary>Keeps legacy receipts uncertain when resubmitting the saved intent is no longer allowed.</summary>
    /// <param name="deleted">Whether deletion, rather than author exclusion, prevents issuance.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyPostReceiptDoesNotBypassExclusionOrDeletion(bool deleted)
    {
        BotOptions options = OptionsWithLabeler();
        BotAction action = LegacyPostAction(options) with { TargetDeleted = deleted };
        if (!deleted)
        {
            options.NeverReplyToDids = [TestRecords.AuthorDid];
        }

        FakeClient client = new(Success(action), Success(action));
        IssueLabelActionHandler handler = new(
            options,
            new FakeFactory(client),
            NullLogger<IssueLabelActionHandler>.Instance);

        await Assert.ThrowsAsync<RemoteFailureException>(() =>
            handler.ReconcileAsync(action, new FakeRemote(), CancellationToken.None));

        Assert.Equal(0, client.Issuances);
    }

    /// <summary>Classifies an incomplete issuance receipt as a retryable remote failure.</summary>
    [Fact]
    public async Task RetriesIncompleteIssuanceReceipt()
    {
        BotOptions options = OptionsWithLabeler();
        BotAction action = LabelAction(options, "account");
        FakeClient client = new(Success(action), issueException: new InvalidDataException("incomplete receipt"));
        IssueLabelActionHandler handler = new(
            options,
            new FakeFactory(client),
            NullLogger<IssueLabelActionHandler>.Instance);

        RemoteFailureException error = await Assert.ThrowsAsync<RemoteFailureException>(() =>
            handler.ExecuteAsync(action, new FakeRemote(), CancellationToken.None));

        Assert.IsType<InvalidDataException>(error.InnerException);
        Assert.Equal(1, client.Issuances);
    }

    /// <summary>Classifies an incomplete reconciliation receipt as a retryable remote failure.</summary>
    [Fact]
    public async Task RetriesIncompleteReconciliationReceipt()
    {
        BotOptions options = OptionsWithLabeler();
        BotAction action = LabelAction(options, "account") with { Status = "uncertain" };
        FakeClient client = new(
            Success(action),
            receiptException: new InvalidDataException("incomplete receipt"));
        IssueLabelActionHandler handler = new(
            options,
            new FakeFactory(client),
            NullLogger<IssueLabelActionHandler>.Instance);

        RemoteFailureException error = await Assert.ThrowsAsync<RemoteFailureException>(() =>
            handler.ReconcileAsync(action, new FakeRemote(), CancellationToken.None));

        Assert.IsType<InvalidDataException>(error.InnerException);
        Assert.Equal(0, client.Issuances);
    }

    /// <summary>Classifies an HTTP timeout as retryable when the worker token remains active.</summary>
    [Fact]
    public async Task RetriesHttpTimeoutWithoutCancellingWorker()
    {
        BotOptions options = OptionsWithLabeler();
        BotAction action = LabelAction(options, "account");
        FakeClient client = new(Success(action), issueException: new TaskCanceledException());
        IssueLabelActionHandler handler = new(
            options,
            new FakeFactory(client),
            NullLogger<IssueLabelActionHandler>.Instance);

        await Assert.ThrowsAsync<RemoteFailureException>(() =>
            handler.ExecuteAsync(action, new FakeRemote(), CancellationToken.None));

        Assert.Equal(1, client.Issuances);
    }

    /// <summary>Preserves intentional cancellation instead of retrying it as a timeout.</summary>
    [Fact]
    public async Task PropagatesWorkerCancellation()
    {
        BotOptions options = OptionsWithLabeler();
        BotAction action = LabelAction(options, "account");
        FakeClient client = new(Success(action), issueException: new TaskCanceledException());
        IssueLabelActionHandler handler = new(
            options,
            new FakeFactory(client),
            NullLogger<IssueLabelActionHandler>.Instance);
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            handler.ExecuteAsync(action, new FakeRemote(), cancellation.Token));
    }

    /// <summary>Rejects an excluded author only after a missing uncertain operation is confirmed.</summary>
    [Fact]
    public async Task RejectsExcludedAuthorAfterConfirmedMissingReceipt()
    {
        BotOptions options = OptionsWithLabeler();
        options.NeverReplyToDids = [TestRecords.AuthorDid];
        BotAction action = LabelAction(OptionsWithLabeler(), "account") with { Status = "uncertain" };
        FakeClient client = new(
            Success(action),
            new(false, HttpStatusCode.NotFound, "OperationNotFound", null));
        IssueLabelActionHandler handler = new(
            options,
            new FakeFactory(client),
            NullLogger<IssueLabelActionHandler>.Instance);

        BotActionResult? result = await handler.ReconcileAsync(action, new FakeRemote(), CancellationToken.None);

        Assert.False(result!.Succeeded);
        Assert.Equal("excluded author", result.Reason);
        Assert.Equal(0, client.Issuances);
    }

    /// <summary>Rejects excluded authors before creating a labeler client.</summary>
    [Fact]
    public async Task SkipsExcludedAuthor()
    {
        BotOptions options = OptionsWithLabeler();
        options.NeverReplyToDids = [TestRecords.AuthorDid];
        BotAction action = LabelAction(OptionsWithLabeler(), "account");
        FakeRemote remote = new();
        FakeFactory factory = new(new FakeClient(Success(action)));
        IssueLabelActionHandler handler = new(options, factory, NullLogger<IssueLabelActionHandler>.Instance);

        BotActionResult result = await handler.ExecuteAsync(action, remote, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(0, factory.Creations);
    }

    /// <summary>Creates the configured labeler options used by focused handler cases.</summary>
    /// <returns>A valid test configuration.</returns>
    private static BotOptions OptionsWithLabeler()
    {
        BotOptions options = TestRecords.Options();
        options.Labeler = new BotLabelerOptions
        {
            Service = "https://labels.example.test"
        };
        options.Validate();

        return options;
    }

    /// <summary>Builds one durable label action from the same matching policy used by the reader.</summary>
    /// <param name="options">The bot settings that own the label action.</param>
    /// <param name="actionKey">The label target key.</param>
    /// <returns>The matching account or record label action.</returns>
    private static BotAction LabelAction(BotOptions options, string actionKey) =>
        new MaddyReplyPolicy(options, NullLogger<MaddyReplyPolicy>.Instance)
            .Evaluate(TestRecords.Event(), TestRecords.Start)
            .Single(action => action.ActionKind == "issue-label" && action.ActionKey == actionKey);

    /// <summary>Creates an uncertain account label using the identifier saved before account IDs included the CID.</summary>
    /// <param name="options">The bot settings that own the label action.</param>
    /// <returns>The persisted legacy intent.</returns>
    private static BotAction LegacyAccountAction(BotOptions options)
    {
        BotAction action = LabelAction(options, "account");
        LabelActionPayload payload = JsonSerializer.Deserialize(
            action.RecordJson,
            MaddyBotJsonContext.Default.LabelActionPayload)!;

        return action with
        {
            Status = "uncertain",
            RecordJson = JsonSerializer.Serialize(
                payload with
                {
                    OperationId = LabelActions.CreateOperationId(action.SourceUri, action.ActionKey, payload.LabelValue),
                    SourceCid = null
                },
                MaddyBotJsonContext.Default.LabelActionPayload)
        };
    }

    /// <summary>Creates an uncertain post label using the identifier saved before post IDs included the CID.</summary>
    /// <param name="options">The bot settings that own the label action.</param>
    /// <returns>The persisted legacy intent.</returns>
    private static BotAction LegacyPostAction(BotOptions options)
    {
        BotAction action = LabelAction(options, "post");
        LabelActionPayload payload = JsonSerializer.Deserialize(
            action.RecordJson,
            MaddyBotJsonContext.Default.LabelActionPayload)!;

        return action with
        {
            Status = "uncertain",
            RecordJson = JsonSerializer.Serialize(
                payload with { OperationId = LegacyPostOperationId },
                MaddyBotJsonContext.Default.LabelActionPayload)
        };
    }

    /// <summary>Creates a successful remote result for the specified durable action.</summary>
    /// <param name="action">The action whose operation identifier is acknowledged.</param>
    /// <returns>A success response with a confirmed receipt.</returns>
    private static LabelerOperationResult Success(BotAction action) =>
        new(
            true,
            HttpStatusCode.OK,
            null,
            new LabelerOperationReceipt(
                JsonSerializer.Deserialize(
                    action.RecordJson,
                    MaddyBotJsonContext.Default.LabelActionPayload)!.OperationId,
                42));

    /// <summary>Creates a refusal result from the labeler host.</summary>
    /// <param name="statusCode">The HTTP status returned by the host.</param>
    /// <returns>A failed protocol response without a receipt.</returns>
    private static LabelerOperationResult Failure(HttpStatusCode statusCode, string? error = null) =>
        new(false, statusCode, error, null);

    /// <summary>Creates an active label from the configured issuer for the test account.</summary>
    /// <returns>A published account label.</returns>
    private static Label AccountLabel() =>
        new(1, new Did(TestRecords.BotDid), TestRecords.AuthorDid, null, "not-dotnet-aspire", false, TestRecords.Start, null);

    /// <summary>Creates a successful label lookup page.</summary>
    /// <param name="cursor">The continuation cursor, if any.</param>
    /// <param name="labels">The labels returned in the page.</param>
    /// <returns>A successful lookup result.</returns>
    private static AtProtoHttpResult<PagedReadOnlyCollection<Label>> LabelPage(string? cursor, params Label[] labels) =>
        new(new PagedReadOnlyCollection<Label>(labels, cursor), HttpStatusCode.OK, null);

    /// <summary>Records label requests and returns the predetermined protocol result.</summary>
    private sealed class FakeClient(
        LabelerOperationResult issueResult,
        LabelerOperationResult? receiptResult = null,
        Exception? issueException = null,
        Exception? receiptException = null) : ILabelerClient
    {
        /// <summary>Gets the lookup results to return in order.</summary>
        public Queue<AtProtoHttpResult<PagedReadOnlyCollection<Label>>> AccountLabelPages { get; } = new();

        /// <summary>Gets the account and cursor passed to each label lookup.</summary>
        public List<(Did Account, string? Cursor)> AccountLabelReads { get; } = [];

        /// <summary>Gets the number of issuance requests.</summary>
        public int Issuances { get; private set; }

        /// <summary>Gets the operation identifier sent to the labeler.</summary>
        public string? IssuedOperationId { get; private set; }

        /// <summary>Gets the submitted label target.</summary>
        public LabelTarget? Target { get; private set; }

        /// <summary>Gets the submitted label value.</summary>
        public string? Value { get; private set; }

        /// <summary>Gets the saved audit reason.</summary>
        public string? Reason { get; private set; }

        /// <inheritdoc/>
        public Task<AtProtoHttpResult<PagedReadOnlyCollection<Label>>> GetAccountLabelsAsync(
            Did account,
            string? cursor,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AccountLabelReads.Add((account, cursor));

            return Task.FromResult(AccountLabelPages.TryDequeue(out AtProtoHttpResult<PagedReadOnlyCollection<Label>>? page)
                ? page
                : LabelPage(null));
        }

        /// <inheritdoc/>
        public Task<LabelerOperationResult> GetReceiptAsync(
            string operationId,
            CancellationToken cancellationToken)
        {
            if (receiptException is not null)
            {
                return Task.FromException<LabelerOperationResult>(receiptException);
            }

            return Task.FromResult(receiptResult ?? Failure(HttpStatusCode.NotFound));
        }

        /// <inheritdoc/>
        public Task<LabelerOperationResult> IssueLabelAsync(
            string operationId,
            LabelTarget target,
            string value,
            string reason,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Issuances++;
            IssuedOperationId = operationId;
            Target = target;
            Value = value;
            Reason = reason;

            if (issueException is not null)
            {
                return Task.FromException<LabelerOperationResult>(issueException);
            }

            return Task.FromResult(issueResult);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
        }
    }

    /// <summary>Captures the client-factory arguments without requiring an authenticated agent.</summary>
    private sealed class FakeFactory(FakeClient client) : ILabelerClientFactory
    {
        /// <summary>Gets the number of created clients.</summary>
        public int Creations { get; private set; }

        /// <summary>Gets the configured labeler origin.</summary>
        public Uri? Service { get; private set; }

        /// <summary>Gets the configured label issuer DID.</summary>
        public Did? IssuerDid { get; private set; }

        /// <inheritdoc/>
        public ILabelerClient Create(IBotActionRemote remote, Uri service, Did issuerDid)
        {
            Creations++;
            Service = service;
            IssuerDid = issuerDid;

            return client;
        }
    }

    /// <summary>Provides the bot identity and counts target reads, which labels must not require.</summary>
    private sealed class FakeRemote : IBotActionRemote
    {
        /// <summary>Gets the number of source-target reads.</summary>
        public int TargetReads { get; private set; }

        /// <inheritdoc/>
        public BlueskyAgent Agent => throw new NotSupportedException();

        /// <inheritdoc/>
        public string BotDid { get; } = TestRecords.BotDid;

        /// <inheritdoc/>
        public Task<string?> FindRecordAsync(BotAction action, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        /// <inheritdoc/>
        public Task<BotActionResult> CreateRecordAsync(BotAction action, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        /// <inheritdoc/>
        public Task<PostView?> TargetAsync(AtUri uri, CancellationToken cancellationToken)
        {
            TargetReads++;
            throw new NotSupportedException();
        }

        /// <inheritdoc/>
        public Task<bool> HasBookmarkAsync(AtUri uri, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        /// <inheritdoc/>
        public Task CreateBookmarkAsync(StrongReference subject, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        /// <inheritdoc/>
        public Task<string?> FindListMemberAsync(AtUri listUri, Did author, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}