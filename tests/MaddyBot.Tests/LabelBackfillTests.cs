// Copyright (c) Barry Dorrans. All rights reserved.
// Licensed under the MIT License.

using idunno.AtProto;

using Xunit;

namespace MaddyBot.Tests;

/// <summary>Checks the local backfill's operation identities and configuration requirements.</summary>
public sealed class LabelBackfillTests
{
    /// <summary>Uses the same operation identity on retries, even for the longest allowed label value.</summary>
    [Fact]
    public void CreateOperationId_SameAccountAndLabel_IsStableAndBounded()
    {
        Did subject = new(TestRecords.AuthorDid);
        string value = new('a', 128);

        string first = LabelBackfill.CreateOperationId(subject, value);
        string second = LabelBackfill.CreateOperationId(subject, value);

        Assert.Equal(first, second);
        Assert.InRange(first.Length, 1, 256);
    }

    /// <summary>Uses a new operation identity when the target account or label changes.</summary>
    /// <param name="subjectDid">The DID for the new label operation.</param>
    /// <param name="labelValue">The value for the new label operation.</param>
    [Theory]
    [InlineData(TestRecords.AuthorDid, "other-label")]
    [InlineData(TestRecords.BotDid, "not-dotnet-aspire")]
    public void CreateOperationId_DifferentAccountOrLabel_DoesNotReuseReceipt(string subjectDid, string labelValue)
    {
        string original = LabelBackfill.CreateOperationId(new Did(TestRecords.AuthorDid), "not-dotnet-aspire");
        string different = LabelBackfill.CreateOperationId(new Did(subjectDid), labelValue);

        Assert.NotEqual(original, different);
    }

    /// <summary>Accepts the standalone settings without requiring the worker's credentials or reply settings.</summary>
    [Fact]
    public void ValidateBackfill_OnlyBackfillSettings_UsesConfiguredList()
    {
        BotOptions options = new()
        {
            Did = TestRecords.BotDid,
            Handle = "bot.example.test",
            NaughtyStepListUri = $"at://{TestRecords.BotDid}/app.bsky.graph.list/list",
            Labeler = new() { Service = "https://labels.example.test" },
            Replies = []
        };

        (AtUri listUri, _) = options.ValidateBackfill();

        Assert.Equal(options.NaughtyStepListUri, listUri.ToString());
    }

    /// <summary>Rejects a different account's list before its members can be labeled.</summary>
    [Fact]
    public void ValidateBackfill_ListOwnedByAnotherAccount_RejectsConfiguration()
    {
        BotOptions options = new()
        {
            Did = TestRecords.BotDid,
            Handle = "bot.example.test",
            NaughtyStepListUri = $"at://{TestRecords.AuthorDid}/app.bsky.graph.list/list",
            Labeler = new() { Service = "https://labels.example.test" }
        };

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => options.ValidateBackfill());

        Assert.Contains("owned by Bot:Did", error.Message);
    }
}