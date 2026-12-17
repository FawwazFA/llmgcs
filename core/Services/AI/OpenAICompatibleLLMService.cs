using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Pigeon_Uno.Core.Models.AI;

namespace Pigeon_Uno.Core.Services.AI;

/// <summary>
/// Base service for providers exposing OpenAI-compatible chat completions API.
/// </summary>
public abstract class OpenAICompatibleLLMService : ILLMService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly JsonSerializerOptions StructuredJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly AISettings _settings;
    private readonly Func<string> _apiKeyResolver;
    private readonly string _providerName;
    private readonly string _baseUrl;
    private readonly string _defaultModel;
    private DateTime? _lastSuccessAt;
    private DateTime? _lastFailureAt;
    private DateTime? _lastRequestAt;
    private string _lastError = string.Empty;
    private int _lastLatencyMs;
    private long _failedRequests;

    private const int MaxRetries = 2;
    private const int MaxRequestsPerMinute = 60;
    private static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(1);
    private readonly ConcurrentQueue<DateTime> _requestWindow = new();
    private readonly SemaphoreSlim _rateLimitGate = new(1, 1);

    protected OpenAICompatibleLLMService(
        HttpClient httpClient,
        AISettings settings,
        string providerName,
        Func<string> apiKeyResolver,
        string baseUrl,
        string defaultModel)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _providerName = providerName ?? "OpenAI-Compatible";
        _apiKeyResolver = apiKeyResolver ?? (() => string.Empty);
        _baseUrl = baseUrl?.TrimEnd('/') ?? throw new ArgumentNullException(nameof(baseUrl));
        _defaultModel = defaultModel ?? "gpt-4o-mini";
    }

    public bool IsAvailable => !string.IsNullOrWhiteSpace(GetApiKey());
    public string ProviderName => _providerName;

    public async Task<LLMResult> GenerateAsync(
        string prompt,
        LLMRole role = LLMRole.TelemetryAnalysis,
        CancellationToken ct = default)
    {
        return await ExecuteAsync(prompt, role, isStructured: false, ct);
    }

    public async Task<T?> GenerateStructuredAsync<T>(
        string prompt,
        LLMRole role = LLMRole.TelemetryAnalysis,
        CancellationToken ct = default) where T : class
    {
        var result = await ExecuteAsync(prompt, role, isStructured: true, ct);
        if (!result.Success || string.IsNullOrWhiteSpace(result.Text))
        {
            return null;
        }

        try
        {
            var jsonText = StructuredJsonHelper.NormalizeStructuredJson(result.Text);
            return JsonSerializer.Deserialize<T>(jsonText, StructuredJsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public async Task<bool> TestConnectionAsync(CancellationToken ct = default)
    {
        var result = await GenerateAsync("respond with ok", LLMRole.Fallback, ct);
        return result.Success;
    }

    public LLMHealthStatus GetHealthStatus()
    {
        var apiKeyConfigured = !string.IsNullOrWhiteSpace(GetApiKey());
        return new LLMHealthStatus
        {
            IsConnected = IsAvailable,
            PrimaryProvider = ProviderName,
            FallbackProvider = ProviderName,
            ActiveProvider = ProviderName,
            ActiveModel = ResolveModel(LLMRole.TelemetryAnalysis),
            PrimaryModel = ResolveModel(LLMRole.TelemetryAnalysis),
            FallbackModel = ResolveModel(LLMRole.Fallback),
            CircuitOpen = false,
            LastSuccessAt = _lastSuccessAt,
            LastFailureAt = _lastFailureAt,
            LastRequestAt = _lastRequestAt,
            FailedRequests = _failedRequests,
            PrimaryApiKeyConfigured = apiKeyConfigured,
            FallbackApiKeyConfigured = apiKeyConfigured,
            FallbackAvailable = apiKeyConfigured,
            LastLatencyMs = _lastLatencyMs,
            LastError = _lastError
        };
    }

    private async Task<LLMResult> ExecuteAsync(
        string prompt,
        LLMRole role,
        bool isStructured,
        CancellationToken ct)
    {
        if (!IsAvailable)
        {
            return LLMResult.Fail($"{_providerName} API key is not configured");
        }

        var apiKey = GetApiKey();
        var model = ResolveModel(role);
        var endpoint = $"{_baseUrl}/chat/completions";

        var includeResponseFormat = isStructured;
        var includeReasoningEffort = IsReasoningEffortModel(model);

        for (var attempt = 0; attempt <= MaxRetries; attempt++)
        {
            try
            {
                _lastRequestAt = DateTime.UtcNow;
                var sw = Stopwatch.StartNew();
                bool isShortRole = role == LLMRole.NaturalLanguageChat || role == LLMRole.VoiceIntent;
                int maxTokens = includeReasoningEffort
                    ? (isShortRole ? 1500 : 2500)
                    : (isShortRole ? 512 : 2048);

                var request = new ChatCompletionsRequest
                {
                    Model = model,
                    Messages = new[]
                    {
                        new ChatMessagePayload
                        {
                            Role = "user",
                            Content = prompt
                        }
                    },
                    MaxTokens = maxTokens,
                    Temperature = isStructured ? 0.1 : 0.7,
                    ReasoningEffort = includeReasoningEffort ? "low" : null,
                    ResponseFormat = includeResponseFormat
                        ? new ChatResponseFormat { Type = "json_object" }
                        : null
                };

                await WaitForRateLimitSlotAsync(ct);

                // Per-request timeout: 8-12 detik untuk Chat/Voice agar tidak block UI lama
                // saat internet mati. Analisis & mission planning diberi waktu lebih karena tidak real-time.
                var requestTimeoutSecs = isShortRole
                    ? (includeReasoningEffort || string.Equals(_providerName, "InferHub", StringComparison.OrdinalIgnoreCase) ? 12 : 8)
                    : 25;
                using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                requestCts.CancelAfter(TimeSpan.FromSeconds(requestTimeoutSecs));

                using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(request, JsonOptions),
                        Encoding.UTF8,
                        "application/json")
                };
                httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

                var response = await _httpClient.SendAsync(httpRequest, requestCts.Token);
                var content = await response.Content.ReadAsStringAsync(requestCts.Token);

                if (response.IsSuccessStatusCode)
                {
                    var parsed = JsonSerializer.Deserialize<ChatCompletionsResponse>(content, JsonOptions);
                    var text = parsed?.Choices?.Length > 0
                        ? parsed.Choices[0].Message.Content ?? string.Empty
                        : string.Empty;

                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        sw.Stop();
                        _lastSuccessAt = DateTime.UtcNow;
                        _lastLatencyMs = (int)sw.ElapsedMilliseconds;
                        _lastError = string.Empty;
                        return LLMResult.Ok(text, model, latencyMs: _lastLatencyMs);
                    }

                    _lastError = $"{_providerName} returned empty content (HTTP 200)";
                    if (attempt < MaxRetries)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(350 * (attempt + 1)), ct);
                        continue;
                    }
                }

                if (includeReasoningEffort &&
                    (int)response.StatusCode == 400 &&
                    content.Contains("reasoning_effort", StringComparison.OrdinalIgnoreCase))
                {
                    includeReasoningEffort = false;
                    continue;
                }

                if (includeResponseFormat &&
                    (int)response.StatusCode == 400 &&
                    content.Contains("response_format", StringComparison.OrdinalIgnoreCase))
                {
                    includeResponseFormat = false;
                    continue;
                }

                if (attempt < MaxRetries && ((int)response.StatusCode == 429 || (int)response.StatusCode >= 500))
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(450 * (attempt + 1)), ct);
                    continue;
                }

                _lastFailureAt = DateTime.UtcNow;
                _lastError = $"{_providerName} HTTP {(int)response.StatusCode}: {content}";
                _failedRequests++;
                return LLMResult.Fail($"{_providerName} HTTP {(int)response.StatusCode}: {content}", model);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (attempt < MaxRetries)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(450 * (attempt + 1)), ct);
                if (attempt == MaxRetries - 1)
                {
                    _lastFailureAt = DateTime.UtcNow;
                    _lastError = ex.Message;
                    _failedRequests++;
                    return LLMResult.Fail($"{_providerName} error: {ex.Message}", model);
                }
            }
            catch (Exception ex)
            {
                _lastFailureAt = DateTime.UtcNow;
                _lastError = ex.Message;
                _failedRequests++;
                return LLMResult.Fail($"{_providerName} error: {ex.Message}", model);
            }
        }

        _lastFailureAt = DateTime.UtcNow;
        _lastError = $"{_providerName}: max retries exceeded";
        _failedRequests++;
        return LLMResult.Fail($"{_providerName}: max retries exceeded", model);
    }

    private string GetApiKey()
    {
        try
        {
            return _apiKeyResolver.Invoke()?.Trim() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private string ResolveModel(LLMRole role)
    {
        var resolved = role switch
        {
            LLMRole.TelemetryAnalysis => _settings.Models.TelemetryAnalysis,
            LLMRole.AnomalyDetection => _settings.Models.AnomalyDetection,
            LLMRole.NaturalLanguageChat => _settings.Models.NaturalLanguageChat,
            LLMRole.MaintenancePrediction => _settings.Models.MaintenancePrediction,
            LLMRole.PerformanceScoring => _settings.Models.PerformanceScoring,
            LLMRole.BatteryPrediction => _settings.Models.BatteryPrediction,
            LLMRole.FlightSessionSummary => _settings.Models.FlightSessionSummary,
            LLMRole.VoiceIntent => _settings.Models.VoiceIntent,
            LLMRole.MissionPlanning => _settings.Models.MissionPlanning,
            LLMRole.Fallback => _settings.Models.Fallback,
            _ => _settings.Models.TelemetryAnalysis
        };

        if (string.IsNullOrWhiteSpace(resolved))
        {
            return _defaultModel;
        }

        // Pilot Intelligence Assistant (PIA) defaults are OpenRouter model IDs. When a direct provider
        // provider is selected, keep the connection usable unless the user
        // explicitly supplies a provider-native model name.
        if (!IsConfiguredModelCompatible(resolved))
        {
            return _defaultModel;
        }

        return resolved;
    }

    private bool IsConfiguredModelCompatible(string model)
    {
        if (string.Equals(_providerName, "OpenAI", StringComparison.OrdinalIgnoreCase))
        {
            return !model.Contains('/', StringComparison.Ordinal);
        }

        if (string.Equals(_providerName, "Groq", StringComparison.OrdinalIgnoreCase))
        {
            return !model.Contains('/', StringComparison.Ordinal);
        }

        if (string.Equals(_providerName, "InferHub", StringComparison.OrdinalIgnoreCase))
        {
            // Reject OpenRouter-only defaults so InferHub uses its recommended alias/model when switching providers.
            return !string.Equals(model, AIModelsConfig.DefaultOpenRouterModel, StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(model, AIModelsConfig.LegacyUnavailableOpenRouterModel, StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(model, "openrouter/free", StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }

    private async Task WaitForRateLimitSlotAsync(CancellationToken ct)
    {
        while (true)
        {
            TimeSpan delay;
            await _rateLimitGate.WaitAsync(ct);
            try
            {
                var now = DateTime.UtcNow;
                while (_requestWindow.TryPeek(out var ts) && (now - ts) >= RateLimitWindow)
                {
                    _requestWindow.TryDequeue(out _);
                }

                if (_requestWindow.Count < MaxRequestsPerMinute)
                {
                    _requestWindow.Enqueue(now);
                    return;
                }

                delay = _requestWindow.TryPeek(out var oldest)
                    ? RateLimitWindow - (now - oldest)
                    : TimeSpan.FromMilliseconds(100);

                if (delay < TimeSpan.FromMilliseconds(50))
                {
                    delay = TimeSpan.FromMilliseconds(50);
                }
            }
            finally
            {
                _rateLimitGate.Release();
            }

            await Task.Delay(delay, ct);
        }
    }

    private static string StripMarkdownCodeBlocks(string text)
        => StructuredJsonHelper.StripMarkdownCodeBlocks(text);

    private static bool IsReasoningEffortModel(string model)
    {
        if (string.IsNullOrWhiteSpace(model)) return false;
        var lower = model.Trim().ToLowerInvariant();
        return lower.Contains("gpt-5", StringComparison.Ordinal) ||
               lower.StartsWith("o1", StringComparison.Ordinal) ||
               lower.StartsWith("o3", StringComparison.Ordinal) ||
               lower.StartsWith("o4", StringComparison.Ordinal) ||
               lower.Contains("/o1", StringComparison.Ordinal) ||
               lower.Contains("/o3", StringComparison.Ordinal) ||
               lower.Contains("/o4", StringComparison.Ordinal);
    }

    private sealed class ChatCompletionsRequest
    {
        [JsonPropertyName("model")]
        public string Model { get; set; } = string.Empty;

        [JsonPropertyName("messages")]
        public ChatMessagePayload[] Messages { get; set; } = Array.Empty<ChatMessagePayload>();

        [JsonPropertyName("temperature")]
        public double Temperature { get; set; }

        [JsonPropertyName("max_tokens")]
        public int MaxTokens { get; set; }

        [JsonPropertyName("reasoning_effort")]
        public string? ReasoningEffort { get; set; }

        [JsonPropertyName("response_format")]
        public ChatResponseFormat? ResponseFormat { get; set; }
    }

    private sealed class ChatMessagePayload
    {
        [JsonPropertyName("role")]
        public string Role { get; set; } = "user";

        [JsonPropertyName("content")]
        public string Content { get; set; } = string.Empty;
    }

    private sealed class ChatResponseFormat
    {
        [JsonPropertyName("type")]
        public string Type { get; set; } = "json_object";
    }

    private sealed class ChatCompletionsResponse
    {
        [JsonPropertyName("choices")]
        public ChatChoice[]? Choices { get; set; }
    }

    private sealed class ChatChoice
    {
        [JsonPropertyName("message")]
        public ChatMessagePayload Message { get; set; } = new();
    }
}

public sealed class OpenAIService : OpenAICompatibleLLMService
{
    public OpenAIService(HttpClient httpClient, AISettings settings, Func<string> apiKeyResolver)
        : base(httpClient, settings, "OpenAI", apiKeyResolver, "https://api.openai.com/v1", "gpt-4o-mini")
    {
    }

    public OpenAIService(HttpClient httpClient, AISettings settings, string apiKey)
        : this(httpClient, settings, () => apiKey)
    {
    }
}

public sealed class GroqService : OpenAICompatibleLLMService
{
    public GroqService(HttpClient httpClient, AISettings settings, Func<string> apiKeyResolver)
        : base(httpClient, settings, "Groq", apiKeyResolver, "https://api.groq.com/openai/v1", "llama-3.1-8b-instant")
    {
    }

    public GroqService(HttpClient httpClient, AISettings settings, string apiKey)
        : this(httpClient, settings, () => apiKey)
    {
    }
}

/// <summary>
/// InferHub (https://api.inferhub.dev/v1) OpenAI-compatible LLM client.
/// Defaults to gpt-5.4-mini for accurate structured mission planning and low-latency chat.
/// </summary>
public sealed class InferHubService : OpenAICompatibleLLMService
{
    public const string DefaultBaseUrl = "https://api.inferhub.dev/v1";

    public InferHubService(HttpClient httpClient, AISettings settings, Func<string> apiKeyResolver)
        : base(
            httpClient,
            settings,
            "InferHub",
            apiKeyResolver,
            ResolveBaseUrl(settings),
            AIModelsConfig.DefaultInferHubModel)
    {
    }

    public InferHubService(HttpClient httpClient, AISettings settings, string apiKey)
        : this(httpClient, settings, () => apiKey)
    {
    }

    private static string ResolveBaseUrl(AISettings settings)
    {
        if (string.Equals(settings.Provider, "InferHub", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            return settings.BaseUrl.TrimEnd('/');
        }

        return DefaultBaseUrl;
    }
}
