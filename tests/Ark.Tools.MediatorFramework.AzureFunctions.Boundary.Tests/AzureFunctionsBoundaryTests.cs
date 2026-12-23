// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using AwesomeAssertions;

using System.Net;
using System.Reflection;

using Ark.Tools.MediatorFramework.AzureFunctions.Boundary.Functions;
using Ark.Tools.MediatorFramework.Messaging;

using Azure.Storage.Queues;

namespace Ark.Tools.MediatorFramework.AzureFunctions.Boundary.Tests;

[TestClass]
public sealed class AzureFunctionsBoundaryTests
{
    private static FunctionHost? _host;
    private static HttpClient? _client;

    public TestContext TestContext { get; set; } = null!;

    [ClassInitialize]
    public static async Task ClassInitialize(TestContext context)
    {
        _host = await FunctionHost.StartAsync(
            "Ark.Tools.MediatorFramework.AzureFunctions.Boundary.TestHost",
            Environment.GetEnvironmentVariable("ARK_AZF_FUNCTION_APP_DIR"),
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["BoundaryMessaging"] = "UseDevelopmentStorage=true"
            },
            waitUntilReady: true,
            context.CancellationToken).ConfigureAwait(false);
        _client = new HttpClient { BaseAddress = _host.BaseAddress };
    }

    [ClassCleanup]
    public static async Task ClassCleanup()
    {
        _client?.Dispose();
        if (_host is not null)
            await _host.DisposeAsync().ConfigureAwait(false);
    }

    [TestMethod]
    [TestCategory("AzureFunctionsBoundary")]
    public async Task HealthEndpointIsDiscoveredByCoreTools()
    {
        using var response = await _client!.GetAsync(
            new Uri("healthCheck", UriKind.Relative),
            TestContext.CancellationToken).ConfigureAwait(false);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
    }

    [TestMethod]
    [TestCategory("AzureFunctionsBoundary")]
    public async Task MalformedQueueDeliveryIsMovedAndHostAcceptsManualDelete()
    {
        const string connectionString = "UseDevelopmentStorage=true";
        const string queueName = "boundary-messaging";
        var service = new QueueServiceClient(
            connectionString,
            new QueueClientOptions
            {
                MessageEncoding = QueueMessageEncoding.None
            });
        var source = service.GetQueueClient(queueName);
        var poison = service.GetQueueClient(queueName + "-poison");
        await source.DeleteIfExistsAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await poison.DeleteIfExistsAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await source.CreateIfNotExistsAsync(cancellationToken: TestContext.CancellationToken)
            .ConfigureAwait(false);
        await poison.CreateIfNotExistsAsync(cancellationToken: TestContext.CancellationToken)
            .ConfigureAwait(false);

        try
        {
            await source.SendMessageAsync(
                BinaryData.FromString("malformed"),
                cancellationToken: TestContext.CancellationToken).ConfigureAwait(false);
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            Azure.Storage.Queues.Models.QueueMessage? moved = null;
            while (moved is null && DateTimeOffset.UtcNow < deadline)
            {
                moved = (await poison.ReceiveMessageAsync(
                    cancellationToken: TestContext.CancellationToken).ConfigureAwait(false)).Value;
                if (moved is null)
                    await Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.CancellationToken)
                        .ConfigureAwait(false);
            }

            moved.Should().NotBeNull();
            var envelope = StorageQueueEnvelopeCodec.Decode(moved!.Body);
            envelope.Headers[StorageQueuePoisonHeaders.Reason]
                .Should().Be(nameof(MessagingFailFastReason.MalformedHeaders));
            var deletionDeadline = DateTimeOffset.UtcNow.AddSeconds(10);
            var properties = await source.GetPropertiesAsync(TestContext.CancellationToken)
                .ConfigureAwait(false);
            while (properties.Value.ApproximateMessagesCount != 0
                && DateTimeOffset.UtcNow < deletionDeadline)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.CancellationToken)
                    .ConfigureAwait(false);
                properties = await source.GetPropertiesAsync(TestContext.CancellationToken)
                    .ConfigureAwait(false);
            }
            properties.Value.ApproximateMessagesCount.Should().Be(0);
        }
        finally
        {
            await source.DeleteIfExistsAsync(CancellationToken.None).ConfigureAwait(false);
            await poison.DeleteIfExistsAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    [TestMethod]
    [TestCategory("AzureFunctionsBoundary")]
    public async Task AnonymousEndpointIsReachableWithoutCredentials()
    {
        using var response = await _client!.GetAsync(
            new Uri("api/v1/ping", UriKind.Relative),
            TestContext.CancellationToken).ConfigureAwait(false);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync(TestContext.CancellationToken).ConfigureAwait(false);
        body.Should().Contain("pong");
    }

    [TestMethod]
    [TestCategory("AzureFunctionsBoundary")]
    public async Task UnauthenticatedRequestIsChallenged()
    {
        using var response = await _client!.GetAsync(
            new Uri($"api/v1/echo/{Guid.NewGuid()}", UriKind.Relative),
            TestContext.CancellationToken).ConfigureAwait(false);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [TestMethod]
    [TestCategory("AzureFunctionsBoundary")]
    public async Task RouteAndQueryValuesAreBoundIntoTheContract()
    {
        var id = Guid.NewGuid();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"api/v1/echo/{id}?Message=hello&Count=3", UriKind.Relative));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", JwtTokenBuilder.Build("boundary-user"));

        using var response = await _client!.SendAsync(request, TestContext.CancellationToken).ConfigureAwait(false);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
        var body = await response.Content.ReadAsStringAsync(TestContext.CancellationToken).ConfigureAwait(false);
        body.Should().Contain(id.ToString()).And.Contain("hello").And.Contain("3");
    }

    [TestMethod]
    [TestCategory("AzureFunctionsBoundary")]
    public async Task RepeatedQueryValuesAreBoundIntoAnArray()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"api/v1/echo/{Guid.NewGuid()}?Count=1&Scores=4&Scores=7", UriKind.Relative));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", JwtTokenBuilder.Build("boundary-user"));

        using var response = await _client!.SendAsync(request, TestContext.CancellationToken).ConfigureAwait(false);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync(TestContext.CancellationToken).ConfigureAwait(false);
        using var json = System.Text.Json.JsonDocument.Parse(body);
        var scores = json.RootElement.EnumerateObject()
            .Single(static property => string.Equals(property.Name, "Scores", StringComparison.OrdinalIgnoreCase)).Value;
        scores.EnumerateArray().Select(static score => score.GetInt32()).Should().Equal(4, 7);
    }

    [TestMethod]
    [TestCategory("AzureFunctionsBoundary")]
    [DataRow("Monday")]
    [DataRow("Someday")]
    public async Task EvolvableEnumQueryValueIsBound(string day)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"api/v1/echo/{Guid.NewGuid()}?Count=1&Day={day}", UriKind.Relative));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", JwtTokenBuilder.Build("boundary-user"));

        using var response = await _client!.SendAsync(request, TestContext.CancellationToken).ConfigureAwait(false);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync(TestContext.CancellationToken).ConfigureAwait(false);
        using var json = System.Text.Json.JsonDocument.Parse(body);
        json.RootElement.EnumerateObject()
            .Single(static property => string.Equals(property.Name, "Day", StringComparison.OrdinalIgnoreCase)).Value
            .GetString().Should().Be(day);
    }

    [TestMethod]
    [TestCategory("AzureFunctionsBoundary")]
    public async Task MalformedArrayElementProducesProblemDetails()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"api/v1/echo/{Guid.NewGuid()}?Count=1&Scores=4&Scores=x", UriKind.Relative));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", JwtTokenBuilder.Build("boundary-user"));

        using var response = await _client!.SendAsync(request, TestContext.CancellationToken).ConfigureAwait(false);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        var body = await response.Content.ReadAsStringAsync(TestContext.CancellationToken).ConfigureAwait(false);
        body.Should().Contain("BINDING_FAILURE").And.Contain("Scores");
    }

    [TestMethod]
    [TestCategory("AzureFunctionsBoundary")]
    public async Task JsonBodyIsBoundIntoTheRecordContract()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("api/v1/echo", UriKind.Relative))
        {
            Content = new StringContent("""{"Message":"from-body"}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", JwtTokenBuilder.Build("boundary-user"));

        using var response = await _client!.SendAsync(request, TestContext.CancellationToken).ConfigureAwait(false);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync(TestContext.CancellationToken).ConfigureAwait(false);
        body.Should().Contain("from-body");
    }

    [TestMethod]
    [TestCategory("AzureFunctionsBoundary")]
    public async Task ValidationFailureProducesProblemDetails()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"api/v1/echo/{Guid.NewGuid()}?Count=0", UriKind.Relative));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", JwtTokenBuilder.Build("boundary-user"));

        using var response = await _client!.SendAsync(request, TestContext.CancellationToken).ConfigureAwait(false);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        var body = await response.Content.ReadAsStringAsync(TestContext.CancellationToken).ConfigureAwait(false);
        body.Should().Contain("Count");
    }

    [TestMethod]
    [TestCategory("AzureFunctionsBoundary")]
    public async Task MissingRequiredQueryValueProducesProblemDetails()
    {
        // As in Minimal API, an absent non-nullable query value is a missing required parameter, whatever its initializer.
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"api/v1/echo/{Guid.NewGuid()}?Message=hello", UriKind.Relative));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", JwtTokenBuilder.Build("boundary-user"));

        using var response = await _client!.SendAsync(request, TestContext.CancellationToken).ConfigureAwait(false);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        var body = await response.Content.ReadAsStringAsync(TestContext.CancellationToken).ConfigureAwait(false);
        body.Should().Contain("BINDING_FAILURE").And.Contain("Count");
    }

    [TestMethod]
    [TestCategory("AzureFunctionsBoundary")]
    public async Task BindingFailureProducesProblemDetails()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"api/v1/echo/{Guid.NewGuid()}?Count=not-a-number", UriKind.Relative));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", JwtTokenBuilder.Build("boundary-user"));

        using var response = await _client!.SendAsync(request, TestContext.CancellationToken).ConfigureAwait(false);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        var body = await response.Content.ReadAsStringAsync(TestContext.CancellationToken).ConfigureAwait(false);
        body.Should().Contain("BINDING_FAILURE");
    }

    [TestMethod]
    [TestCategory("AzureFunctionsBoundary")]
    public async Task InvalidJsonBodyProducesProblemDetails()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("api/v1/echo", UriKind.Relative))
        {
            Content = new StringContent("{not-json", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", JwtTokenBuilder.Build("boundary-user"));

        using var response = await _client!.SendAsync(request, TestContext.CancellationToken).ConfigureAwait(false);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
    }

    [TestMethod]
    [TestCategory("AzureFunctionsBoundary")]
    public async Task StreamingDeliversFirstItemBeforeProducerCompletes()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("api/v1/stream", UriKind.Relative));
        using var response = await _client!.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, TestContext.CancellationToken).ConfigureAwait(false);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var stream = await response.Content.ReadAsStreamAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            // The producer is blocked after the first item: reading "[0" proves the first
            // item is flushed to the client before the handler completes (AZD-06 evidence).
            var buffer = new byte[2];
            await stream.ReadExactlyAsync(buffer, TestContext.CancellationToken).ConfigureAwait(false);
            Encoding.UTF8.GetString(buffer).Should().Be("[0");

            using var releaseContent = new StringContent("{}", Encoding.UTF8, "application/json");
            using var release = await _client.PostAsync(
                new Uri("api/v1/stream/release", UriKind.Relative),
                releaseContent,
                TestContext.CancellationToken).ConfigureAwait(false);
            release.StatusCode.Should().Be(HttpStatusCode.OK);

            using var reader = new StreamReader(stream);
            (await reader.ReadToEndAsync(TestContext.CancellationToken).ConfigureAwait(false)).Should().Be(",1,2]");
        }
    }

    [TestMethod]
    [TestCategory("AzureFunctionsBoundary")]
    public async Task ClientDisconnectCancelsStreamingHandler()
    {
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("api/v1/stream/forever", UriKind.Relative));
            using var response = await _client!.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            response.StatusCode.Should().Be(HttpStatusCode.OK);

            var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                var buffer = new byte[2];
                await stream.ReadExactlyAsync(buffer, cts.Token).ConfigureAwait(false);
                await cts.CancelAsync().ConfigureAwait(false);
            }
        }

        // Poll the host until the handler observes the cancellation (AZD-06 evidence).
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            using var state = await _client!.GetAsync(
                new Uri("api/v1/stream/state", UriKind.Relative), TestContext.CancellationToken).ConfigureAwait(false);
            var body = await state.Content.ReadAsStringAsync(TestContext.CancellationToken).ConfigureAwait(false);
            if (body.Contains("\"count\":1", StringComparison.OrdinalIgnoreCase))
                break;
            DateTimeOffset.UtcNow.Should().BeBefore(deadline, "the streaming handler must observe client-disconnect cancellation");
            await Task.Delay(TimeSpan.FromMilliseconds(200), TestContext.CancellationToken).ConfigureAwait(false);
        }
    }

    [TestMethod]
    [TestCategory("AzureFunctionsBoundary")]
    public async Task ETagPreconditionBindsAndResponseEmitsETagHeader()
    {
        var id = Guid.NewGuid();
        using var request = new HttpRequestMessage(HttpMethod.Put, new Uri($"api/v1/versioned/{id}", UriKind.Relative))
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        request.Headers.IfMatch.Add(new System.Net.Http.Headers.EntityTagHeaderValue("\"v1\""));

        using var response = await _client!.SendAsync(request, TestContext.CancellationToken).ConfigureAwait(false);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.ETag!.Tag.Should().Be("\"v2\"");
        var body = await response.Content.ReadAsStringAsync(TestContext.CancellationToken).ConfigureAwait(false);
        body.Should().ContainEquivalentOf("\"receivedETag\":\"v1\"");
    }

    [TestMethod]
    [TestCategory("AzureFunctionsBoundary")]
    public async Task AttachmentUploadAndDownloadRoundtrip()
    {
        using var content = new MultipartFormDataContent("boundary-test");
        using var file = new ByteArrayContent(Encoding.UTF8.GetBytes("hello attachment"));
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain");
        content.Add(file, "file", "../notes.txt");

        using var upload = await _client!.PostAsync(
            new Uri("api/v1/files", UriKind.Relative), content, TestContext.CancellationToken).ConfigureAwait(false);

        upload.StatusCode.Should().Be(HttpStatusCode.OK);
        var uploadBody = await upload.Content.ReadAsStringAsync(TestContext.CancellationToken).ConfigureAwait(false);
        uploadBody.Should().ContainEquivalentOf("\"message\":\"notes.txt\"", "the attachment name must be sanitized");
        uploadBody.Should().ContainEquivalentOf("\"count\":16");

        using var download = await _client.GetAsync(
            new Uri("api/v1/files/report.txt", UriKind.Relative), TestContext.CancellationToken).ConfigureAwait(false);

        download.StatusCode.Should().Be(HttpStatusCode.OK);
        download.Content.Headers.ContentType?.MediaType.Should().Be("text/plain");
        download.Content.Headers.ContentDisposition?.FileName.Should().Be("report.txt");
        (await download.Content.ReadAsStringAsync(TestContext.CancellationToken).ConfigureAwait(false))
            .Should().Be("file:report.txt");
    }

    [TestMethod]
    [TestCategory("AzureFunctionsBoundary")]
    public async Task AttachmentUploadRejectsDisallowedContentType()
    {
        using var content = new MultipartFormDataContent("boundary-test");
        using var file = new ByteArrayContent([1, 2, 3]);
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", "payload.bin");

        using var response = await _client!.PostAsync(
            new Uri("api/v1/files", UriKind.Relative), content, TestContext.CancellationToken).ConfigureAwait(false);

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }


    [TestMethod]
    [TestCategory("AzureFunctionsBoundary")]
    public void TestHostEndpointsMatchTheParityMatrix()
    {
        var hostMarker = typeof(EchoQuery).Assembly
            .GetCustomAttributes<HttpHostAttribute>()
            .Single();
        var excluded = hostMarker.ExcludedContracts.ToHashSet(EqualityComparer<Type>.Default);
        var actual = hostMarker.ContractAssemblyMarker.Assembly
            .GetTypes()
            .Select(static type => (Type: type, Attribute: type.GetCustomAttribute<HttpEndpointAttribute>()))
            .Where(item => item.Attribute is not null && !excluded.Contains(item.Type))
            .Select(static item => new EndpointRow(
                item.Type.Name,
                item.Attribute!.Verb,
                item.Attribute.Template))
            .OrderBy(static row => row.TypeName, StringComparer.Ordinal)
            .ToArray();

        actual.Should().Equal(_expectedEndpoints.OrderBy(static row => row.TypeName, StringComparer.Ordinal));
    }

    private static readonly EndpointRow[] _expectedEndpoints =
    [
        new("DownloadFileQuery", "GET", "/api/v{version}/files/{name}"),
        new("EchoQuery", "GET", "/api/v{version}/echo/{id}"),
        new("EchoRequest", "POST", "/api/v{version}/echo"),
        new("PingQuery", "GET", "/api/v{version}/ping"),
        new("ReleaseStreamRequest", "POST", "/api/v{version}/stream/release"),
        new("StreamForeverQuery", "GET", "/api/v{version}/stream/forever"),
        new("StreamNumbersQuery", "GET", "/api/v{version}/stream"),
        new("StreamStateQuery", "GET", "/api/v{version}/stream/state"),
        new("UploadFileRequest", "POST", "/api/v{version}/files"),
        new("VersionedEchoRequest", "PUT", "/api/v{version}/versioned/{id}"),
    ];

    private sealed record EndpointRow(string TypeName, string Verb, string Route);
}
