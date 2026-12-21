// Copyright (c) Barry Dorrans. All rights reserved.
// Licensed under the MIT License.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using idunno.AtProto;
using idunno.AtProto.Repo;
using idunno.Bluesky.BotSdk;
using idunno.Bluesky.Labeler;

namespace MaddyBot;

/// <summary>Stores the complete, retry-stable intent for one label operation.</summary>
/// <param name="Version">The payload format version.</param>
/// <param name="OperationId">The deterministic host operation identifier.</param>
/// <param name="IssuerDid">The bot DID that is authorized to issue the label.</param>
/// <param name="Service">The labeler's HTTPS origin.</param>
/// <param name="LabelValue">The declared label value.</param>
/// <param name="Reason">The audit reason saved with the decision.</param>
/// <param name="TargetKind">The kind of subject to label.</param>
/// <param name="AccountDid">The account DID for an account target.</param>
/// <param name="RecordUri">The post URI for a record target.</param>
/// <param name="RecordCid">The exact post version for a record target.</param>
/// <param name="SourceCid">The source post version that caused an account label.</param>
internal sealed record LabelActionPayload(
    int Version,
    string OperationId,
    string IssuerDid,
    string Service,
    string LabelValue,
    string Reason,
    LabelActionTargetKind TargetKind,
    string? AccountDid,
    string? RecordUri,
    string? RecordCid,
    string? SourceCid = null);

/// <summary>Identifies whether a saved label targets an account or a post version.</summary>
internal enum LabelActionTargetKind
{
    Account,
    Record
}

/// <summary>Creates deterministic label operations for matched source posts.</summary>
internal static class LabelActions
{
    private const string Kind = "issue-label";
    private const int PayloadVersion = 1;

    /// <summary>The largest audit reason, in UTF-8 bytes, that the labeler SDK accepts.</summary>
    internal const int MaxReasonBytes = 4096;

    /// <summary>Creates the moderation audit reason for a post that matched a configured phrase.</summary>
    /// <param name="watchPhrase">The configured watch phrase the post matched.</param>
    /// <returns>The audit reason saved with the label decision.</returns>
    internal static string CreateReason(string watchPhrase) =>
        $"Matched the configured watch phrase \"{watchPhrase}\".";

    /// <summary>Builds a durable account-label action for a matched source post.</summary>
    /// <param name="source">The post URI and CID that caused the decision.</param>
    /// <param name="sequence">The source event sequence.</param>
    /// <param name="authorDid">The author's DID.</param>
    /// <param name="issuerDid">The label-issuing bot DID.</param>
    /// <param name="watchPhrase">The configured watch phrase the post matched.</param>
    /// <param name="options">The configured labeler settings.</param>
    /// <returns>A complete pending label action.</returns>
    public static BotAction ForAccount(
        StrongReference source,
        long sequence,
        string authorDid,
        string issuerDid,
        string watchPhrase,
        BotLabelerOptions options) =>
        Create(
            source,
            sequence,
            actionKey: "account",
            new LabelActionPayload(
                PayloadVersion,
                CreateOperationId(source.Uri, "account", options.LabelValue, source.Cid),
                issuerDid,
                options.Service,
                options.LabelValue,
                CreateReason(watchPhrase),
                LabelActionTargetKind.Account,
                authorDid,
                null,
                null,
                source.Cid.ToString()));

    /// <summary>Builds a durable CID-pinned post-label action for a matched source post.</summary>
    /// <param name="source">The post URI and exact CID that caused the decision.</param>
    /// <param name="sequence">The source event sequence.</param>
    /// <param name="issuerDid">The label-issuing bot DID.</param>
    /// <param name="watchPhrase">The configured watch phrase the post matched.</param>
    /// <param name="options">The configured labeler settings.</param>
    /// <returns>A complete pending label action.</returns>
    public static BotAction ForRecord(
        StrongReference source,
        long sequence,
        string issuerDid,
        string watchPhrase,
        BotLabelerOptions options) =>
        Create(
            source,
            sequence,
            actionKey: "post",
            new LabelActionPayload(
                PayloadVersion,
                CreateOperationId(source.Uri, "post", options.LabelValue, source.Cid),
                issuerDid,
                options.Service,
                options.LabelValue,
                CreateReason(watchPhrase),
                LabelActionTargetKind.Record,
                null,
                source.Uri.ToString(),
                source.Cid.ToString()));

    /// <summary>Creates a stable operation identifier for the saved label intent.</summary>
    /// <param name="sourceUri">The source post URI.</param>
    /// <param name="targetKey">The stable action key for the target kind.</param>
    /// <param name="labelValue">The configured label value.</param>
    /// <param name="sourceCid">The exact source post version for a new operation, or <see langword="null"/> for a legacy operation.</param>
    /// <returns>A bounded ASCII operation identifier.</returns>
    internal static string CreateOperationId(
        AtUri sourceUri,
        string targetKey,
        string labelValue,
        Cid? sourceCid = null)
    {
        string identity = $"{sourceUri}\n{targetKey}\n{labelValue}";
        if (sourceCid is not null)
        {
            identity += $"\n{sourceCid}";
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(identity));

        return $"maddybot:label:{Convert.ToHexStringLower(hash)}";
    }

    /// <summary>Serializes one versioned payload into the SDK's durable custom-action envelope.</summary>
    /// <param name="source">The post URI and CID that caused the decision.</param>
    /// <param name="sequence">The source event sequence.</param>
    /// <param name="actionKey">The stable identity within the source and action kind.</param>
    /// <param name="payload">The full intent saved before any network write.</param>
    /// <returns>The complete pending action.</returns>
    private static BotAction Create(
        StrongReference source,
        long sequence,
        string actionKey,
        LabelActionPayload payload) =>
        BotActions.Create(
            Kind,
            source,
            sequence,
            payload,
            MaddyBotJsonContext.Default.LabelActionPayload,
            actionKey,
            PayloadVersion);
}

/// <summary>Provides source-generated JSON metadata for durable sample action payloads.</summary>
[JsonSerializable(typeof(LabelActionPayload))]
internal partial class MaddyBotJsonContext : JsonSerializerContext;