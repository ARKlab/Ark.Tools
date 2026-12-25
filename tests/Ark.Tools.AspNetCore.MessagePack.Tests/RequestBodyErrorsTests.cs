// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using Ark.Tools.AspNetCore.MessagePackFormatter;

using AwesomeAssertions;

using MessagePack;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

using System.Net;
using System.Net.Http.Headers;

namespace Ark.Tools.AspNetCore.MessagePack.Tests;

/// <summary>Verifies the answer of the MVC input formatters for a request body that cannot be read.</summary>
[TestClass]
public sealed class RequestBodyErrorsTests
{
    private const string _plain = "application/x-msgpack";
    private const string _lz4 = "application/x.msgpacklz4";

    private const int _defaultLimit = 64 * 1024 * 1024;

    private static readonly MessagePackFormatterFactory _factory =
        MessagePackFormatterFactory.Combine(new RejectedValueFactory(), new GenericEnumAsStringFormatterFactory(), MessagePackFormatterFactory.Default);

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(_plain)]
    [DataRow(_lz4)]
    public async Task InvalidBodyIsBadRequest(string contentType)
    {
        await using var app = await _startAsync().ConfigureAwait(false);

        // 0xc1 is the one byte that MessagePack never uses.
        var (status, body) = await _postAsync(app, "text", contentType, [0xc1]).ConfigureAwait(false);

        status.Should().Be(HttpStatusCode.BadRequest, body);
    }

    [TestMethod]
    [DataRow(_plain)]
    [DataRow(_lz4)]
    public async Task ValueRejectedByFormatterIsBadRequestWithoutInternalMessage(string contentType)
    {
        await using var app = await _startAsync().ConfigureAwait(false);

        var (status, body) = await _postAsync(app, "rejected", contentType, [0x01]).ConfigureAwait(false);

        status.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().NotContain(RejectedValueFactory.Message);
    }

    [TestMethod]
    [DataRow(_plain)]
    [DataRow(_lz4)]
    public async Task ErrorDoesNotRepeatALargeBody(string contentType)
    {
        await using var app = await _startAsync().ConfigureAwait(false);

        // The error for an unknown enum name contains the name.
        var (status, body) = await _postAsync(app, "day", contentType, _message(100_000, contentType)).ConfigureAwait(false);

        status.Should().Be(HttpStatusCode.BadRequest);
        body.Length.Should().BeLessThan(1_000);
    }

    [TestMethod]
    public async Task MissingFormatterIsNotReportedAsClientError()
    {
        // Formatters built from options accept every type, so the missing string formatter shows only on read.
        await using var app = await _startAsync(static services => services.Configure<MvcOptions>(static mvc =>
            mvc.InputFormatters.Add(new MessagePackInputFormatter(new MessagePackSerializerOptions(new RejectedValueFactory())))))
            .ConfigureAwait(false);

        var post = async () => await _postAsync(app, "text", _plain, [0x01]).ConfigureAwait(false);

        await post.Should().ThrowAsync<InvalidOperationException>().ConfigureAwait(false);
    }

    [TestMethod]
    public async Task BugInFormatterIsNotReportedAsClientError()
    {
        await using var app = await _startAsync().ConfigureAwait(false);

        var post = async () => await _postAsync(app, "rejected", _plain, [RejectedValueFactory.Bug]).ConfigureAwait(false);

        await post.Should().ThrowAsync<NullReferenceException>().ConfigureAwait(false);
    }

    [TestMethod]
    [DataRow(_plain)]
    [DataRow(_lz4)]
    public async Task TransportErrorKeepsItsOwnStatus(string contentType)
    {
        await using var app = await _startAsync(
            requestBody: static () => new FailingStream()).ConfigureAwait(false);

        var post = async () => await _postAsync(app, "text", contentType, [0x01]).ConfigureAwait(false);

        (await post.Should().ThrowAsync<BadHttpRequestException>().ConfigureAwait(false))
            .Which.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
    }

    [TestMethod]
    public async Task Lz4BodyAboveDefaultLimitIsBadRequestNamingTheLimit()
    {
        await using var app = await _startAsync().ConfigureAwait(false);

        var (status, body) = await _postAsync(app, "text", _lz4, _message(_defaultLimit + 1, _lz4)).ConfigureAwait(false);

        status.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("67108864");
    }

    [TestMethod]
    public async Task Lz4BodyAtDefaultLimitIsAccepted()
    {
        await using var app = await _startAsync().ConfigureAwait(false);

        var (status, _) = await _postAsync(app, "text", _lz4, _message(_defaultLimit, _lz4)).ConfigureAwait(false);

        status.Should().Be(HttpStatusCode.OK);
    }

    [TestMethod]
    [DataRow(_plain)]
    [DataRow(_lz4)]
    public async Task ConfiguredLimitIsUsed(string contentType)
    {
        const int limit = 100_000;
        await using var app = await _startAsync(static services => services.AddMessagePackFormatter(_factory, limit)).ConfigureAwait(false);

        var above = await _postAsync(app, "text", contentType, _message(limit + 1, contentType)).ConfigureAwait(false);
        var atLimit = await _postAsync(app, "text", contentType, _message(limit, contentType)).ConfigureAwait(false);

        above.Status.Should().Be(HttpStatusCode.BadRequest, above.Body);
        above.Body.Should().Contain("100000");
        atLimit.Status.Should().Be(HttpStatusCode.OK, atLimit.Body);
    }

    [TestMethod]
    public async Task ConfiguredLimitCanBeAboveTheDefault()
    {
        await using var app = await _startAsync(static services => services.AddMessagePackFormatter(_factory, _defaultLimit + 1)).ConfigureAwait(false);

        var (status, _) = await _postAsync(app, "text", _lz4, _message(_defaultLimit + 1, _lz4)).ConfigureAwait(false);

        status.Should().Be(HttpStatusCode.OK);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(-1)]
    public void LimitMustBePositive(int limit)
    {
        var register = () => new ServiceCollection().AddMessagePackFormatter(_factory, limit);

        register.Should().Throw<ArgumentOutOfRangeException>();
    }

    /// <summary>A string message of exactly <paramref name="size"/> bytes before compression.</summary>
    private static byte[] _message(int size, string contentType)
    {
        var headerSize = size > ushort.MaxValue ? 5 : 3;
        var options = MessagePackSerializerOptions.Default;
        return MessagePackSerializer.Serialize(
            new string('a', size - headerSize),
            contentType == _lz4 ? options.WithLz4Block() : options);
    }

    private async Task<(HttpStatusCode Status, string Body)> _postAsync(WebApplication app, string path, string contentType, byte[] body)
    {
        using var client = app.GetTestClient();
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        using var response = await client.PostAsync(new Uri(path, UriKind.Relative), content, TestContext.CancellationToken).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.CancellationToken).ConfigureAwait(false));
    }

    private async Task<WebApplication> _startAsync(
        Action<IServiceCollection>? register = null,
        Func<Stream>? requestBody = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        (register ?? (static services => services.AddMessagePackFormatter(_factory)))(builder.Services);
        builder.Services.AddControllers()
            .ConfigureApplicationPartManager(static parts =>
            {
                parts.ApplicationParts.Clear();
                parts.ApplicationParts.Add(new AssemblyPart(typeof(RequestBodyErrorsTests).Assembly));
            });

        var app = builder.Build();
        if (requestBody is not null)
        {
            app.Use(async (context, next) =>
            {
                context.Request.Body = requestBody();
                await next(context).ConfigureAwait(false);
            });
        }

        app.MapControllers();
        await app.StartAsync(TestContext.CancellationToken).ConfigureAwait(false);
        return app;
    }
}

/// <summary>Endpoints that read a MessagePack body.</summary>
[ApiController]
public sealed class BodyController : ControllerBase
{
    /// <summary>Reads a string and returns its length.</summary>
    [HttpPost("text")]
    public ActionResult<int> Text([FromBody] string value) => value.Length;

    /// <summary>Reads an enum, which has its name on the wire.</summary>
    [HttpPost("day")]
    public ActionResult<int> Day([FromBody] DayOfWeek value) => (int)value;

    /// <summary>Reads a value that its formatter always rejects.</summary>
    [HttpPost("rejected")]
    public ActionResult<bool> Rejected([FromBody] RejectedValue value) => value is not null;
}

/// <summary>A value that its formatter always rejects.</summary>
public sealed record RejectedValue;

/// <summary>Rejects each value with its own exception type, as a value object does.</summary>
internal sealed partial class RejectedValueFactory : MessagePackFormatterFactory
{
    public const string Message = "internal detail";

    /// <summary>The value on which the formatter fails with a bug of its own.</summary>
    public const byte Bug = 0x02;

    public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type)
        => type == typeof(RejectedValue) ? new Formatter<TWriteBuffer, TReadBuffer>() : null;

    private sealed class Formatter<TWriteBuffer, TReadBuffer> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, RejectedValue>
        where TWriteBuffer : struct, SerializerFoundation.IWriteBuffer, allows ref struct
        where TReadBuffer : struct, SerializerFoundation.IReadBuffer, allows ref struct
    {
        public void Initialize(MessagePackFormatterResolver resolver)
        {
        }

        public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, RejectedValue value)
            => throw new NotSupportedException();

        public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref RejectedValue value)
        {
            if (buffer.ReadInt32() == Bug)
            {
                string? missing = null;
                _ = missing!.Length;
            }

            throw new ArgumentException(Message, nameof(value));
        }
    }
}

/// <summary>Fails as Kestrel does for a body above its own size limit.</summary>
internal sealed class FailingStream() : MemoryStream(new byte[1])
{
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => throw new BadHttpRequestException("too large", StatusCodes.Status413PayloadTooLarge);
}
