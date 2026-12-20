// Copyright (c) Barry Dorrans. All rights reserved.
// Licensed under the MIT License.

using System.Net;
using System.Security.Cryptography;
using System.Text;

using idunno.AtProto;
using idunno.AtProto.Jetstream;
using idunno.Bluesky;
using idunno.Bluesky.Graph;
using idunno.Bluesky.Labeler;
using idunno.Bluesky.Labeler.Agent;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MaddyBot;

/// <summary>Previews or applies account labels from the configured naughty-step list without using bot storage.</summary>
internal static class LabelBackfill
{
    private const int PageSize = 100;
    private static readonly TimeSpan s_requestInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan s_maximumRetryDelay = TimeSpan.FromMinutes(5);
    private const string AuditReason = "MaddyBot local account-label backfill from the configured curation list.";

    /// <summary>Reads list members, then optionally issues retry-safe account labels using a local session.</summary>
    /// <param name="options">The configured bot, list, and labeler settings.</param>
    /// <param name="password">The one-time app password supplied through the GUI-to-process input pipe.</param>
    /// <param name="apply">A value that indicates whether to issue labels instead of previewing them.</param>
    /// <param name="logger">The logger for host refusals and remote exceptions.</param>
    /// <param name="cancellationToken">A token that cancels paging, pacing, or issuance.</param>
    /// <exception cref="InvalidOperationException">Required account, list, or label settings are missing or inconsistent.</exception>
    public static async Task RunAsync(
        BotOptions options,
        string password,
        bool apply,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        ArgumentNullException.ThrowIfNull(logger);

        (AtUri listUri, BotLabelerOptions labelerOptions) = options.ValidateBackfill();
        ServiceCollection services = new();
        services.AddAtProtoHttpClient();
        using ServiceProvider provider = services.BuildServiceProvider();
        BlueskyAgentBuilder accountBuilder = BlueskyAgentBuilder.Create();
        accountBuilder.HttpClientFactory = provider.GetRequiredService<IHttpClientFactory>();
        using BlueskyAgent account = accountBuilder.Build();
        bool loginSucceeded = (await account.Login(
            options.Handle,
            password,
            authFactorToken: null,
            service: null,
            cancellationToken)).Succeeded;

        if (!loginSucceeded || !string.Equals(account.Did?.ToString(), options.Did, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Backfill sign-in did not authenticate the configured Bot:Did.");
        }

        using LabelerAgent labeler = LabelerAgentBuilder.Create()
            .WithLabelerService(labelerOptions.ServiceUri, new Did(options.Did))
            .WithAccountAgent(account)
            .Build();

        HashSet<string> seen = new(StringComparer.Ordinal);
        int candidates = 0;
        int issued = 0;
        string? cursor = null;
        HashSet<string> cursors = new(StringComparer.Ordinal);

        do
        {
            AtProtoHttpResult<ListViewWithItems> response = await account.GetList(
                listUri,
                limit: PageSize,
                cursor,
                cancellationToken: cancellationToken);
            if (!response.Succeeded || response.Result is not { } page)
            {
                response.EnsureSucceeded();
                throw new InvalidDataException("The list response succeeded without a page.");
            }

            ValidateListPurpose(page.List.Purpose);

            foreach (ListItemView member in page)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Did subject = member.Subject.Did;
                string did = subject.ToString();

                if (!seen.Add(did) || options.Excludes(did))
                {
                    continue;
                }

                candidates++;

                if (!apply)
                {
                    Console.WriteLine(did);
                    continue;
                }

                string operationId = CreateOperationId(subject, labelerOptions.LabelValue);
                await IssueWithRetryAsync(
                    labeler,
                    operationId,
                    subject,
                    labelerOptions.LabelValue,
                    logger,
                    cancellationToken);
                issued++;

                await Task.Delay(s_requestInterval, cancellationToken);
            }

            cursor = page.Cursor;
            if (cursor is not null && !cursors.Add(cursor))
            {
                throw new InvalidDataException("The list service repeated a pagination cursor.");
            }

            if (cursor is not null)
            {
                await Task.Delay(s_requestInterval, cancellationToken);
            }
        }
        while (cursor is not null);

        Console.WriteLine(apply
            ? $"Backfill complete: {candidates} eligible accounts, {issued} labels confirmed."
            : $"Dry run complete: {candidates} eligible accounts would receive {labelerOptions.LabelValue}.");
    }

    /// <summary>Requires the configured list to be a curation list before using its members.</summary>
    /// <param name="purpose">The purpose declared by the list record.</param>
    /// <exception cref="InvalidOperationException">The list is for moderation or reference rather than curation.</exception>
    internal static void ValidateListPurpose(ListPurpose purpose)
    {
        if (purpose != ListPurpose.CurateList)
        {
            throw new InvalidOperationException("The configured naughty-step list must be a curation list.");
        }
    }

    /// <summary>Retries a stable label operation with backoff until the host confirms it.</summary>
    /// <param name="labeler">The labeler client borrowing the local authenticated account agent.</param>
    /// <param name="operationId">The deterministic identifier reused across every attempt.</param>
    /// <param name="subject">The account DID being labeled.</param>
    /// <param name="value">The declared label value.</param>
    /// <param name="logger">The logger for host refusals and remote exceptions.</param>
    /// <param name="cancellationToken">A token that cancels the request or backoff delay.</param>
    private static async Task IssueWithRetryAsync(
        LabelerAgent labeler,
        string operationId,
        Did subject,
        string value,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        TimeSpan retryDelay = s_requestInterval;

        while (true)
        {
            AtProtoHttpResult<LabelOperationReceipt> result;

            try
            {
                result = await labeler.IssueLabel(
                    operationId,
                    LabelTarget.Account(subject),
                    value,
                    AuditReason,
                    expiresAt: null,
                    cancellationToken: cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (IsRemoteFailure(exception))
            {
                logger.LogError(
                    exception,
                    "Labeler request failed for account {Subject}; retrying saved operation {OperationId}.",
                    subject,
                    operationId);

                await Task.Delay(retryDelay, cancellationToken);
                retryDelay = NextRetryDelay(retryDelay);
                continue;
            }

            if (result.Succeeded &&
                result.Result is { } receipt &&
                string.Equals(receipt.OperationId, operationId, StringComparison.Ordinal))
            {
                return;
            }

            string? error = result.AtErrorDetail?.Error;
            logger.LogError(
                "Labeler refused account {Subject}: HTTP {StatusCode} ({Error}); saved operation {OperationId}.",
                subject,
                (int)result.StatusCode,
                error ?? "no protocol error",
                operationId);

            TimeSpan delay = Max(retryDelay, GetRetryAfter(result) ?? TimeSpan.Zero);
            await Task.Delay(delay, cancellationToken);
            retryDelay = NextRetryDelay(retryDelay);
        }
    }

    /// <summary>Calculates the next capped exponential delay for an uncertain labeler response.</summary>
    /// <param name="current">The current delay.</param>
    /// <returns>The doubled delay, capped at five minutes.</returns>
    private static TimeSpan NextRetryDelay(TimeSpan current) =>
        TimeSpan.FromTicks(Math.Min(current.Ticks * 2, s_maximumRetryDelay.Ticks));

    /// <summary>Creates a stable identifier so an interrupted local backfill can safely be run again.</summary>
    /// <param name="subject">The account DID being labeled.</param>
    /// <param name="labelValue">The declared label value.</param>
    /// <returns>A bounded operation identifier for the account and label value together.</returns>
    internal static string CreateOperationId(Did subject, string labelValue)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{subject}\n{labelValue}"));

        return $"maddybot:backfill:account:{Convert.ToHexStringLower(hash)}";
    }

    /// <summary>Uses the server's explicit retry interval when it exceeds the local backoff.</summary>
    /// <param name="result">The failed labeler response.</param>
    /// <returns>The server's delay, or <see langword="null"/> when it did not provide one.</returns>
    private static TimeSpan? GetRetryAfter(AtProtoHttpResult<LabelOperationReceipt> result)
    {
        if (result.HttpResponseHeaders?.RetryAfter?.Delta is { } delta)
        {
            return delta;
        }

        if (result.HttpResponseHeaders?.RetryAfter?.Date is { } date)
        {
            TimeSpan remaining = date - DateTimeOffset.UtcNow;
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }

        return null;
    }

    /// <summary>Returns the greater of two non-negative pacing delays.</summary>
    /// <param name="left">The configured backoff.</param>
    /// <param name="right">The server-requested delay.</param>
    /// <returns>The longer delay.</returns>
    private static TimeSpan Max(TimeSpan left, TimeSpan right) => left > right ? left : right;

    /// <summary>Identifies remote failures that can safely retry the same operation identifier.</summary>
    /// <param name="exception">The exception raised by an SDK request.</param>
    /// <returns><see langword="true"/> when retrying the unchanged intent is safe.</returns>
    internal static bool IsRemoteFailure(Exception exception) =>
        exception is HttpRequestException or TimeoutException or IOException or OperationCanceledException or
            AtProtoHttpRequestException or AuthenticationRequiredException or InvalidDataException;
}