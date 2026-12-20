// Copyright (c) Barry Dorrans. All rights reserved.
// Licensed under the MIT License.

using idunno.AtProto;

using Xunit;

namespace MaddyBot.Tests;

/// <summary>Checks stable identities used by the local account-label backfill.</summary>
public sealed class LabelBackfillTests
{
    /// <summary>Uses the same operation identity for the same account on every run.</summary>
    [Fact]
    public void CreatesStableAccountOperationIdentifier()
    {
        Did subject = new(TestRecords.AuthorDid);

        string first = LabelBackfill.CreateOperationId(subject);
        string second = LabelBackfill.CreateOperationId(subject);

        Assert.Equal(first, second);
        Assert.Equal($"maddybot:backfill:account:{subject}", first);
    }
}