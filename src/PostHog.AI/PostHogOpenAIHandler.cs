using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace PostHog.AI;

/// <summary>
/// A delegating handler that intercepts OpenAI API calls and sends events to PostHog.
/// </summary>
public class PostHogOpenAIHandler : DelegatingHandler
{
    private static readonly string[] GenerationPathSuffixes =
    [
        "/completions",
        "/responses",
        "/images/generations",
        "/images/edits",
        "/images/variations",
        "/audio/speech",
        "/audio/transcriptions",
        "/audio/translations",
    ];

    private readonly IPostHogClient _postHogClient;
    private readonly ILogger<PostHogOpenAIHandler> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PostHogOpenAIHandler"/> class.
    /// </summary>
    /// <param name="postHogClient">The PostHog client used to capture AI observability events.</param>
    /// <param name="logger">The logger used to report capture failures.</param>
    public PostHogOpenAIHandler(IPostHogClient postHogClient, ILogger<PostHogOpenAIHandler> logger)
    {
        _postHogClient = postHogClient ?? throw new ArgumentNullException(nameof(postHogClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
#if NET8_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(request);
#else
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }
#endif

        var eventName = DetermineEventName(request);
        if (eventName is null)
        {
            return await base.SendAsync(request, cancellationToken);
        }

        // Capture context eagerly before any async work that might exit the caller's scope
        var capturedContext = PostHogAIContext.Current;

        var stopwatch = Stopwatch.StartNew();

        // Buffer request content so ReadAsStreamAsync doesn't consume the content before base.SendAsync
        if (request.Content != null)
        {
            await request.Content.LoadIntoBufferAsync();
        }

        var requestJson = await ReadContentAndParseJsonAsync(
            request.Content,
            ex => _logger.LogRequestContentFailure(ex),
            cancellationToken
        );

        HttpResponseMessage response;
        try
        {
            response = await base.SendAsync(request, cancellationToken);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            CaptureEvent(
                capturedContext,
                request,
                requestJson,
                null,
                null,
                stopwatch.Elapsed.TotalSeconds,
                eventName,
                ex
            );
            throw;
        }

        // Check for streaming
        var isStreaming = response.Content.Headers.ContentType?.MediaType == "text/event-stream";

        if (isStreaming)
        {
            var privacyMode = capturedContext?.PrivacyMode == true;
#if NET8_0_OR_GREATER
            var originalStream = await response.Content.ReadAsStreamAsync(cancellationToken);
#else
            var originalStream = await response.Content.ReadAsStreamAsync();
#endif
            var trackingStream = new TrackingStream(
                originalStream,
                privacyMode,
                (accumulatedResponse, usage, responseOutput, streamError, toolCalls, responseModel, refusal) =>
                {
                    stopwatch.Stop();
                    // Construct a pseudo-response JSON object from accumulated data
                    var responseNode = new JsonObject();

                    // Aggregate choices
                    var choicesArray = responseOutput ?? new JsonArray();
                    responseNode["choices"] = choicesArray;

                    var hasToolCalls = toolCalls is { Count: > 0 };
                    var hasRefusal = !string.IsNullOrEmpty(refusal);
                    if (
                        responseOutput == null
                        && (!string.IsNullOrEmpty(accumulatedResponse) || hasToolCalls || hasRefusal)
                    )
                    {
                        var choice = new JsonObject();
                        var message = new JsonObject();
                        message["role"] = "assistant";
                        message["content"] = string.IsNullOrEmpty(accumulatedResponse) ? null : accumulatedResponse;
                        if (hasToolCalls)
                        {
                            message["tool_calls"] = toolCalls;
                        }
                        if (hasRefusal)
                        {
                            message["refusal"] = refusal;
                        }
                        choice["message"] = message;
                        choicesArray.Add(choice);
                    }

                    if (usage != null)
                    {
                        responseNode["usage"] = usage;
                    }

                    if (streamError != null)
                    {
                        responseNode["error"] = streamError;
                    }

                    if (!string.IsNullOrEmpty(responseModel))
                    {
                        responseNode["model"] = responseModel;
                    }

                    CaptureEvent(
                        capturedContext,
                        request,
                        requestJson,
                        response,
                        responseNode,
                        stopwatch.Elapsed.TotalSeconds,
                        eventName,
                        null
                    );
                }
            );

            var newContent = new StreamContent(trackingStream);

            // Copy headers
            foreach (var header in response.Content.Headers)
            {
                newContent.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            response.Content = newContent;
        }
        else
        {
            stopwatch.Stop();
            var responseJson = await ReadContentAndParseJsonAsync(
                response.Content,
                _logger.LogResponseContentFailure,
                cancellationToken
            );

            CaptureEvent(
                capturedContext,
                request,
                requestJson,
                response,
                responseJson,
                stopwatch.Elapsed.TotalSeconds,
                eventName,
                null
            );
        }

        return response;
    }

    private static async Task<JsonNode?> ReadContentAndParseJsonAsync(
        HttpContent? content,
        Action<Exception> onException,
        CancellationToken cancellationToken
    )
    {
        JsonNode? jsonNode = null;

        try
        {
            if (content != null)
            {
                try
                {
#if NET8_0_OR_GREATER
                    var bytes = await content.ReadAsByteArrayAsync(cancellationToken);
#else
                    var bytes = await content.ReadAsByteArrayAsync();
#endif
                    using var stream = new MemoryStream(bytes);
                    jsonNode = await JsonNode.ParseAsync(
                        stream,
                        cancellationToken: cancellationToken
                    );
                }
                catch (JsonException)
                {
                    // Ignore if not JSON
                }
            }
        }
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception ex)
        {
            onException(ex);
        }
#pragma warning restore CA1031

        return jsonNode;
    }

    // Returns null for requests that don't call a model, such as listing models or retrieving a stored response.
    private static string? DetermineEventName(HttpRequestMessage request)
    {
        if (request.Method != HttpMethod.Post || request.RequestUri is null)
        {
            return null;
        }

        var path = request.RequestUri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/embeddings", StringComparison.OrdinalIgnoreCase))
        {
            return PostHogAIFieldNames.Embedding;
        }

        return GenerationPathSuffixes.Any(suffix => path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            ? PostHogAIFieldNames.Generation
            : null;
    }

    private static readonly HashSet<string> McpCredentialFields = ["HEADERS", "AUTHORIZATION"];

    private static JsonArray RedactMcpToolCredentials(JsonArray tools)
    {
        if (!tools.Any(tool => tool is JsonObject entry && IsMcpTool(entry)))
        {
            return tools;
        }

        var redacted = tools.DeepClone().AsArray();
        foreach (var tool in redacted)
        {
            if (tool is not JsonObject entry || !IsMcpTool(entry))
            {
                continue;
            }

            var credentialKeys = entry
                .Where(property => property.Value is not null && McpCredentialFields.Contains(NormalizeKey(property.Key)))
                .Select(property => property.Key)
                .ToList();
            foreach (var key in credentialKeys)
            {
                entry[key] = "[REDACTED]";
            }
        }

        return redacted;
    }

    private static bool IsMcpTool(JsonObject tool) =>
        tool["type"] is JsonValue type
        && type.TryGetValue<string>(out var value)
        && value is "mcp" or "mcp_server";

    private static string NormalizeKey(string key) =>
        new string(key.Where(c => c is not ('-' or '_') && !char.IsWhiteSpace(c)).ToArray()).ToUpperInvariant();

    private void CaptureEvent(
        PostHogAIContext? context,
        HttpRequestMessage request,
        JsonNode? requestJson,
        HttpResponseMessage? response,
        JsonNode? responseJson,
        double latency,
        string eventName,
        Exception? exception
    )
    {
        try
        {
            var eventProperties = new Dictionary<string, object>();

            // Basic Info
            eventProperties[PostHogAIFieldNames.Provider] = "openai";
            eventProperties[PostHogAIFieldNames.Lib] = "posthog-ai";
            eventProperties[PostHogAIFieldNames.LibVersion] = Versioning.VersionConstants.Version;
            eventProperties[PostHogAIFieldNames.Latency] = latency;

            if (request.RequestUri != null)
            {
                eventProperties[PostHogAIFieldNames.BaseUrl] = request.RequestUri.GetLeftPart(
                    UriPartial.Authority
                );
                eventProperties[PostHogAIFieldNames.RequestUrl] = request.RequestUri.ToString();
            }

            // Request extraction
            string? model = null;
            if (requestJson != null)
            {
                model = requestJson["model"]?.ToString();
                eventProperties[PostHogAIFieldNames.Model] = model ?? "";

                var input = GetInputFromRequest(requestJson, context);
                if (input != null)
                {
                    eventProperties[PostHogAIFieldNames.Input] = input;
                }

                // Extract specific model parameters
                if (requestJson["temperature"] is JsonValue temperature)
                {
                    eventProperties[PostHogAIFieldNames.Temperature] =
                        temperature.TryGetValue<double>(out var temperatureDouble)
                            ? temperatureDouble
                            : temperature.ToString();
                }

                // Chat Completions uses "max_tokens" (or "max_completion_tokens" for reasoning
                // models); the Responses API uses "max_output_tokens".
                if (
                    (
                        requestJson["max_tokens"]
                        ?? requestJson["max_completion_tokens"]
                        ?? requestJson["max_output_tokens"]
                    ) is JsonValue maxTokens
                )
                {
                    eventProperties[PostHogAIFieldNames.MaxTokens] = maxTokens.TryGetValue<int>(
                        out var maxTokensInt
                    )
                        ? maxTokensInt
                        : maxTokens.ToString();
                }

                if (requestJson["stream"] is JsonValue stream)
                {
                    eventProperties[PostHogAIFieldNames.Stream] = stream.TryGetValue<bool>(
                        out var streamBool
                    )
                        ? streamBool
                        : stream.ToString();
                }

                // Extract tools (check both "tools" and "functions" for compatibility)
                if (requestJson["tools"] is JsonArray tools)
                {
                    eventProperties[PostHogAIFieldNames.Tools] = RedactMcpToolCredentials(tools);
                }
                else if (requestJson["functions"] is JsonArray functions)
                {
                    // Legacy support for functions parameter
                    eventProperties[PostHogAIFieldNames.Tools] = functions;
                }

                // Extract other parameters for model_parameters dictionary
                var modelParams = new Dictionary<string, object>();
                if (requestJson.AsObject() != null)
                {
                    foreach (var kvp in requestJson.AsObject())
                    {
                        if (
                            kvp.Key != "messages"
                            && kvp.Key != "prompt"
                            && kvp.Key != "input"
                            && kvp.Key != "model"
                            && kvp.Key != "temperature"
                            && kvp.Key != "max_tokens"
                            && kvp.Key != "max_output_tokens"
                            && kvp.Key != "max_completion_tokens"
                            && kvp.Key != "instructions"
                            && kvp.Key != "stream"
                            && kvp.Key != "tools"
                            && kvp.Key != "functions"
                        )
                        {
                            // Simple types only for now
                            if (kvp.Value is JsonValue val)
                            {
                                modelParams[kvp.Key] = val.ToString();
                            }
                        }
                    }
                }

                if (modelParams.Count > 0)
                {
                    eventProperties[PostHogAIFieldNames.ModelParameters] = modelParams;
                }
            }

            // Detect streaming from response if not in request JSON
            if (
                !eventProperties.ContainsKey(PostHogAIFieldNames.Stream)
                && response?.Content.Headers.ContentType?.MediaType == "text/event-stream"
            )
            {
                eventProperties[PostHogAIFieldNames.Stream] = true;
            }

            // Response extraction
            if (response != null)
            {
                eventProperties[PostHogAIFieldNames.HttpStatus] = (int)response.StatusCode;
            }

            if (responseJson != null)
            {
                // Usage
                if (responseJson["usage"] is JsonObject usage)
                {
                    // Chat Completions uses prompt_tokens/completion_tokens; the Responses API
                    // uses input_tokens/output_tokens.
                    if ((usage["prompt_tokens"] ?? usage["input_tokens"]) is JsonValue inputTokens)
                        eventProperties[PostHogAIFieldNames.InputTokens] =
                            inputTokens.GetValue<int>();

                    if (
                        (usage["completion_tokens"] ?? usage["output_tokens"])
                        is JsonValue outputTokens
                    )
                        eventProperties[PostHogAIFieldNames.OutputTokens] =
                            outputTokens.GetValue<int>();

                    if (usage["total_tokens"] is JsonValue totalTokens)
                    {
                        eventProperties[PostHogAIFieldNames.TotalTokens] =
                            totalTokens.GetValue<int>();
                    }

                    // Cache properties (may not be present in OpenAI responses, but extract if available)
                    if (usage["cache_read_input_tokens"] is JsonValue cacheReadTokens)
                    {
                        eventProperties[PostHogAIFieldNames.CacheReadInputTokens] =
                            cacheReadTokens.TryGetValue<int>(out var cacheReadInt)
                                ? cacheReadInt
                                : cacheReadTokens.ToString();
                    }

                    // OpenAI reports cached prompt tokens under *_tokens_details.cached_tokens.
                    if (
                        !eventProperties.ContainsKey(PostHogAIFieldNames.CacheReadInputTokens)
                        && (
                            (usage["prompt_tokens_details"] as JsonObject)?["cached_tokens"]
                            ?? (usage["input_tokens_details"] as JsonObject)?["cached_tokens"]
                        ) is JsonValue cachedTokens
                        && cachedTokens.TryGetValue<int>(out var cachedInt)
                    )
                    {
                        eventProperties[PostHogAIFieldNames.CacheReadInputTokens] = cachedInt;
                    }

                    // Reasoning models report their hidden reasoning tokens under
                    // *_tokens_details.reasoning_tokens (Chat Completions / Responses API).
                    if (
                        (
                            (usage["completion_tokens_details"] as JsonObject)?["reasoning_tokens"]
                            ?? (usage["output_tokens_details"] as JsonObject)?["reasoning_tokens"]
                        ) is JsonValue reasoningTokens
                        && reasoningTokens.TryGetValue<int>(out var reasoningInt)
                    )
                    {
                        eventProperties[PostHogAIFieldNames.ReasoningTokens] = reasoningInt;
                    }

                    if (usage["cache_creation_input_tokens"] is JsonValue cacheCreationTokens)
                    {
                        eventProperties[PostHogAIFieldNames.CacheCreationInputTokens] =
                            cacheCreationTokens.TryGetValue<int>(out var cacheCreationInt)
                                ? cacheCreationInt
                                : cacheCreationTokens.ToString();
                    }

                    // OpenAI reports cache writes under *_tokens_details.cache_write_tokens.
                    if (
                        !eventProperties.ContainsKey(PostHogAIFieldNames.CacheCreationInputTokens)
                        && (
                            (usage["prompt_tokens_details"] as JsonObject)?["cache_write_tokens"]
                            ?? (usage["input_tokens_details"] as JsonObject)?["cache_write_tokens"]
                        ) is JsonValue cacheWriteTokens
                        && cacheWriteTokens.TryGetValue<int>(out var cacheWriteInt)
                    )
                    {
                        eventProperties[PostHogAIFieldNames.CacheCreationInputTokens] = cacheWriteInt;
                    }
                }

                // Output choices (for generation)
                var outputChoices = GetOutputChoicesFromResponse(responseJson, eventName, context);
                if (outputChoices != null)
                {
                    eventProperties[PostHogAIFieldNames.OutputChoices] = outputChoices;
                }

                // Model from response might be more accurate
                if (responseJson["model"] != null)
                {
                    var responseModel = responseJson["model"]?.ToString();
                    if (!string.IsNullOrEmpty(responseModel))
                    {
                        eventProperties[PostHogAIFieldNames.Model] = responseModel;
                    }
                }
            }

            // Error handling
            // A streamed Responses API call answers HTTP 200 even when it ends in
            // `response.failed` or an `error` event; the stream tracker surfaces that as `error`.
            var streamError = responseJson?["error"];
            if (exception != null || streamError != null || (response != null && !response.IsSuccessStatusCode))
            {
                eventProperties[PostHogAIFieldNames.IsError] = true;
                if (exception != null)
                {
                    eventProperties[PostHogAIFieldNames.Error] = exception.Message;
                }
                else if (responseJson != null && responseJson["error"] != null)
                {
                    eventProperties[PostHogAIFieldNames.Error] =
                        responseJson["error"]?.ToString() ?? "Unknown API Error";
                }
            }

            // Defaults if missing
            if (!eventProperties.ContainsKey(PostHogAIFieldNames.Model))
                eventProperties[PostHogAIFieldNames.Model] = model ?? "unknown";

            // Context integration
            var traceId = context?.TraceId ?? Guid.NewGuid().ToString();
            eventProperties[PostHogAIFieldNames.TraceId] = traceId;

            var distinctId = context?.DistinctId ?? traceId;

            // Add context-based properties (Properties dictionary takes precedence over context properties)
            // Session ID
            if (
                !eventProperties.ContainsKey(PostHogAIFieldNames.SessionId)
                && context?.SessionId != null
            )
            {
                eventProperties[PostHogAIFieldNames.SessionId] = context.SessionId;
            }

            // Span ID
            if (!eventProperties.ContainsKey(PostHogAIFieldNames.SpanId) && context?.SpanId != null)
            {
                eventProperties[PostHogAIFieldNames.SpanId] = context.SpanId;
            }

            // Span Name
            if (
                !eventProperties.ContainsKey(PostHogAIFieldNames.SpanName)
                && context?.SpanName != null
            )
            {
                eventProperties[PostHogAIFieldNames.SpanName] = context.SpanName;
            }

            // Parent ID
            if (
                !eventProperties.ContainsKey(PostHogAIFieldNames.ParentId)
                && context?.ParentId != null
            )
            {
                eventProperties[PostHogAIFieldNames.ParentId] = context.ParentId;
            }

            // Merge context properties (this will override context properties if they exist in Properties dict)
            // Skip null values to ensure optional fields like cost fields are not set unless explicitly provided
            if (context?.Properties != null)
            {
                foreach (var kvp in context.Properties)
                {
                    eventProperties[kvp.Key] = kvp.Value;
                }
            }

            GroupCollection? groups = null;
            if (context?.Groups != null)
            {
                groups = new GroupCollection();
                foreach (var kvp in context.Groups)
                {
                    groups.Add(kvp.Key, kvp.Value?.ToString() ?? string.Empty);
                }
            }
            // Create captured event.
            // TODO: migrate to Capture(..., flags: null, ...) once tests are updated.
#pragma warning disable CS0618
            _postHogClient.Capture(
                distinctId,
                eventName,
                eventProperties,
                groups,
                false, // sendFeatureFlags
                DateTimeOffset.UtcNow
            );
#pragma warning restore CS0618
        }
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception ex)
        {
            _logger.LogCaptureFailure(ex);
        }
#pragma warning restore CA1031
    }

    private static object? GetInputFromRequest(JsonNode? requestJson, PostHogAIContext? context)
    {
        if (requestJson == null)
        {
            return null;
        }

        // Don't extract input if privacy mode is enabled
        if (context?.PrivacyMode == true)
        {
            return null;
        }

        if (requestJson["messages"] is JsonArray messages)
        {
            return messages;
        }

        // The Responses API carries the system prompt in a top-level "instructions"
        // field. Surface it as a leading system message so it is part of $ai_input,
        // even when "input" is omitted/null (previous_response_id, conversation) or
        // a stored "prompt" template is used. Legacy completions never send it.
        if (requestJson["instructions"] is JsonValue instructionsNode
            && instructionsNode.TryGetValue<string>(out var instructions)
            && !string.IsNullOrEmpty(instructions))
        {
            var combined = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = instructions },
            };
            var inputNode = requestJson["input"];
            if (inputNode is JsonArray items)
            {
                foreach (var item in items)
                {
                    combined.Add(item?.DeepClone());
                }
            }
            else if (inputNode != null)
            {
                combined.Add(
                    new JsonObject { ["role"] = "user", ["content"] = inputNode.ToString() }
                );
            }

            return combined;
        }

        if (requestJson["prompt"] != null)
        {
            return requestJson["prompt"]?.ToString() ?? "";
        }

        if (requestJson["input"] != null) // For embeddings and the Responses API
        {
            if (requestJson["input"] is JsonArray arr)
            {
                return arr;
            }

            return requestJson["input"]?.ToString() ?? "";
        }

        return null;
    }

    private static JsonArray? GetOutputChoicesFromResponse(
        JsonNode? responseJson,
        string eventName,
        PostHogAIContext? context
    )
    {
        if (responseJson == null)
        {
            return null;
        }

        // Don't extract output choices if privacy mode is enabled
        if (context?.PrivacyMode == true)
        {
            return null;
        }

        if (eventName != PostHogAIFieldNames.Generation)
        {
            return null;
        }

        if (responseJson["choices"] is JsonArray choices)
        {
            return choices;
        }

        // The Responses API (/v1/responses) returns its items in `output`, which the
        // streaming path already reports from the terminal response event.
        return responseJson["output"] as JsonArray;
    }

    private sealed class TrackingStream : Stream
    {
        private readonly Stream _innerStream;
        private readonly bool _privacyMode;
        private readonly Action<string?, JsonNode?, JsonArray?, JsonNode?, JsonArray?, string?, string?> _onComplete;
        private readonly StringBuilder? _accumulatedContent;
        private readonly StringBuilder? _accumulatedRefusal;
        private readonly StringBuilder _lineBuffer = new(capacity: 512);
        // Stateful so a multibyte character split across two reads is decoded once complete.
        private readonly Decoder _decoder = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetDecoder();
        private JsonNode? _usage;
        private JsonArray? _responseOutput;
        private JsonNode? _streamError;
        private string? _model;
        // Chat Completions streams tool calls as fragments keyed by `index` (or matched by `id`/arrival when omitted); rebuilt here into full calls.
        private readonly List<StreamedToolCall> _toolCalls = new();
        private StreamedToolCall? _lastToolCall;
        private bool _completed;

        private sealed class StreamedToolCall
        {
            public int? Index { get; set; }
            public string? Id { get; set; }
            public string? Type { get; set; }
            public string? Name { get; set; }
            public StringBuilder Arguments { get; } = new();
        }

        private JsonArray? BuildToolCalls()
        {
            if (_toolCalls.Count == 0)
            {
                return null;
            }

            var result = new JsonArray();
            foreach (var call in _toolCalls)
            {
                var function = new JsonObject
                {
                    ["name"] = call.Name,
                    ["arguments"] = call.Arguments.ToString(),
                };
                result.Add(
                    new JsonObject
                    {
                        ["id"] = call.Id,
                        ["type"] = call.Type ?? "function",
                        ["function"] = function,
                    }
                );
            }

            return result;
        }

        public TrackingStream(Stream innerStream, bool privacyMode, Action<string?, JsonNode?, JsonArray?, JsonNode?, JsonArray?, string?, string?> onComplete)
        {
            _innerStream = innerStream;
            _privacyMode = privacyMode;
            _onComplete = onComplete;
            // Only allocate the content buffer when not in privacy mode
            _accumulatedContent = privacyMode ? null : new StringBuilder(capacity: 4 * 1024);
            _accumulatedRefusal = privacyMode ? null : new StringBuilder();
        }

        public override bool CanRead => _innerStream.CanRead;
        public override bool CanSeek => _innerStream.CanSeek;
        public override bool CanWrite => _innerStream.CanWrite;
        public override long Length => _innerStream.Length;

        public override long Position
        {
            get => _innerStream.Position;
            set => _innerStream.Position = value;
        }

        public override void Flush() => _innerStream.Flush();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read;
            try
            {
                read = _innerStream.Read(buffer, offset, count);
            }
            catch (Exception ex) when (RecordReadFailure(ex, CancellationToken.None))
            {
                throw;
            }

            if (read > 0)
            {
                ProcessChunk(buffer, offset, read);
            }

            return read;
        }

        public override async Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken
        )
        {
            // Delegate to the Memory<byte> overload to satisfy CA1835 and keep a single code path.
            var read = await ReadAsync(buffer.AsMemory(offset, count), cancellationToken)
                .ConfigureAwait(false);
            return read;
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            int read;
            try
            {
                read = await _innerStream
                    .ReadAsync(buffer, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (RecordReadFailure(ex, cancellationToken))
            {
                throw;
            }

            if (read > 0)
            {
                if (MemoryMarshal.TryGetArray(buffer, out ArraySegment<byte> segment))
                {
                    ProcessChunk(segment.Array!, segment.Offset, read);
                }
                else
                {
                    // Fallback for non-array-backed Memory<byte>
                    var temp = buffer.Slice(0, read).ToArray();
                    ProcessChunk(temp, 0, read);
                }
            }

            return read;
        }

        // Exception filter: records a transport failure (the caller still sees the original exception).
        // Only caller-initiated cancellation is skipped; transport/inner timeouts (which surface as
        // TaskCanceledException wrapping a TimeoutException, or on the sync Read path that takes no
        // token) are still reported as stream errors. The message is stored as a plain string so
        // `$ai_error` matches the non-streaming failure path.
        private bool RecordReadFailure(Exception ex, CancellationToken cancellationToken)
        {
            var isCallerCancellation =
                ex is OperationCanceledException
                && cancellationToken.IsCancellationRequested
                && ex.InnerException is not TimeoutException;

            if (!isCallerCancellation && _streamError == null)
            {
                _streamError = JsonValue.Create(ex.Message);
            }

            return false;
        }

        private void ProcessChunk(byte[] buffer, int offset, int count)
        {
#pragma warning disable CA1031 // Do not catch general exception types
            try
            {
                var chars = new char[_decoder.GetCharCount(buffer, offset, count, flush: false)];
                var charCount = _decoder.GetChars(buffer, offset, count, chars, 0, flush: false);

                // Append chunk to line buffer
                _lineBuffer.Append(chars, 0, charCount);

                // Convert to string once per ProcessChunk call to avoid O(n²) ToString() per iteration
                var bufferText = _lineBuffer.ToString();
                var startIndex = 0;

                while (startIndex < bufferText.Length)
                {
                    // Look for complete SSE message (terminated by \r\n\r\n or \n\n)
                    var messageEnd = bufferText.IndexOf("\r\n\r\n", startIndex, StringComparison.Ordinal);
                    var lineEndLength = 4;

                    if (messageEnd == -1)
                    {
                        messageEnd = bufferText.IndexOf("\n\n", startIndex, StringComparison.Ordinal);
                        if (messageEnd == -1)
                        {
                            // No complete message found, keep remaining buffer
                            break;
                        }
                        lineEndLength = 2;
                    }

                    // Extract complete message
                    var messageLength = messageEnd + lineEndLength - startIndex;
                    var message = bufferText.Substring(startIndex, messageLength);
                    startIndex = messageEnd + lineEndLength;

                    // Process the complete SSE message
                    ProcessSSEMessage(message);
                }

                // Rebuild buffer with only the unparsed tail
                _lineBuffer.Clear();
                if (startIndex < bufferText.Length)
                {
                    _lineBuffer.Append(bufferText, startIndex, bufferText.Length - startIndex);
                }
            }
            catch (Exception)
            {
                // Ignore other errors during chunk processing to avoid crashing the stream.
                // The stream should still flow to the client.
            }
#pragma warning restore CA1031
        }

        private void ProcessSSEMessage(string message)
        {
            // Enumerate lines using span-based enumeration to avoid allocations
#if NET8_0_OR_GREATER
            foreach (var line in message.AsSpan().EnumerateLines())
            {
                ProcessLine(line);
            }
#else
            // Simpler but less efficient: split by newlines
            var lines = message.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None);
            foreach (var line in lines)
            {
                ProcessLine(line.AsSpan());
            }
#endif
        }

        private void ProcessLine(ReadOnlySpan<char> line)
        {
            var trimmed = line.Trim();
            if (trimmed.IsEmpty)
                return;

            if (trimmed.StartsWith("data:".AsSpan(), StringComparison.Ordinal))
            {
                var dataSpan = trimmed.Slice(5).Trim();
                if (dataSpan.IsEmpty || dataSpan.SequenceEqual("[DONE]".AsSpan()))
                    return;

                // Convert to string only when needed for JSON parsing
                var data = dataSpan.ToString();
                try
                {
                    using var doc = JsonDocument.Parse(data);
                    var root = doc.RootElement;

                    // Check for usage (usually in the last chunk, though some OpenAI-compatible
                    // providers emit cumulative usage on every chunk; keep the latest non-empty object)
                    if (
                        root.TryGetProperty("usage", out var usageElement)
                        && usageElement.ValueKind == JsonValueKind.Object
                        && HasProperties(usageElement)
                    )
                    {
                        // Extract usage into a JsonNode by re-parsing the raw text
                        _usage = JsonNode.Parse(usageElement.GetRawText());
                    }

                    // Chat Completions chunks carry `model` at the top level; Responses API events nest it in `response`
                    if (
                        root.TryGetProperty("model", out var chunkModel)
                        && chunkModel.ValueKind == JsonValueKind.String
                    )
                    {
                        _model = chunkModel.GetString();
                    }
                    else if (
                        root.TryGetProperty("response", out var eventResponse)
                        && eventResponse.ValueKind == JsonValueKind.Object
                        && eventResponse.TryGetProperty("model", out var eventModel)
                        && eventModel.ValueKind == JsonValueKind.String
                    )
                    {
                        _model = eventModel.GetString();
                    }

                    // Terminal failure of a streamed Responses API call (HTTP status is already 200)
                    if (
                        root.TryGetProperty("type", out var failTypeElement)
                        && failTypeElement.ValueKind == JsonValueKind.String
                    )
                    {
                        var failType = failTypeElement.GetString();
                        if (
                            failType == "response.failed"
                            && root.TryGetProperty("response", out var failedResponse)
                            && failedResponse.ValueKind == JsonValueKind.Object
                        )
                        {
                            _streamError =
                                failedResponse.TryGetProperty("error", out var failedError)
                                && failedError.ValueKind == JsonValueKind.Object
                                    ? JsonNode.Parse(failedError.GetRawText())
                                    : JsonValue.Create("response.failed");
                        }
                        else if (failType == "error")
                        {
                            _streamError = JsonNode.Parse(root.GetRawText());
                        }
                    }
                    else if (
                        root.TryGetProperty("error", out var chatError)
                        && chatError.ValueKind == JsonValueKind.Object
                    )
                    {
                        // Chat Completions streams signal a mid-stream failure as an untyped
                        // `{"error": {...}}` chunk (HTTP status is already 200)
                        _streamError = JsonNode.Parse(chatError.GetRawText());
                    }

                    if (
                        root.TryGetProperty("type", out var typeElement)
                        && typeElement.ValueKind == JsonValueKind.String
                        && typeElement.GetString() is "response.completed" or "response.incomplete" or "response.failed"
                        && root.TryGetProperty("response", out var responseElement)
                        && responseElement.ValueKind == JsonValueKind.Object
                    )
                    {
                        if (
                            _usage == null
                            && responseElement.TryGetProperty("usage", out var responseUsage)
                            && responseUsage.ValueKind == JsonValueKind.Object
                        )
                        {
                            _usage = JsonNode.Parse(responseUsage.GetRawText());
                        }

                        if (
                            !_privacyMode
                            && responseElement.TryGetProperty("output", out var responseOutput)
                            && responseOutput.ValueKind == JsonValueKind.Array
                        )
                        {
                            _responseOutput = JsonNode.Parse(responseOutput.GetRawText()) as JsonArray;
                        }
                    }

                    // Check for delta content (skip in privacy mode)
                    if (
                        _accumulatedContent != null
                        && root.TryGetProperty("choices", out var choicesElement)
                        && choicesElement.ValueKind == JsonValueKind.Array
                        && choicesElement.GetArrayLength() > 0
                    )
                    {
                        var firstChoice = choicesElement[0];
                        if (
                            firstChoice.TryGetProperty("delta", out var deltaElement)
                            && deltaElement.TryGetProperty("content", out var contentElement)
                            && contentElement.ValueKind == JsonValueKind.String
                        )
                        {
                            var content = contentElement.GetString();
                            if (!string.IsNullOrEmpty(content))
                            {
                                _accumulatedContent.Append(content);
                            }
                        }

                        // A refusal is streamed in `delta.refusal`, with `content` left null
                        if (
                            firstChoice.TryGetProperty("delta", out var refusalDelta)
                            && refusalDelta.ValueKind == JsonValueKind.Object
                            && refusalDelta.TryGetProperty("refusal", out var refusalElement)
                            && refusalElement.ValueKind == JsonValueKind.String
                        )
                        {
                            _accumulatedRefusal?.Append(refusalElement.GetString());
                        }

                        if (
                            firstChoice.TryGetProperty("delta", out var toolDelta)
                            && toolDelta.ValueKind == JsonValueKind.Object
                            && toolDelta.TryGetProperty("tool_calls", out var toolCallsElement)
                            && toolCallsElement.ValueKind == JsonValueKind.Array
                        )
                        {
                            AccumulateToolCalls(toolCallsElement);
                        }
                    }
                }
                catch (JsonException)
                {
                    // Ignore parsing errors for malformed JSON, this can happen in streaming.
                }
            }
        }

        private void AccumulateToolCalls(JsonElement toolCallDeltas)
        {
            foreach (var delta in toolCallDeltas.EnumerateArray())
            {
                if (delta.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var id = delta.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
                    ? idElement.GetString()
                    : null;

                var hasFunction = delta.TryGetProperty("function", out var function)
                    && function.ValueKind == JsonValueKind.Object;

                var name = hasFunction
                    && function.TryGetProperty("name", out var nameElement)
                    && nameElement.ValueKind == JsonValueKind.String
                        ? nameElement.GetString()
                        : null;

                int? index = delta.TryGetProperty("index", out var indexElement)
                    && indexElement.ValueKind == JsonValueKind.Number
                    && indexElement.TryGetInt32(out var parsedIndex)
                        ? parsedIndex
                        : null;

                var call = ResolveToolCall(index, id, name);
                _lastToolCall = call;

                if (!string.IsNullOrEmpty(id))
                {
                    call.Id = id;
                }

                if (delta.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String)
                {
                    call.Type = typeElement.GetString();
                }

                if (hasFunction)
                {
                    if (!string.IsNullOrEmpty(name))
                    {
                        call.Name = name;
                    }

                    if (
                        function.TryGetProperty("arguments", out var argsElement)
                        && argsElement.ValueKind == JsonValueKind.String
                    )
                    {
                        call.Arguments.Append(argsElement.GetString());
                    }
                }
            }
        }

        private StreamedToolCall ResolveToolCall(int? index, string? id, string? name)
        {
            if (index.HasValue)
            {
                foreach (var entry in _toolCalls)
                {
                    if (entry.Index == index.Value)
                    {
                        return entry;
                    }
                }

                var indexedCall = new StreamedToolCall { Index = index.Value };
                _toolCalls.Add(indexedCall);
                return indexedCall;
            }

            if (!string.IsNullOrEmpty(id))
            {
                foreach (var entry in _toolCalls)
                {
                    if (string.Equals(entry.Id, id, StringComparison.Ordinal))
                    {
                        return entry;
                    }
                }

                var idCall = new StreamedToolCall();
                _toolCalls.Add(idCall);
                return idCall;
            }

            if (
                _lastToolCall != null
                && (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(_lastToolCall.Name))
            )
            {
                return _lastToolCall;
            }

            var newCall = new StreamedToolCall();
            _toolCalls.Add(newCall);
            return newCall;
        }

        private static bool HasProperties(JsonElement element)
        {
            foreach (var _ in element.EnumerateObject())
            {
                return true;
            }

            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_completed)
            {
                _completed = true;
                _onComplete(_accumulatedContent?.ToString(), _usage, _responseOutput, _streamError, BuildToolCalls(), _model, _accumulatedRefusal?.ToString());
            }

            if (disposing)
            {
                _innerStream.Dispose();
            }
            base.Dispose(disposing);
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            _innerStream.Seek(offset, origin);

        public override void SetLength(long value) => _innerStream.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count) =>
            _innerStream.Write(buffer, offset, count);
    }
}

internal static partial class PostHogAILoggerExtensions
{
    [LoggerMessage(
        EventId = 2001,
        Level = LogLevel.Warning,
        Message = "Failed to read request content for PostHog AI capture."
    )]
    public static partial void LogRequestContentFailure(this ILogger logger, Exception ex);

    [LoggerMessage(
        EventId = 2002,
        Level = LogLevel.Warning,
        Message = "Failed to read response content for PostHog AI capture."
    )]
    public static partial void LogResponseContentFailure(this ILogger logger, Exception ex);

    [LoggerMessage(
        EventId = 2003,
        Level = LogLevel.Error,
        Message = "Error capturing PostHog AI event."
    )]
    public static partial void LogCaptureFailure(this ILogger logger, Exception ex);
}
