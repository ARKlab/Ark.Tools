// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using AwesomeAssertions;

using Flurl.Http;
using Flurl.Http.Testing;

using MessagePack;

namespace Ark.Tools.Http.Tests;

/// <summary>
/// Verifies that the MessagePack Flurl helpers round-trip payloads and reuse one formatter per factory chain.
/// </summary>
[TestClass]
public sealed class MsgPackExTests
{
    private const string _url = "http://localhost/payload";

    private static readonly MessagePackFormatterFactory _factory = MessagePackFormatterFactory.Default.WithContractless();
    private static readonly MessagePackSerializerOptions _options = new(_factory);

    /// <summary>Gets or sets the MSTest context.</summary>
    public TestContext TestContext { get; set; } = null!;

    /// <summary>Verifies that a MessagePack GET deserializes the response body.</summary>
    [TestMethod]
    public async Task GetMsgPackAsync_Response_Deserializes()
    {
        var expected = new Payload { Name = "Customer A", Value = 42 };
        var bytes = MessagePackSerializer.Serialize(expected, _options);
        using var httpTest = new HttpTest();
        httpTest.RespondWith(() => new ByteArrayContent(bytes));

        var result = await _url.GetMsgPackAsync<Payload>(_factory, cancellationToken: TestContext.CancellationToken);

        result.Should().BeEquivalentTo(expected);
    }

    /// <summary>Verifies that POST and PUT serialize the body and share one formatter for the same factory chain.</summary>
    [TestMethod]
    public async Task PostAndPutMsgPackAsync_SameFactory_ReuseFormatter()
    {
        var payload = new Payload { Name = "Customer A", Value = 42 };
        byte[]? body = null;
        using var httpTest = new HttpTest();

        // The helpers dispose the request content after sending, so the body is captured while the call is in flight.
        using var post = await new FlurlRequest(_url)
            .BeforeCall(async call => body = await call.HttpRequestMessage.Content!.ReadAsByteArrayAsync(TestContext.CancellationToken).ConfigureAwait(false))
            .PostMsgPackAsync(payload, _factory, cancellationToken: TestContext.CancellationToken);
        using var put = await _url.PutMsgPackAsync(payload, _factory, cancellationToken: TestContext.CancellationToken);

        var postContent = (ObjectContent)httpTest.CallLog[0].HttpRequestMessage.Content!;
        var putContent = (ObjectContent)httpTest.CallLog[1].HttpRequestMessage.Content!;
        putContent.Formatter.Should().BeSameAs(postContent.Formatter);

        body.Should().NotBeNull();
        MessagePackSerializer.Deserialize<Payload>(body, _options)
            .Should().BeEquivalentTo(payload);
    }

    /// <summary>Verifies that the formatter declines a type its factory chain does not serve, so negotiation can fall back.</summary>
    [TestMethod]
    public void Formatter_DeclinesTypesTheChainDoesNotServe()
    {
        new MessagePackMediaTypeFormatter(MessagePackFormatterFactory.Default).CanWriteType(typeof(Payload)).Should().BeFalse();
        new MessagePackMediaTypeFormatter(_factory).CanWriteType(typeof(Payload)).Should().BeTrue();
    }

    /// <summary>MessagePack test payload.</summary>
    public sealed class Payload
    {
        /// <summary>Gets or sets the name.</summary>
        public string? Name { get; set; }

        /// <summary>Gets or sets the value.</summary>
        public int Value { get; set; }
    }
}
