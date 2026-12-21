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

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async System.Threading.Tasks.ValueTask Large_json_preserves_the_entire_document(bool wrapped, CancellationToken cancellationToken)
    {
        string name = new string('x', 70000);
        byte[] data = Encoding.UTF8.GetBytes("{\"name\":\"" + name + "\"}");
        using var response = new System.Net.Http.HttpResponseMessage(HttpStatusCode.OK);
        response.Content = wrapped
            ? new System.Net.Http.StreamContent(new System.IO.MemoryStream(data))
            : new System.Net.Http.ByteArrayContent(data);

        SampleDto? parsed = await response.To(TestJsonContext.Get<SampleDto>(), cancellationToken: cancellationToken);
        parsed!.Name.Should().Be(name);
    }

    [Test]
    [Arguments(8)]
    [Arguments(2048)]
    public async System.Threading.Tasks.ValueTask Preview_omits_an_incomplete_final_utf8_sequence(int length, CancellationToken cancellationToken)
    {
        string text = new string('é', length - 1) + "!";
        byte[] bytes = Encoding.UTF8.GetBytes(text + "\U0001F680");
        using var response = new System.Net.Http.HttpResponseMessage(HttpStatusCode.OK);
        response.Content = new System.Net.Http.ByteArrayContent(bytes, 0, bytes.Length - 1);

        var logger = new PreviewLogger();
        await response.LogResponse(logger, cancellationToken);

        logger.Message.Should().Be(text);
    }

    [Test]
    public async System.Threading.Tasks.ValueTask Preview_stops_before_a_surrogate_pair_that_would_cross_the_limit(CancellationToken cancellationToken)
    {
        string prefix = new string('x', 4095);
        using var response = new System.Net.Http.HttpResponseMessage(HttpStatusCode.OK);
        response.Content = new System.Net.Http.StringContent(prefix + "\U0001F680end", Encoding.UTF8);

        var logger = new PreviewLogger();
        await response.LogResponse(logger, cancellationToken);

        logger.Message.Should().Be(prefix + "\u2026");
    }

    public sealed class SampleDto
    {
        public string? Name { get; set; }
    }
}
