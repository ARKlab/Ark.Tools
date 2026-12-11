// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using AwesomeAssertions;

using MessagePack;

namespace Ark.MediatorFramework.Sample.Core.Web.Tests;

/// <summary>Verifies that MessagePack contracts carrying value objects round-trip through the sample factory.</summary>
[TestClass]
public sealed class MessagePackContractTests
{
    /// <summary>A streamed book carries a Vogen title and a sensitive <see cref="PersonName"/> author.</summary>
    [TestMethod]
    public void BookStreamItemRoundTripsThroughTheSampleFactory()
    {
        var options = new MessagePackSerializerOptions(
            MessagePackFormatterFactory.Combine(SampleMessagePackFormatters.Factory, MessagePackFormatterFactory.Default));
        var item = new BookStreamItem { Index = 1, Title = BookTitle.From("Book 1"), Author = PersonName.From("Author 1") };

        var read = MessagePackSerializer.Deserialize<BookStreamItem>(MessagePackSerializer.Serialize(item, options), options);

        read.Should().Be(item);
    }
}
