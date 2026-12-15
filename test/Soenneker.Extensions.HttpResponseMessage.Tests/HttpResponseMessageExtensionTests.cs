using System;
using System.Net;
using System.Text;
using System.Threading;
using AwesomeAssertions;
using Soenneker.Tests.Unit;

namespace Soenneker.Extensions.HttpResponseMessage.Tests;

public class HttpResponseMessageExtensionTests : UnitTest
{
    [Test]
    public async System.Threading.Tasks.ValueTask ToWithString_ReturnsResponseAndContent_ForValidJson(CancellationToken cancellationToken)
    {
        const string json = "{\"Name\":\"Test\"}";
        using var response = new System.Net.Http.HttpResponseMessage(HttpStatusCode.OK);
        response.Content = new System.Net.Http.StringContent(json, Encoding.UTF8, "application/json");

        (SampleDto? dto, string? content) = await response.ToWithString<SampleDto>(TestJsonContext.Get<SampleDto>(), cancellationToken: cancellationToken);

        dto.Should().NotBeNull();
        dto!.Name.Should().Be("Test");
        content.Should().Be(json);
    }

    [Test]
    public async System.Threading.Tasks.ValueTask ToWithString_ReturnsContentAndNullResponse_ForNonJson(CancellationToken cancellationToken)
    {
        const string payload = "not json";
        using var response = new System.Net.Http.HttpResponseMessage(HttpStatusCode.OK);
        response.Content = new System.Net.Http.StringContent(payload, Encoding.UTF8, "text/plain");

        (SampleDto? dto, string? content) = await response.ToWithString<SampleDto>(TestJsonContext.Get<SampleDto>(), cancellationToken: cancellationToken);

        dto.Should().BeNull();
        content.Should().Be(payload);
    }

    [Test]
    public async System.Threading.Tasks.ValueTask ToWithString_ReturnsContentWhenJsonInvalid(CancellationToken cancellationToken)
    {
        const string invalidJson = "{\"Name\":\"Test\"";
        using var response = new System.Net.Http.HttpResponseMessage(HttpStatusCode.OK);
        response.Content = new System.Net.Http.StringContent(invalidJson, Encoding.UTF8, "application/json");

        (SampleDto? dto, string? content) = await response.ToWithString<SampleDto>(TestJsonContext.Get<SampleDto>(), cancellationToken: cancellationToken);

        dto.Should().BeNull();
        content.Should().Be(invalidJson);
    }

    [Test]
    public async System.Threading.Tasks.ValueTask ToWithString_ReturnsEmptyString_ForNoContent(CancellationToken cancellationToken)
    {
        using var response = new System.Net.Http.HttpResponseMessage(HttpStatusCode.NoContent);
        response.Content = new System.Net.Http.StringContent(string.Empty, Encoding.UTF8, "application/json");

        (SampleDto? dto, string? content) = await response.ToWithString<SampleDto>(TestJsonContext.Get<SampleDto>(), cancellationToken: cancellationToken);

        dto.Should().BeNull();
        content.Should().BeEmpty();
    }

    [Test]
    public async System.Threading.Tasks.ValueTask To_propagates_requested_cancellation(CancellationToken cancellationToken)
    {
        using var response = new System.Net.Http.HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new System.Net.Http.StringContent("{\"Name\":\"Test\"}", Encoding.UTF8, "application/json")
        };
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.That(async () => await response.To<SampleDto>(TestJsonContext.Get<SampleDto>(), cancellationToken: cancellation.Token))
                    .Throws<OperationCanceledException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async System.Threading.Tasks.ValueTask ToFromXml_UsesReaderForBufferedAndStreamedContent(bool stream, CancellationToken cancellationToken)
    {
        using var response = new System.Net.Http.HttpResponseMessage(HttpStatusCode.OK);
        response.Content = new System.Net.Http.StringContent("<value>42</value>", Encoding.UTF8, "application/xml");
        if (stream)
            response.Content.Headers.ContentLength = null;

        int value = await response.ToFromXml(static reader =>
        {
            reader.MoveToContent();
            return reader.ReadElementContentAsInt();
        }, cancellationToken: cancellationToken);

        value.Should().Be(42);
    }

    public sealed class SampleDto
    {
        public string? Name { get; set; }
    }
}
