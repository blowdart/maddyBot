// Copyright (c) Barry Dorrans. All rights reserved.
// Licensed under the MIT License.

using idunno.AtProto;
using idunno.Bluesky;

namespace MaddyBot;

/// <summary>Adds sample-specific watch phrases and reply choices to the shared runtime configuration.</summary>
internal sealed class BotOptions : idunno.Bluesky.BotSdk.BotOptions
{
    /// <summary>Gets or sets the phrases used by this sample's normalized ordinal-ignore-case matching policy.</summary>
    public string[] WatchPhrases { get; set; } = [".NET Aspire"];
    /// <summary>Gets or sets the reply choices from which one complete durable reply is selected.</summary>
    public string[] Replies { get; set; } = ["It's just \"Aspire\" \U0001f92c"];
    /// <summary>Gets or sets the AT URI of an existing bot-owned curation list for matching authors.</summary>
    /// <value>The list's record URI, or <see langword="null"/> to omit list additions.</value>
    public string? NaughtyStepListUri { get; set; }
    /// <summary>Gets or sets author DIDs that this sample must not reply to.</summary>
    public string[] NeverReplyToDids { get; set; } = [];
    /// <summary>Gets or sets the trusted PostgreSQL root CA certificate in PEM format.</summary>
    public string? DatabaseCaCertificate { get; set; }
    /// <summary>Gets or sets the optional remote labeler settings.</summary>
    /// <value>The labeler settings, or <see langword="null"/> to keep label issuance disabled.</value>
    public BotLabelerOptions? Labeler { get; set; }

    /// <inheritdoc/>
    public override void Validate()
    {
        base.Validate();

        _ = ValidateListAndExclusions();

        if (WatchPhrases is null || WatchPhrases.Length == 0 || WatchPhrases.Any(string.IsNullOrWhiteSpace))
        {
            throw new InvalidOperationException("Bot:WatchPhrases must contain at least one nonblank phrase and no blank entries.");
        }

        if (Replies is null || Replies.Length == 0)
        {
            throw new InvalidOperationException("Bot:Replies must contain at least one reply.");
        }

        foreach (string reply in Replies)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(reply, nameof(Replies));
            _ = new Post(reply);
        }

        Labeler?.Validate();

        // Label reasons include the matched phrase, so reject phrases the labeler SDK would refuse.
        if (Labeler is not null &&
            WatchPhrases.Any(phrase =>
                System.Text.Encoding.UTF8.GetByteCount(LabelActions.CreateReason(phrase)) > LabelActions.MaxReasonBytes))
        {
            throw new InvalidOperationException(
                $"Each Bot:WatchPhrases entry must fit in a {LabelActions.MaxReasonBytes}-byte label audit reason when Bot:Labeler is configured.");
        }
    }

    /// <summary>Validates the local backfill settings without requiring replay, reply, or stored credential settings.</summary>
    /// <returns>The owned source list URI and the settings for the labeler that will receive the backfill.</returns>
    /// <exception cref="InvalidOperationException">The bot identity, source list, exclusions, or label settings are missing or invalid.</exception>
    internal (AtUri ListUri, BotLabelerOptions Labeler) ValidateBackfill()
    {
        if (!idunno.AtProto.Did.TryParse(Did, out _))
        {
            throw new InvalidOperationException("Bot:Did must be the bot account's DID.");
        }

        if (!idunno.AtProto.Handle.TryParse(Handle, out _))
        {
            throw new InvalidOperationException("Bot:Handle must be a valid Bluesky handle.");
        }

        AtUri listUri = ValidateListAndExclusions()
            ?? throw new InvalidOperationException("Bot:NaughtyStepListUri must identify the account source list for label backfill.");
        BotLabelerOptions labeler = Labeler
            ?? throw new InvalidOperationException("Bot:Labeler must be configured for label backfill.");
        labeler.Validate();

        if (!labeler.LabelAuthors)
        {
            throw new InvalidOperationException("Bot:Labeler:LabelAuthors must be enabled for account label backfill.");
        }

        return (listUri, labeler);
    }

    /// <summary>Validates the account exclusions and any configured bot-owned curation list.</summary>
    /// <returns>The parsed list URI, or <see langword="null"/> when no list is configured.</returns>
    /// <exception cref="InvalidOperationException">The list is not owned by the bot or an exclusion is not a valid DID.</exception>
    private AtUri? ValidateListAndExclusions()
    {
        AtUri? listUri = null;
        if (NaughtyStepListUri is not null &&
            (!AtUri.TryParse(NaughtyStepListUri, out listUri) ||
             listUri.Authority is not Did owner ||
             !string.Equals(owner.ToString(), Did, StringComparison.Ordinal) ||
             listUri.Collection?.ToString() != "app.bsky.graph.list" ||
             listUri.RecordKey is not { } key ||
             NaughtyStepListUri != $"at://{owner}/app.bsky.graph.list/{key}"))
        {
            throw new InvalidOperationException("Bot:NaughtyStepListUri must identify an app.bsky.graph.list record owned by Bot:Did.");
        }

        if (NeverReplyToDids is null || NeverReplyToDids.Any(did => !idunno.AtProto.Did.TryParse(did, out _)))
        {
            throw new InvalidOperationException("Every Bot:NeverReplyToDids entry must be a valid DID.");
        }

        return listUri;
    }

    /// <summary>Determines whether an author is the bot itself or an explicitly excluded author.</summary>
    /// <param name="did">The author DID to check.</param>
    /// <returns>Whether the author must be excluded from replies and labels.</returns>
    public bool Excludes(string did) =>
        string.Equals(did, Did, StringComparison.Ordinal) || NeverReplyToDids.Contains(did, StringComparer.Ordinal);
}

/// <summary>Configures optional labels issued for matching posts and their authors.</summary>
internal sealed class BotLabelerOptions
{
    /// <summary>Gets or sets the root HTTPS origin of the labeler service.</summary>
    public string Service { get; set; } = "";

    /// <summary>Gets or sets the declared label value to issue.</summary>
    public string LabelValue { get; set; } = "not-dotnet-aspire";

    /// <summary>Gets or sets a value indicating whether to label matching post authors.</summary>
    public bool LabelAuthors { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether to label matching post records.</summary>
    public bool LabelPosts { get; set; } = true;

    /// <summary>Validates the HTTPS origin and label value before workers start.</summary>
    /// <exception cref="InvalidOperationException">The service origin, label value, or enabled targets are invalid.</exception>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Service) ||
            !Uri.TryCreate(Service, UriKind.Absolute, out Uri? service) ||
            service.Scheme != Uri.UriSchemeHttps ||
            service.UserInfo.Length != 0 ||
            service.AbsolutePath != "/" ||
            service.Query.Length != 0 ||
            service.Fragment.Length != 0)
        {
            throw new InvalidOperationException("Bot:Labeler:Service must be a root HTTPS origin without credentials, query, or fragment.");
        }

        if (!IsValidLabelValue(LabelValue))
        {
            throw new InvalidOperationException("Bot:Labeler:LabelValue must contain lowercase ASCII letters and internal hyphens only, up to 128 characters.");
        }

        if (!LabelAuthors && !LabelPosts)
        {
            throw new InvalidOperationException("Bot:Labeler must enable author labels, post labels, or both.");
        }
    }

    /// <summary>Gets the validated root HTTPS origin used by action payloads.</summary>
    /// <returns>The absolute service URI.</returns>
    public Uri ServiceUri => new(Service, UriKind.Absolute);

    /// <summary>Determines whether a label value uses the protocol's lowercase ASCII and hyphen syntax.</summary>
    /// <param name="value">The value to validate.</param>
    /// <returns><see langword="true"/> when the value is valid; otherwise, <see langword="false"/>.</returns>
    internal static bool IsValidLabelValue(string? value) =>
        value is { Length: > 0 and <= 128 } &&
        value[0] != '-' &&
        value[^1] != '-' &&
        value.All(character => character is >= 'a' and <= 'z' || character == '-');
}