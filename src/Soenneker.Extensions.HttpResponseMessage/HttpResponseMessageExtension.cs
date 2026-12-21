using Microsoft.Extensions.Logging;
using Soenneker.Constants.UserMessages;
using Soenneker.Dtos.ProblemDetails;
using Soenneker.Dtos.Results.Operation;
using Soenneker.Extensions.HttpContent;
using Soenneker.Extensions.Spans.Readonly.Bytes;
using Soenneker.Extensions.String;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Utils.Json;
using Soenneker.Utils.Xml;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.Contracts;
using System.Diagnostics.CodeAnalysis;
using System.Xml;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Streams.Prefixed;

namespace Soenneker.Extensions.HttpResponseMessage;

/// <summary>A collection of helpful HttpResponseMessage extension methods with minimal allocations.</summary>
public static class HttpResponseMessageExtension
{
    private static readonly Action<ILogger, string, Exception?> _logPreview =
        LoggerMessage.Define<string>(LogLevel.Debug, default, "{content}", new LogDefineOptions { SkipEnabledCheck = true });

    private static readonly Action<ILogger, string, int, string, Exception?> _logWarning =
        LoggerMessage.Define<string, int, string>(LogLevel.Warning, default,
            "Deserialization of type ({type}) was null, status code: {code}, content: {responseContent}", new LogDefineOptions { SkipEnabledCheck = true });

    private static readonly Action<ILogger, string, int, string, Exception?> _logError =
        LoggerMessage.Define<string, int, string>(LogLevel.Error, default,
            "Deserialization of type {type} failed, status code: {code}, with content: {content}", new LogDefineOptions { SkipEnabledCheck = true });

    private static readonly Action<ILogger, string, Exception?> _logHttpContent =
        LoggerMessage.Define<string>(LogLevel.Information, default, "HTTP Content: {content}", new LogDefineOptions { SkipEnabledCheck = true });

    private const int _logPreviewMaxChars = 4_096;

    // Keep bytes cap small and stable; avoids huge decode work.
    // Using UTF8 max bound is fine for preview even when charset differs.
    private static readonly int _logPreviewMaxBytes = Encoding.UTF8.GetMaxByteCount(_logPreviewMaxChars);

    // Thread-safe cache for charsets to Encoding to avoid repeated GetEncoding costs.
    private static readonly ConcurrentDictionary<string, Encoding> _encCache = new(StringComparer.OrdinalIgnoreCase);
    private static int _encodingCount;
    private const int _encodingCacheCapacity = 64;

    // Keep head small; only used for classification + replay.
    private const int _headBytesToPeek = 1024;

    /// <summary>
    /// Reads the content (only if needed for logging), logs it, then calls EnsureSuccessStatusCode.
    /// Useful in tests.
    /// </summary>
    /// <returns>Reads the content (only if needed for logging), logs it, then calls EnsureSuccessStatusCode. Useful in tests.</returns>
    public static async System.Threading.Tasks.ValueTask EnsureSuccess(this System.Net.Http.HttpResponseMessage message, ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        if (message.IsSuccessStatusCode)
            return;

        if (logger is not null && logger.IsEnabled(LogLevel.Information) && !message.LooksBinary())
        {
            ReadOnlyMemory<byte> bytes = await message.Content.GetSmallContentBytes(cancellationToken)
                                                      .NoSync();
            string preview = GetContentPreview(bytes, message.Content.Headers.ContentType?.CharSet);
            _logHttpContent(logger, preview, null);
        }

        message.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Deserializes an HTTP response body when content is present; no-content responses produce null.
    /// </summary>
    /// <param name="response">The HTTP response to read.</param>
    /// <param name="typeInfo">Source-generated JSON metadata for the response type.</param>
    /// <param name="logger">An optional logger for request and conversion failures.</param>
    /// <param name="cancellationToken">Signals that the asynchronous operation should stop.</param>
    /// <returns>The deserialized value, or null for an empty/no-content response.</returns>
    [Pure]
    public static ValueTask<TResponse?> To<TResponse>(this System.Net.Http.HttpResponseMessage response, JsonTypeInfo<TResponse> typeInfo,
        ILogger? logger = null, CancellationToken cancellationToken = default) => ToCore(response, typeInfo, logger, cancellationToken);

    private static async ValueTask<TResponse?> ToCore<TResponse>(System.Net.Http.HttpResponseMessage response, JsonTypeInfo<TResponse> typeInfo,
        ILogger? logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        cancellationToken.ThrowIfCancellationRequested();

        if (response.IsNoContent())
            return default;

        Type responseType = typeof(TResponse);

        // Small known bodies -> bytes; large/unknown -> stream
        if (!response.Content.ShouldUseStream())
        {
            ReadOnlyMemory<byte> bytes;

            try
            {
                bytes = await response.Content.GetSmallContentBytes(cancellationToken)
                                      .NoSync();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                LogError(logger, e, responseType, response, ReadOnlyMemory<byte>.Empty);
                return default;
            }

            if (bytes.Length == 0)
            {
                LogWarning(logger, responseType, response, bytes);
                return default;
            }

            ReadOnlySpan<byte> span = bytes.Span;

            if (!span.LooksLikeJson())
            {
                LogWarning(logger, responseType, response, bytes);
                return default;
            }

            try
            {
                if (JsonUtil.TryDeserialize(span, out TResponse? result, typeInfo))
                    return result;

                LogWarning(logger, responseType, response, bytes);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                LogError(logger, e, responseType, response, bytes);
            }

            return default;
        }

        // Stream path: small peek to classify, then replay without copying the whole stream.
        try
        {
            await using System.IO.Stream s = await response.Content.ReadAsStreamAsync(cancellationToken)
                                                           .NoSync();

            byte[] head = ArrayPool<byte>.Shared.Rent(_headBytesToPeek);
            try
            {
                int read = await s.ReadAsync(head.AsMemory(0, _headBytesToPeek), cancellationToken)
                                  .NoSync();

                if (read == 0)
                {
                    LogWarning(logger, responseType, response, ReadOnlyMemory<byte>.Empty);
                    return default;
                }

                ReadOnlySpan<byte> headSpan = head.AsSpan(0, read);

                if (!headSpan.LooksLikeJson())
                {
                    LogWarning(logger, responseType, response, ReadOnlyMemory<byte>.Empty);
                    return default;
                }

                await using PrefixedStream? prefixed = ReplayHead(s, ref head, read);

                TResponse? result = await JsonSerializer.DeserializeAsync(prefixed ?? s, typeInfo, cancellationToken).NoSync();

                if (result is not null)
                    return result;

                LogWarning(logger, responseType, response, ReadOnlyMemory<byte>.Empty);
                return default;
            }
            finally
            {
                if (head is not null)
                    ArrayPool<byte>.Shared.Return(head);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            LogError(logger, e, responseType, response, ReadOnlyMemory<byte>.Empty);
            return default;
        }
    }

    /// <summary>Deserialize to T and also return the raw string (if needed).</summary>
    /// <param name="response">The HTTP response to read.</param>
    /// <param name="typeInfo">Source-generated JSON metadata and serialization options for the value.</param>
    /// <param name="logger">Optional logger for deserialization errors.</param>
    /// <param name="cancellationToken">Cancels reading the response.</param>
    /// <returns>The deserialized value and raw response content.</returns>
    [Pure]
    public static async ValueTask<(TResponse? response, string? content)> ToWithString<TResponse>(this System.Net.Http.HttpResponseMessage response, JsonTypeInfo<TResponse> typeInfo,
        ILogger? logger = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        cancellationToken.ThrowIfCancellationRequested();

        if (response.IsNoContent())
            return (default, string.Empty);

        // We always return the string for this API => prefer bytes path (so we can decode once).
        ReadOnlyMemory<byte> bytes;

        try
        {
            bytes = await response.Content.GetSmallContentBytes(cancellationToken)
                                  .NoSync();

            // If large/unknown length AND bytes are empty (because the helper didn't buffer), fall back to string once.
            if (bytes.Length == 0 && response.Content.ShouldUseStream())
            {
                string s = await response.Content.ReadAsStringAsync(cancellationToken)
                                         .NoSync();

                if (TryDeserializeFromString(s, typeInfo, out TResponse? fromString))
                    return (fromString, s);

                LogWarning(logger, typeof(TResponse), response, ReadOnlyMemory<byte>.Empty);
                return (default, s);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            LogError(logger, e, typeof(TResponse), response, ReadOnlyMemory<byte>.Empty);
            return (default, null);
        }

        string? charset = response.Content.Headers.ContentType?.CharSet;
        string? content = null;

        try
        {
            ReadOnlySpan<byte> span = bytes.Span;
            bool looksJson = span.LooksLikeJson();

            // We must return string anyway, so decode once.
            content = GetContentString(bytes, charset);

            if (looksJson && JsonUtil.TryDeserialize(span, out TResponse? r, typeInfo) && r is not null)
                return (r, content);

            LogWarning(logger, typeof(TResponse), response, bytes);
            return (default, content);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            content ??= TryGetContentString(bytes, charset);
            LogError(logger, e, typeof(TResponse), response, bytes);
            return (default, content);
        }
    }

    /// <summary>XML deserialize to T (exception-safe, default on failure).</summary>
    /// <returns>XML deserialize to T (exception-safe, default on failure).</returns>
    [RequiresUnreferencedCode("XmlSerializer reflects over response members. Supply an XML reader callback instead.")]
    [RequiresDynamicCode("XmlSerializer generates code at runtime. Supply an XML reader callback instead.")]
    public static ValueTask<TResponse?> ToFromXml<TResponse>(this System.Net.Http.HttpResponseMessage response, ILogger? logger = null,
        CancellationToken cancellationToken = default) =>
        ReadXml<TResponse, object?>(response, null, static (stream, _) => XmlUtil.Deserialize<TResponse>(stream), static (xml, _) => XmlUtil.Deserialize<TResponse>(xml),
            logger, cancellationToken);

    /// <summary>Reads XML with a caller-supplied parser and returns the default value on failure or an empty response.</summary>
    /// <typeparam name="TResponse">The parsed response type.</typeparam>
    /// <param name="response">The HTTP response to read.</param>
    /// <param name="readXml">Parses the XML before the reader is disposed.</param>
    /// <param name="logger">Optional logger for parsing errors.</param>
    /// <param name="cancellationToken">Cancels reading the response.</param>
    /// <returns>The parsed response or the default value.</returns>
    public static ValueTask<TResponse?> ToFromXml<TResponse>(this System.Net.Http.HttpResponseMessage response, Func<XmlReader, TResponse> readXml,
        ILogger? logger = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(readXml);
        return ReadXml<TResponse, Func<XmlReader, TResponse>>(response, readXml,
            static (stream, parse) => XmlUtil.DeserializeWithReader(stream, parse),
            static (xml, parse) => XmlUtil.DeserializeWithReader(xml, parse), logger, cancellationToken);
    }

    private static async ValueTask<TResponse?> ReadXml<TResponse, TState>(System.Net.Http.HttpResponseMessage response, TState state,
        Func<System.IO.Stream, TState, TResponse?> readStream, Func<string, TState, TResponse?> readString, ILogger? logger, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (response.IsNoContent())
            return default;

        // Prefer stream for large/unknown
        if (response.Content.ShouldUseStream())
        {
            try
            {
                await using System.IO.Stream s = await response.Content.ReadAsStreamAsync(cancellationToken)
                                                               .NoSync();
                var result = readStream(s, state);
                return result ?? throw new NullReferenceException("XML deserialization returned null");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                LogError(logger, e, typeof(TResponse), response, ReadOnlyMemory<byte>.Empty);
                return default;
            }
        }

        var bytes = ReadOnlyMemory<byte>.Empty;

        try
        {
            bytes = await response.Content.GetSmallContentBytes(cancellationToken)
                                  .NoSync();

            if (bytes.Length == 0)
                throw new NullReferenceException("XML content empty");

            string xml = GetContentString(bytes, response.Content.Headers.ContentType?.CharSet);

            var result = readString(xml, state);
            if (result is null)
                throw new NullReferenceException("XML deserialization returned null");

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            LogError(logger, e, typeof(TResponse), response, bytes);
            return default;
        }
    }

    /// <summary>
    /// Converts an HTTP response into an operation result containing either the deserialized value or response error details.
    /// </summary>
    /// <param name="response">The HTTP response to read.</param>
    /// <param name="typeInfo">Source-generated JSON metadata for the response type.</param>
    /// <param name="logger">An optional logger for request and conversion failures.</param>
    /// <param name="cancellationToken">Signals that the asynchronous operation should stop.</param>
    /// <returns>An operation result representing the response.</returns>
    [Pure]
    public static ValueTask<OperationResult<TResponse>> ToResult<TResponse>(this System.Net.Http.HttpResponseMessage response,
        JsonTypeInfo<TResponse> typeInfo, ILogger? logger = null, CancellationToken cancellationToken = default) =>
        ToResultCore(response, typeInfo, logger, cancellationToken);

    private static async ValueTask<OperationResult<TResponse>> ToResultCore<TResponse>(System.Net.Http.HttpResponseMessage response,
        JsonTypeInfo<TResponse> typeInfo, ILogger? logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        cancellationToken.ThrowIfCancellationRequested();

        if (response.IsNoContent())
            return OperationResult.Empty<TResponse>(response.StatusCode);

        if (!response.Content.ShouldUseStream())
        {
            ReadOnlyMemory<byte> bytes;

            try
            {
                bytes = await response.Content.GetSmallContentBytes(cancellationToken)
                                      .NoSync();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                LogError(logger, e, typeof(TResponse), response, ReadOnlyMemory<byte>.Empty);
                return OperationResult.Fail<TResponse>(UserMessages.SomethingWentWrongTitle, UserMessages.SomethingWentWrongDetail, response.StatusCode);
            }

            try
            {
                ReadOnlySpan<byte> span = bytes.Span;

                if (!span.LooksLikeJson())
                {
                    LogWarning(logger, typeof(TResponse), response, bytes);
                    return OperationResult.Fail<TResponse>(UserMessages.SomethingWentWrongTitle, UserMessages.SomethingWentWrongDetail, response.StatusCode);
                }

                if (response.IsSuccessStatusCode)
                {
                    if (JsonUtil.TryDeserialize(span, out TResponse? ok, typeInfo) && ok is not null)
                        return OperationResult.Success(ok, response.StatusCode);
                }
                else
                {
                    if (JsonUtil.TryDeserialize(span, out ProblemDetailsDto? problem, LibraryJsonContext.Get<ProblemDetailsDto>()) && problem is not null)
                    {
                        return new OperationResult<TResponse>
                        {
                            Problem = problem,
                            StatusCode = (int)response.StatusCode
                        };
                    }
                }

                LogWarning(logger, typeof(TResponse), response, bytes);
                return OperationResult.Fail<TResponse>(UserMessages.SomethingWentWrongTitle, UserMessages.SomethingWentWrongDetail, response.StatusCode);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                LogError(logger, e, typeof(TResponse), response, bytes);
                return OperationResult.Fail<TResponse>(UserMessages.SomethingWentWrongTitle, UserMessages.SomethingWentWrongDetail, response.StatusCode);
            }
        }

        // Stream path: peek + replay, no MemoryStream copy.
        try
        {
            await using System.IO.Stream s = await response.Content.ReadAsStreamAsync(cancellationToken)
                                                           .NoSync();

            byte[] head = ArrayPool<byte>.Shared.Rent(_headBytesToPeek);
            try
            {
                int read = await s.ReadAsync(head.AsMemory(0, _headBytesToPeek), cancellationToken)
                                  .NoSync();

                if (read == 0)
                {
                    LogWarning(logger, typeof(TResponse), response, ReadOnlyMemory<byte>.Empty);
                    return OperationResult.Empty<TResponse>(response.StatusCode);
                }

                ReadOnlySpan<byte> headSpan = head.AsSpan(0, read);

                if (!headSpan.LooksLikeJson())
                {
                    LogWarning(logger, typeof(TResponse), response, ReadOnlyMemory<byte>.Empty);
                    return OperationResult.Fail<TResponse>(UserMessages.SomethingWentWrongTitle, UserMessages.SomethingWentWrongDetail, response.StatusCode);
                }

                await using PrefixedStream? prefixed = ReplayHead(s, ref head, read);

                if (response.IsSuccessStatusCode)
                {
                    TResponse? ok = await JsonSerializer.DeserializeAsync(prefixed ?? s, typeInfo, cancellationToken).NoSync();
                    if (ok is not null)
                        return OperationResult.Success(ok, response.StatusCode);
                }
                else
                {
                    ProblemDetailsDto? problem = await JsonUtil.Deserialize<ProblemDetailsDto>(prefixed ?? s, LibraryJsonContext.Get<ProblemDetailsDto>(), logger, cancellationToken)
                                                               .NoSync();
                    if (problem is not null)
                    {
                        return new OperationResult<TResponse>
                        {
                            Problem = problem,
                            StatusCode = (int)response.StatusCode
                        };
                    }
                }

                LogWarning(logger, typeof(TResponse), response, ReadOnlyMemory<byte>.Empty);
                return OperationResult.Fail<TResponse>(UserMessages.SomethingWentWrongTitle, UserMessages.SomethingWentWrongDetail, response.StatusCode);
            }
            finally
            {
                if (head is not null)
                    ArrayPool<byte>.Shared.Return(head);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            LogError(logger, e, typeof(TResponse), response, ReadOnlyMemory<byte>.Empty);
            return OperationResult.Fail<TResponse>(UserMessages.SomethingWentWrongTitle, UserMessages.SomethingWentWrongDetail, response.StatusCode);
        }
    }

    /// <summary>
    /// Requires a usable HTTP response body and deserializes it, throwing when the response cannot satisfy the requested contract.
    /// </summary>
    /// <param name="response">The HTTP response to read.</param>
    /// <param name="typeInfo">Source-generated JSON metadata for the response type.</param>
    /// <param name="logger">An optional logger for request and conversion failures.</param>
    /// <param name="cancellationToken">Signals that the asynchronous operation should stop.</param>
    /// <returns>The deserialized response value.</returns>
    public static ValueTask<TResponse> ToStrict<TResponse>(this System.Net.Http.HttpResponseMessage response, JsonTypeInfo<TResponse> typeInfo,
        ILogger? logger = null, CancellationToken cancellationToken = default) => ToStrictCore(response, typeInfo, logger, cancellationToken);

    private static async ValueTask<TResponse> ToStrictCore<TResponse>(System.Net.Http.HttpResponseMessage response, JsonTypeInfo<TResponse> typeInfo,
        ILogger? logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        cancellationToken.ThrowIfCancellationRequested();

        if (response.IsNoContent())
            throw new JsonException($"Failed to deserialize ({typeof(TResponse).Name}) - no content");

        if (response.Content is null)
            throw new JsonException($"Failed to deserialize ({typeof(TResponse).Name}) - no content");

        if (!response.Content.ShouldUseStream())
        {
            ReadOnlyMemory<byte> bytes = await response.Content.GetSmallContentBytes(cancellationToken)
                                                       .NoSync();

            try
            {
                if (JsonUtil.TryDeserialize(bytes.Span, out TResponse? ok, typeInfo) && ok is not null)
                    return ok;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                LogError(logger, e, typeof(TResponse), response, bytes);
                throw;
            }
        }
        else
        {
            try
            {
                await using System.IO.Stream s = await response.Content.ReadAsStreamAsync(cancellationToken)
                                                               .NoSync();
                TResponse? ok = await JsonSerializer.DeserializeAsync(s, typeInfo, cancellationToken).NoSync();
                if (ok is not null)
                    return ok;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                LogError(logger, e, typeof(TResponse), response, ReadOnlyMemory<byte>.Empty);
                throw;
            }
        }

        throw new JsonException($"Failed to deserialize ({typeof(TResponse).Name})");
    }

    /// <summary>Exception-safe content->string (returns null on failure).</summary>
    /// <returns>Exception-safe content->string (returns null on failure).</returns>
    [Pure]
    public static async ValueTask<string?> ToStringSafe(this System.Net.Http.HttpResponseMessage response, ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            if (response.LooksBinary())
                return string.Empty;

            ReadOnlyMemory<byte> bytes = await response.Content.GetSmallContentBytes(cancellationToken)
                                                       .NoSync();

            if (bytes.Length == 0 && response.Content.ShouldUseStream())
                return await response.Content.ReadAsStringAsync(cancellationToken)
                                     .NoSync();

            return GetContentString(bytes, response.Content.Headers.ContentType?.CharSet);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            logger?.LogError(e, "Could not read content as string");
            return null;
        }
    }

    /// <summary>Raw content as string (throws on failure).</summary>
    /// <returns>Raw content as string (throws on failure).</returns>
    [Pure]
    public static Task<string> ToStringStrict(this System.Net.Http.HttpResponseMessage response, CancellationToken cancellationToken = default) =>
        response.Content.ReadAsStringAsync(cancellationToken);

    /// <summary>Logs a single, size-capped read of the response body at Debug level.</summary>
    /// <returns>Logs a single, size-capped read of the response body at Debug level.</returns>
    public static async System.Threading.Tasks.ValueTask LogResponse(this System.Net.Http.HttpResponseMessage response, ILogger logger,
        CancellationToken cancellationToken = default)
    {
        if (!logger.IsEnabled(LogLevel.Debug) || response.LooksBinary())
            return;

        ReadOnlyMemory<byte> bytes = await response.Content.GetSmallContentBytes(cancellationToken)
                                                   .NoSync();
        string preview = GetContentPreview(bytes, response.Content.Headers.ContentType?.CharSet);
        _logPreview(logger, preview, null);
    }

    /// <summary>
    /// Determines whether the response has no body based on its status code and content metadata.
    /// </summary>
    /// <param name="r">The HTTP response to inspect.</param>
    /// <returns>True when the response is known to have no body.</returns>
    [Pure]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsNoContent(this System.Net.Http.HttpResponseMessage r)
    {
        var code = (int)r.StatusCode;

        if (code is 204 or 205)
            return true;

        long? len = r.Content?.Headers?.ContentLength;
        return len is 0;
    }

    /// <summary>
    /// Determines whether the response media type represents JSON.
    /// </summary>
    /// <param name="r">The HTTP response to inspect.</param>
    /// <returns>True for a JSON media type.</returns>
    [Pure]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsJson(this System.Net.Http.HttpResponseMessage r)
    {
        string? ct = r.Content?.Headers?.ContentType?.MediaType;

        return ct != null && (ct.Equals("application/json", StringComparison.OrdinalIgnoreCase) || ct.EndsWith("+json", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Determines whether the response media type represents RFC 7807 problem JSON.
    /// </summary>
    /// <param name="r">The HTTP response to inspect.</param>
    /// <returns>True for a problem+json media type.</returns>
    [Pure]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsProblemJson(this System.Net.Http.HttpResponseMessage r)
    {
        string? ct = r.Content?.Headers?.ContentType?.MediaType;
        return ct != null && ct.Equals("application/problem+json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Determines whether the response media type represents XML.
    /// </summary>
    /// <param name="r">The HTTP response to inspect.</param>
    /// <returns>True for an XML media type.</returns>
    [Pure]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsXml(this System.Net.Http.HttpResponseMessage r)
    {
        string? ct = r.Content?.Headers?.ContentType?.MediaType;

        if (ct is null)
            return false;

        return ct.Equals("application/xml", StringComparison.OrdinalIgnoreCase) || ct.Equals("text/xml", StringComparison.OrdinalIgnoreCase) ||
               ct.EndsWith("+xml", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Determines whether the response content type appears to contain binary rather than textual data.
    /// </summary>
    /// <param name="r">The HTTP response to inspect.</param>
    /// <returns>True when the media type appears binary.</returns>
    [Pure]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool LooksBinary(this System.Net.Http.HttpResponseMessage r)
    {
        string? ct = r.Content?.Headers?.ContentType?.MediaType;

        if (ct is null)
            return false;

        return ct.StartsWith("image/", StringComparison.OrdinalIgnoreCase) || ct.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ||
               ct.StartsWith("video/", StringComparison.OrdinalIgnoreCase) || ct.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase);
    }

    private static PrefixedStream? ReplayHead(System.IO.Stream stream, ref byte[] head, int read)
    {
        // Only rewind a plain MemoryStream. Other streams may not support seeking or stable rereads.
        if (stream.GetType() == typeof(System.IO.MemoryStream))
        {
            stream.Position -= read;
            ArrayPool<byte>.Shared.Return(head);
            head = null!;
            return null;
        }

        var prefixed = new PrefixedStream(stream, head, read);
        head = null!; // The wrapper now owns the rented buffer.
        return prefixed;
    }

    [Pure]
    private static string GetContentString(ReadOnlyMemory<byte> bytes, string? headerCharset)
    {
        if (bytes.Length == 0)
            return string.Empty;

        return ResolveEncoding(headerCharset)
            .GetString(bytes.Span);
    }

    [Pure]
    private static string GetContentPreview(ReadOnlyMemory<byte> bytes, string? headerCharset)
    {
        if (bytes.Length == 0)
            return string.Empty;

        // cap bytes read for preview
        ReadOnlySpan<byte> span = bytes.Span;
        int maxBytes = Math.Min(span.Length, _logPreviewMaxBytes);

        Encoding enc = ResolveEncoding(headerCharset);

        if (enc.CodePage == Encoding.UTF8.CodePage && Ascii.IsValid(span[..Math.Min(span.Length, _logPreviewMaxChars)]))
        {
            if (span.Length < _logPreviewMaxChars)
                // ASCII was validated above. Latin-1 widens those bytes without another UTF-8 scan.
                return Encoding.Latin1.GetString(span);

            return string.Create(_logPreviewMaxChars + 1, bytes, static (destination, data) =>
            {
                Encoding.UTF8.GetChars(data.Span[.._logPreviewMaxChars], destination);
                destination[^1] = (char)0x2026;
            });
        }

        if (ReferenceEquals(enc, Encoding.UTF8) && span.Length <= 256)
        {
            // UTF-8 produces at most one UTF-16 code unit per input byte. Leave incomplete trailing sequences unflushed.
            Span<char> buffer = stackalloc char[span.Length];
            System.Text.Unicode.Utf8.ToUtf16(span, buffer, out _, out int written, isFinalBlock: false);
            return new string(buffer[..written]);
        }

        // Decode only up to max chars to avoid creating a huge string then slicing.
        char[] rented = ArrayPool<char>.Shared.Rent(_logPreviewMaxChars);
        try
        {
            Span<char> destination = rented.AsSpan(0, _logPreviewMaxChars);
            int charsUsed;
            bool truncated;
            if (ReferenceEquals(enc, Encoding.UTF8))
            {
                OperationStatus status = System.Text.Unicode.Utf8.ToUtf16(span[..maxBytes], destination, out _, out charsUsed, isFinalBlock: false);
                truncated = charsUsed >= _logPreviewMaxChars || status == OperationStatus.DestinationTooSmall;
            }
            else
            {
                enc.GetDecoder().Convert(span[..maxBytes], destination, flush: false, out int bytesUsed, out charsUsed, out bool completed);
                truncated = charsUsed >= _logPreviewMaxChars || !completed || bytesUsed < maxBytes;
            }

            if (!truncated)
                return new string(rented, 0, charsUsed);

            // Build string with ellipsis without intermediate concat allocation.
            return string.Create(charsUsed + 1, (rented, charsUsed), static (dst, state) =>
            {
                state.rented.AsSpan(0, state.charsUsed)
                     .CopyTo(dst);
                dst[^1] = '…';
            });
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rented);
        }
    }

    [Pure]
    private static string? TryGetContentString(ReadOnlyMemory<byte> bytes, string? headerCharset)
    {
        if (bytes.Length == 0)
            return string.Empty;

        try
        {
            return GetContentString(bytes, headerCharset);
        }
        catch
        {
            return null;
        }
    }

    private static Encoding ResolveEncoding(string? charset)
    {
        if (charset.IsNullOrWhiteSpace())
            return Encoding.UTF8;

        // cheap normalization
        if (charset.Equals("utf8", StringComparison.OrdinalIgnoreCase) || charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase))
            return Encoding.UTF8;

        if (_encCache.TryGetValue(charset, out Encoding? cached))
            return cached;

        Encoding encoding;
        try
        {
            encoding = Encoding.GetEncoding(charset);
        }
        catch
        {
            return Encoding.UTF8;
        }

        if (Volatile.Read(ref _encodingCount) < _encodingCacheCapacity && _encCache.TryAdd(charset, encoding))
            Interlocked.Increment(ref _encodingCount);

        return encoding;
    }

    private static bool TryDeserializeFromString<T>(string json, JsonTypeInfo<T> typeInfo, out T? value)
    {
        try
        {
            value = JsonSerializer.Deserialize(json, typeInfo);
            return value is not null;
        }
        catch
        {
            value = default;
            return false;
        }
    }

    private static void LogWarning(ILogger? logger, Type responseType, System.Net.Http.HttpResponseMessage response, ReadOnlyMemory<byte> bytes)
    {
        if (logger is null || !logger.IsEnabled(LogLevel.Warning) || response.LooksBinary())
            return;

        string preview = GetContentPreview(bytes, response.Content?.Headers?.ContentType?.CharSet);
        _logWarning(logger, responseType.Name, (int)response.StatusCode, preview, null);
    }

    private static void LogError(ILogger? logger, Exception exception, Type responseType, System.Net.Http.HttpResponseMessage response,
        ReadOnlyMemory<byte> bytes)
    {
        if (logger is null || !logger.IsEnabled(LogLevel.Error) || response.LooksBinary())
            return;

        string preview = GetContentPreview(bytes, response.Content?.Headers?.ContentType?.CharSet);
        _logError(logger, responseType.Name, (int)response.StatusCode, preview, exception);
    }
}
