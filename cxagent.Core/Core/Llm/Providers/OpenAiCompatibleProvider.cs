using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CxAgent.Core.Models;

namespace CxAgent.Core.Llm.Providers;

/// <summary>
/// OpenAI Chat Completions wire driver. Its configurable baseUrl covers OpenAI, OpenRouter, Groq,
/// Together, vLLM, llama.cpp, LM Studio and any other OpenAI-compatible endpoint. Normalizes
/// StopReason/Usage at this boundary; the core never sees a raw vendor value.
/// </summary>
internal class OpenAiCompatibleProvider : ILlmProvider, IModelCatalog, IModelCatalogDetail, IThinkingProvider, IImageCapability
{
    private readonly HttpClient _client;
    private readonly string _model;
    private readonly string _baseUrl;
    private readonly string? _apiKey;
    private readonly IReadOnlyDictionary<string, string>? _extraHeaders;
    private readonly RetryPolicy _retry;
    /// <summary>See OpenAiProviderOptions.CacheControl. Read by ChatAsync and ChatStreamAsync when
    /// they build a request body.</summary>
    private readonly bool _cacheControl;
    /// <summary>Kept whole so <see cref="WithThinking"/> can clone with one field changed.</summary>
    private readonly OpenAiProviderOptions _options;
    /// <summary>Shared with every clone: the server's answer does not depend on the level.</summary>
    private readonly CapabilityCache _caps;
    private readonly ImageCapability _images;

    public string ProviderId { get; }
    public string DisplayName { get; }
    public string ModelId => _model;
    public bool SupportsToolCalling => true;
    public bool SupportsStreaming => true;

    /// <summary>
    /// The shared client. NO TIMEOUT — the cancellation token is the bound.
    ///
    /// <para>A bare <c>new HttpClient()</c> carries .NET's 100-second default, which was never a
    /// decision anyone made here. It does not bound a long generation: every request goes out with
    /// <see cref="System.Net.Http.HttpCompletionOption.ResponseHeadersRead"/>, so the clock covers
    /// only time-to-first-byte and stops once headers arrive. What it DOES kill is a request still
    /// waiting its turn — and that is exactly the case sub-agents create, since a single-slot local
    /// endpoint queues concurrent children at the socket while their clocks run.</para>
    ///
    /// <para>Worse, it is INDISTINGUISHABLE FROM ESCAPE. A client timeout raises
    /// <c>TaskCanceledException</c>, which is an <c>OperationCanceledException</c>, so a child killed
    /// by a busy endpoint reports "cancelled" and the user reads it as their own keypress.</para>
    ///
    /// <para>Cancellation already covers the hang it was nominally there for: the token reaches
    /// <c>SendAsync</c>, <c>ReadAsStreamAsync</c> and every <c>ReadLineAsync</c> of the stream loop,
    /// so Escape cuts a wedged server at any point. A human who can see a stuck row is a better judge
    /// of "this is not working" than a fixed number that cannot tell waiting from working.</para>
    /// </summary>
    protected static readonly HttpClient Shared = new() { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>
    /// The injected HttpClient, or null when this instance fell back to <see cref="Shared"/>.
    /// Clones re-pass the original argument so a clone never silently swaps out a test's fake handler.
    /// </summary>

    public OpenAiCompatibleProvider(OpenAiProviderOptions options) : this(options, new CapabilityCache(), new ImageCapability()) { }

    private OpenAiCompatibleProvider(OpenAiProviderOptions options, CapabilityCache caps, ImageCapability images)
    {
        _options = options;
        _caps = caps;
        _images = images;
        ProviderId = options.ProviderId;
        DisplayName = options.DisplayName;
        _model = options.Model;
        _baseUrl = options.BaseUrl.TrimEnd('/');
        _apiKey = options.ApiKey;
        _extraHeaders = options.ExtraHeaders;
        _client = options.Client ?? Shared;
        _retry = options.Retry ?? RetryPolicy.Default;
        _cacheControl = options.CacheControl;
    }

    public string? ThinkingLevel => _options.Thinking;
    /// <summary>OpenAI's answer is the configuration's, so it is known from the start; the
    /// others are known once their probe has answered.</summary>
    public ThinkingOptions? KnownThinkingOptions =>
        _options.Dialect == ReasoningDialect.OpenAi ? OpenAiOptions : _caps.Known;
    /// <summary>This provider at <paramref name="level"/>. VIRTUAL so a preset — Ollama — copies as
    /// itself, keeping what it adds over the base; the copy shares what the model said it offers.</summary>
    public virtual ILlmProvider WithThinking(string? level) => new OpenAiCompatibleProvider(this, level);

    /// <summary>A copy of <paramref name="other"/> at <paramref name="level"/>, for a subclass's own
    /// <see cref="WithThinking"/>.</summary>
    protected OpenAiCompatibleProvider(OpenAiCompatibleProvider other, string? level)
        : this(other._options with { Thinking = level }, other._caps, other._images) { }

    public bool? KnownCanSeeImages => _options.Images ?? _images.Known;

    public Task<bool?> CanSeeImagesAsync(CancellationToken ct = default) =>
        _options.Images is { } pinned ? Task.FromResult<bool?>(pinned) : _images.GetAsync(AskImagesAsync, ct);

    public Task<bool?> AskEndpointAsync(CancellationToken ct = default) => _images.AskAsync(AskImagesAsync, ct);

    /// <summary>
    /// Asks the endpoint whether the model sees images, in its own way: llama.cpp's <c>/props</c>,
    /// OpenRouter's model list. OpenAI has no route that says, and is left to the configuration.
    /// </summary>
    /// <param name="ct">Cancels the probe.</param>
    protected virtual async Task<bool?> AskImagesAsync(CancellationToken ct) => _options.Dialect switch
    {
        ReasoningDialect.OpenAi => null,
        ReasoningDialect.OpenRouter => await GetAsync("/models", ct) is { } list ? ImageCapability.ParseOpenRouterModels(list, _model) : null,
        _ => await GetAsync("/props", ct) is { } props ? ImageCapability.ParseLlamaProps(props) : null,
    };

    /// <summary>
    /// One GET for a capability, or null when the endpoint has no such route. A temporary refusal — a
    /// llama.cpp server still loading its model — throws, so the answer is asked again rather than kept.
    /// </summary>
    private async Task<string?> GetAsync(string path, CancellationToken ct)
    {
        var root = path == "/props" && _baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? _baseUrl[..^3] : _baseUrl;
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{root}{path}");
        Authorize(req);
        using var resp = await _client.SendAsync(req, ct).ConfigureAwait(false);
        if (ThinkingCapabilities.IsTemporary(resp.StatusCode)) throw new HttpRequestException($"{path} answered {(int)resp.StatusCode}");
        return resp.IsSuccessStatusCode ? await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false) : null;
    }

    /// <summary>
    /// Whether this request's images go as images: always when there are none to send, and otherwise
    /// unless the model is known not to see them. Asked only here, so a conversation without images
    /// never probes.
    /// </summary>
    private async Task<bool> SendImagesAsync(List<ChatMessage> messages, CancellationToken ct) =>
        !ImageCapability.AnyImages(messages) || await CanSeeImagesAsync(ct).ConfigureAwait(false) != false;

    /// <summary>A sent request's response, and what the user should hear of how it went.</summary>
    private sealed record Sent(HttpResponseMessage Response, string? Notice);

    /// <summary>
    /// Sends a request, and once more with each image's placeholder when the endpoint refused the images.
    ///
    /// <para>ONLY WHILE NOBODY KNOWS. An endpoint with no route that says — OpenAI's own, vLLM, LM Studio —
    /// is sent the image, and a text-only model behind it refuses the whole request, and would refuse every
    /// later turn the image stays in the context for. A 400, 415 or 422 to a request that carried images
    /// goes again without them. A model known to see images that refuses one has refused something else,
    /// and that is the error the user sees.</para>
    ///
    /// <para>THE ANSWER IS KEPT ONLY WHEN THE RESEND IS TAKEN. A 400 has many causes: a context past the
    /// window, a parameter the model does not take, a bad tool schema. Kept on the refusal alone, any of
    /// them would mark a vision model blind for the rest of the session. So a refusal that names an
    /// overflow is left to the agent, which compacts; a request whose images were already notes (their
    /// files gone) is not sent twice; and a resend refused too means the images were not the cause, so
    /// nothing is learned and the first refusal is the error shown.</para>
    /// </summary>
    /// <param name="messages">The conversation, to tell whether the request carries images.</param>
    /// <param name="body">The request body, with the images or with their placeholders.</param>
    /// <param name="ct">Cancels the request.</param>
    private async Task<Sent> SendAsync(List<ChatMessage> messages, Func<bool, string> body, CancellationToken ct)
    {
        var sendImages = await SendImagesAsync(messages, ct);
        var withImages = body(sendImages);
        try
        {
            return new(await LlmHttpRetry.SendWithRetryAsync(_client, () => BuildRequest(withImages), ProviderId, _retry, ct), null);
        }
        catch (LlmProviderException e) when (sendImages && KnownCanSeeImages is null && e.HttpStatus is 400 or 415 or 422
            && !ContextOverflow.IsOverflow(e.Message, e.HttpStatus, e.VendorBody)
            && body(false) is var without && without != withImages)
        {
            HttpResponseMessage resp;
            try
            {
                resp = await LlmHttpRetry.SendWithRetryAsync(_client, () => BuildRequest(without), ProviderId, _retry, ct);
            }
            catch (LlmProviderException)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e);
                throw;
            }
            _images.Learn(false);
            return new(resp, $"{ProviderId}:{_model} refused the request with its images, so they went as placeholders, "
                + "and will from now on. If this model never sees images, set images: false on the provider to skip that first try.");
        }
    }

    /// <summary>
    /// What this model offers, asked in the endpoint's own way: llama.cpp's <c>/props</c>,
    /// OpenRouter's model list, or — for OpenAI, which cannot be asked — the configuration's word.
    /// </summary>
    /// <param name="ct">Cancels the probe.</param>
    public Task<ThinkingOptions> GetThinkingOptionsAsync(CancellationToken ct = default) =>
        _options.Dialect switch
        {
            ReasoningDialect.OpenAi => Task.FromResult(OpenAiOptions),
            ReasoningDialect.OpenRouter => _caps.GetAsync(c => ProbeAsync("/models", ThinkingCapabilities.ParseOpenRouterModels, c), ct),
            _ => _caps.GetAsync(LlamaLevelsAsync, ct),
        };

    /// <summary>
    /// llama.cpp's levels: its template's switch from <c>/props</c>, and — for a template that reads
    /// a <c>reasoning_effort</c> — each effort the server accepts. Off leads, from the switch; the
    /// efforts replace on, which is only the template's own default effort under another name.
    /// </summary>
    private async Task<ThinkingOptions?> LlamaLevelsAsync(CancellationToken c)
    {
        var takesEffort = false;
        var levels = await ProbeAsync("/props", (json, _) =>
        {
            takesEffort = ThinkingCapabilities.LlamaTemplateTakesEffort(json);
            return ThinkingCapabilities.ParseLlamaProps(json);
        }, c);
        if (levels is not { Any: true } || !takesEffort) return levels;

        var efforts = await AcceptedEffortsAsync(c);
        return efforts.Count == 0 ? levels : new ThinkingOptions([ThinkingLevels.Off, .. efforts]);
    }

    /// <summary>
    /// The efforts the server's template accepts, asked of <c>/apply-template</c> with exactly the
    /// fields a request would send. Rendering is the only way to know: a template refuses a value it
    /// does not take by raising, which the server answers 500 — so any refusal, a missing route
    /// included, means "not this one", and a server that cannot be asked keeps off and on.
    /// </summary>
    private async Task<List<string>> AcceptedEffortsAsync(CancellationToken c)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(c);
        cts.CancelAfter(ThinkingCapabilities.Timeout);
        var root = _baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? _baseUrl[..^3] : _baseUrl;

        async Task<bool> Accepts(string effort)
        {
            var body = new JsonObject
            {
                ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "hi" }),
                ["chat_template_kwargs"] = LlamaEffortKwargs(effort),
            };
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{root}/apply-template")
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            Authorize(req);
            using var resp = await _client.SendAsync(req, cts.Token).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }

        var candidates = ThinkingCapabilities.LlamaEffortCandidates;
        var accepted = await Task.WhenAll(candidates.Select(Accepts)).ConfigureAwait(false);
        return [.. candidates.Where((_, i) => accepted[i])];
    }

    /// <summary>
    /// An effort with thinking on. Both, because a server can default <c>enable_thinking</c> either
    /// way, and a template may refuse an effort that contradicts it.
    /// </summary>
    private static JsonObject LlamaEffortKwargs(string effort) =>
        new() { ["enable_thinking"] = true, ["reasoning_effort"] = effort };

    private ThinkingOptions OpenAiOptions => _options.Reasoning
        ? new ThinkingOptions([ThinkingLevels.Minimal, ThinkingLevels.Low, ThinkingLevels.Medium, ThinkingLevels.High])
        : ThinkingOptions.None("OpenAI cannot say which models reason — set \"reasoning\": true on this instance if this one does");

    /// <summary>
    /// One bounded GET for what the endpoint takes. llama.cpp serves <c>/props</c> at the server
    /// root, beside — not under — <c>/v1</c>; OpenRouter's list sits under its API base.
    /// </summary>
    private async Task<ThinkingOptions?> ProbeAsync(string path, Func<string, string?, ThinkingOptions?> parse,
        CancellationToken c)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(c);
        cts.CancelAfter(ThinkingCapabilities.Timeout);
        var root = path == "/props" && _baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? _baseUrl[..^3] : _baseUrl;
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{root}{path}");
        Authorize(req);
        using var resp = await _client.SendAsync(req, cts.Token).ConfigureAwait(false);
        // A reply is an answer even when it says nothing useful: a server without the route (Ollama,
        // most gateways) is cached as "none" and asked once. A temporary refusal — a llama.cpp
        // server still loading its model — an exception or a timeout is asked again.
        if (ThinkingCapabilities.IsTemporary(resp.StatusCode)) return null;
        var unsaid = ThinkingOptions.None("the endpoint did not say what it accepts");
        return resp.IsSuccessStatusCode
            ? parse(await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false), _model) ?? unsaid
            : unsaid;
    }

    /// <summary>
    /// The fields that set the level, in this endpoint's dialect — or null, sending nothing, unless
    /// a level is set AND the endpoint said it takes that level: an unknown field is a 400 on strict
    /// servers, so a guess is never sent.
    /// </summary>
    private async Task<JsonObject?> ThinkingFieldsAsync(CancellationToken ct)
    {
        if (_options.Thinking is not { } level) return null;
        var options = await GetThinkingOptionsAsync(ct);
        if (!options.Any) return null;
        if (level == ThinkingLevels.Lowest) level = options.Levels[0];
        if (!options.Levels.Contains(level)) return null;

        return _options.Dialect switch
        {
            ReasoningDialect.OpenAi => new JsonObject { ["reasoning_effort"] = level },
            ReasoningDialect.OpenRouter => new JsonObject
            {
                ["reasoning"] = level switch
                {
                    ThinkingLevels.Off => new JsonObject { ["effort"] = "none" },
                    ThinkingLevels.On => new JsonObject { ["enabled"] = true },
                    _ => new JsonObject { ["effort"] = level },
                },
            },
            _ => level switch
            {
                ThinkingLevels.Off => new JsonObject { ["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false } },
                ThinkingLevels.On => new JsonObject { ["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = true } },
                _ => new JsonObject { ["chat_template_kwargs"] = LlamaEffortKwargs(level) },
            },
        };
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Virtual so <see cref="OllamaProvider"/> can return its own type — a base-typed clone would
    /// silently lose Ollama's native /api/tags model enumeration.
    /// </remarks>
    private HttpRequestMessage BuildRequest(string bodyJson)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/chat/completions")
        {
            Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
        };
        Authorize(req);
        return req;
    }

    /// <summary>
    /// The key and the configured headers, on every request this provider sends — the levels probe
    /// as much as a chat. ONE PLACE because a request that misses them is refused by a gateway that
    /// admits or routes by header — and a refused probe leaves the model offering no levels.
    /// </summary>
    private void Authorize(HttpRequestMessage req)
    {
        if (!string.IsNullOrEmpty(_apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        if (_extraHeaders is not null)
            foreach (var h in _extraHeaders) req.Headers.TryAddWithoutValidation(h.Key, h.Value);
    }

    public async Task<LlmResponse> ChatAsync(List<ChatMessage> messages,
        List<ToolDefinition>? tools, CancellationToken ct)
    {
        var thinking = await ThinkingFieldsAsync(ct);
        var sent = await SendAsync(messages, images => OpenAiWire.BuildRequestBody(_model, messages, tools, stream: false,
            cacheSystemPrompt: _cacheControl, thinking: thinking, sendImages: images).ToJsonString(), ct);
        using var resp = sent.Response;
        var json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        return OpenAiWire.ParseResponse(doc.RootElement);
    }

    public async IAsyncEnumerable<LlmStreamChunk> ChatStreamAsync(List<ChatMessage> messages,
        List<ToolDefinition>? tools, [EnumeratorCancellation] CancellationToken ct)
    {
        var thinking = await ThinkingFieldsAsync(ct);
        var sent = await SendAsync(messages, images => OpenAiWire.BuildRequestBody(_model, messages, tools, stream: true,
            cacheSystemPrompt: _cacheControl, thinking: thinking, sendImages: images).ToJsonString(), ct);
        using var resp = sent.Response;
        if (sent.Notice is { } notice) yield return new LlmStreamChunk(null, null, IsFinal: false) { Notice = notice };
        using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        string? finish = null;
        string? line;
        LlmUsage? usage = null;
        // A streamed tool call's `arguments` arrives as fragments across many chunks (a real capture
        // had 103 for one create_plan), so it must be reassembled here rather than parsed per-chunk.
        var toolAcc = new OpenAiWire.StreamingToolCallAccumulator();
        while ((line = await reader.ReadLineAsync(ct)) is not null)
        {
            if (line.Length == 0 || !line.StartsWith("data:")) continue;
            var data = line["data:".Length..].Trim();
            if (data == "[DONE]") break;

            // The stream_options.include_usage opt-in appends a final chunk with an EMPTY choices array
            // and a populated usage object — check for it before the normal choices[0] delta parse.
            if (OpenAiWire.TryParseUsageOnlyChunk(data, out var chunkUsage))
            {
                usage = chunkUsage;
                continue;
            }

            var d = OpenAiWire.ParseStreamDelta(data);
            if (d.Finish is not null) finish = d.Finish;

            // Returns EVERY completed call on the terminating chunk, each with its own arguments
            // joined. A turn may carry several; yielding only the first is how the rest were lost.
            var completedCalls = toolAcc.Accept(d.Delta, d.Finish);

            // THINKING FIRST: a server that sends reasoning and content in one delta reasoned before it wrote.
            if (d.Thinking is not null)
                yield return new LlmStreamChunk(null, null, IsFinal: false, ThinkingDelta: d.Thinking);

            if (d.Text is not null && completedCalls.Count == 0)
                yield return new LlmStreamChunk(d.Text, null, IsFinal: false);

            for (var i = 0; i < completedCalls.Count; i++)
                yield return new LlmStreamChunk(
                    i == 0 ? d.Text : null, completedCalls[i], IsFinal: false);
        }
        // The normalized stop reason rides the final chunk so the agent loop can AND it with its
        // own tool-call check. Trusting either alone is a known failure: some servers report "stop"
        // on a turn that carried tool calls.
        yield return new LlmStreamChunk(null, null, IsFinal: true, usage,
            OpenAiWire.NormalizeStopReason(finish));
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct) =>
        [.. (await ListModelDetailsAsync(ct)).Models.Select(m => m.Id)];

    /// <inheritdoc/>
    public virtual async Task<ModelCatalogResult> ListModelDetailsAsync(CancellationToken ct)
    {
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}/models");
            Authorize(req);

            using var resp = await _client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                return new ModelCatalogResult([], $"the endpoint answered {(int)resp.StatusCode} {resp.ReasonPhrase}");
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            return new ModelCatalogResult(ModelCatalogParse.Data(doc.RootElement));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return new ModelCatalogResult([], ex.Message); }
    }
}
