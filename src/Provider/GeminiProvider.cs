using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using UrsaFreeAIProxy.Config;
using UrsaFreeAIProxy.Logging;
using UrsaFreeAIProxy.RateLimit;

namespace UrsaFreeAIProxy.Provider;

/// <summary>Intermediate model for passing OpenAI messages to the Gemini API</summary>
public record GeminiChatMessage(string Role, string Content);

/// <summary>A single streamed chunk from Gemini</summary>
public record GeminiStreamChunk(string? Text, string? FinishReason, int? TotalTokenCount);

public class GeminiProvider
{
    private readonly GeminiConfig _config;
    private RateLimiter[] _rateLimiters;
    private readonly HttpClient _httpClient;
    private readonly ILogger _logger;
    private readonly JsonSerializerOptions _parseOptions = new() { PropertyNameCaseInsensitive = true };
    private const string BaseUrl = "https://generativelanguage.googleapis.com/v1beta/models";

    // Round-robin counter
    private int _keyIndex = 0;
    private readonly object _keyLock = new();

    public GeminiProvider(GeminiConfig config)
    {
        config.Validate();
        _config = config;
        _rateLimiters = config.ApiKeys
            .Select(_ => new RateLimiter(config.MaxRequestsPerMinute))
            .ToArray();
        _httpClient = new HttpClient();
        // Set timeout to 5 minutes (300 seconds) to handle slow API responses
        _httpClient.Timeout = TimeSpan.FromSeconds(300);
        _logger = LoggerProvider.GetLogger(nameof(GeminiProvider));
        _logger.LogInfo($"Loaded {_config.ApiKeys.Count} API key(s)");
    }

    /// <summary>Returns the last 8 characters of an API key (for log display)</summary>
    private static string MaskKey(string key)
        => key.Length >= 8 ? $"...{key[^8..]}" : "****";

    /// <summary>Returns the next API key in round-robin order</summary>
    private (string key, int index) GetNextApiKey()
    {
        lock (_keyLock)
        {
            if (_config.ApiKeys == null || _config.ApiKeys.Count == 0)
                throw new InvalidOperationException("No API keys available");

            var index = _keyIndex % _config.ApiKeys.Count;
            var key = _config.ApiKeys[index];
            _keyIndex++;
            return (key, index);
        }
    }

    /// <summary>メッセージリストからGemini APIリクエストオブジェクトを構築する</summary>
    private object BuildRequest(IEnumerable<GeminiChatMessage> messages)
    {
        var messageList = messages.ToList();

        var systemMessages = messageList.Where(m => m.Role == "system").ToList();
        var chatMessages = messageList.Where(m => m.Role != "system").ToList();

        var contents = chatMessages
            .Where(m => !string.IsNullOrWhiteSpace(m.Content))
            .Select(m => new
            {
                role = m.Role == "assistant" ? "model" : "user",
                parts = new[] { new { text = m.Content } }
            }).ToArray();

        if (systemMessages.Any())
        {
            var systemText = string.Join("\n", systemMessages.Select(m => m.Content));
            return new
            {
                system_instruction = new { parts = new[] { new { text = systemText } } },
                contents
            };
        }

        return new { contents };
    }

    /// <summary>Sends a multi-turn conversation (non-streaming)</summary>
    public async Task<GeminiResponse> SendMessagesAsync(
        IEnumerable<GeminiChatMessage> messages,
        CancellationToken cancellationToken = default)
    {
        var request = BuildRequest(messages);
        var messageList = messages.ToList();
        var chatCount = messageList.Count(m => m.Role != "system");
        var sysCount = messageList.Count(m => m.Role == "system");
        _logger.LogDebug($"Sending {chatCount} message(s) to [{_config.Model}] (system: {sysCount})");
        return await SendRequestAsync(request, cancellationToken);
    }

    /// <summary>Sends a multi-turn conversation (real streaming via streamGenerateContent)</summary>
    public IAsyncEnumerable<GeminiStreamChunk> SendMessagesStreamAsync(
        IEnumerable<GeminiChatMessage> messages,
        CancellationToken cancellationToken = default)
    {
        var request = BuildRequest(messages);
        return StreamChunksAsync(request, cancellationToken);
    }

    private async IAsyncEnumerable<GeminiStreamChunk> StreamChunksAsync(
        object request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var response = await GetStreamingResponseAsync(request, cancellationToken);

        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);

        while (!reader.EndOfStream && !cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync() ?? "";
            if (!line.StartsWith("data: ")) continue;

            var json = line[6..];

            GeminiResponse? chunk;
            try { chunk = JsonSerializer.Deserialize<GeminiResponse>(json, _parseOptions); }
            catch { continue; }

            if (chunk == null) continue;

            var candidate = chunk.Candidates?.FirstOrDefault();
            var text = candidate?.Content?.Parts?.FirstOrDefault()?.Text;
            var finishReason = candidate?.FinishReason;
            var tokens = chunk.UsageMetadata?.TotalTokenCount;

            yield return new GeminiStreamChunk(text, finishReason, tokens);
        }

        response.Dispose();
    }

    /// <summary>streamGenerateContent エンドポイントへの接続を確立して返す（リトライあり）</summary>
    private async Task<HttpResponseMessage> GetStreamingResponseAsync(
        object request,
        CancellationToken cancellationToken)
    {
        var initialKeyCount = _config.ApiKeys.Count;
        var attempts = 0;
        var retryRound = 0;
        const int MaxRetryRounds = 2;

        while (_config.ApiKeys.Count > 0 && attempts < initialKeyCount)
        {
            attempts++;
            var (apiKey, keyIdx) = GetNextApiKey();
            if (keyIdx >= _rateLimiters.Length) continue;

            var rateLimiter = _rateLimiters[keyIdx];
            var keyLabel = $"key[{keyIdx}]({MaskKey(apiKey)})";
            var url = $"{BaseUrl}/{_config.Model}:streamGenerateContent?alt=sse&key={apiKey}";

            if (rateLimiter.GetRequestsInLastMinute() >= _config.MaxRequestsPerMinute)
                _logger.LogInfo($"[WAIT] Rate limit reached for {keyLabel}. Waiting for slot...");

            await rateLimiter.WaitForSlotAsync(cancellationToken);

            var reqNum = rateLimiter.GetRequestsInLastMinute();
            _logger.LogInfo($"Proxy →→→ AiModel: [stream] [{_config.Model}] [{reqNum}/{_config.MaxRequestsPerMinute} req/min] via {keyLabel}");

            var content = new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json");
            var httpRequest = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };

            HttpResponseMessage response;
            try
            {
                // ResponseHeadersRead でヘッダー受信後すぐに返す（ストリーミングに必須）
                response = await _httpClient.SendAsync(
                    httpRequest,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"[WARN] Connection error on {keyLabel} - switching to next key ({attempts}/{initialKeyCount})", ex);
                continue;
            }

            if ((int)response.StatusCode == 429)
            {
                _logger.LogInfo($"[WARN] 429 on {keyLabel} - switching to next key ({attempts}/{initialKeyCount})");
                response.Dispose();
                continue;
            }

            if ((int)response.StatusCode == 503)
            {
                _logger.LogWarning($"[WARN] 503 on {keyLabel} - switching to next key ({attempts}/{initialKeyCount})");
                response.Dispose();
                if (attempts >= initialKeyCount && retryRound < MaxRetryRounds)
                {
                    retryRound++;
                    _logger.LogInfo($"[WAIT] All keys returned 503 (Gemini overloaded). Waiting 3s... (round {retryRound}/{MaxRetryRounds})");
                    await Task.Delay(3000, cancellationToken);
                    attempts = 0;
                    initialKeyCount = _config.ApiKeys.Count;
                }
                continue;
            }

            if ((int)response.StatusCode == 400)
            {
                var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogWarning($"[ERROR] 400 on {keyLabel} - body: {errorBody}");
                response.Dispose();
                if (errorBody.Contains("API_KEY_INVALID") || errorBody.Contains("API key not valid"))
                {
                    _logger.LogWarning($"[ERROR] Invalid key detected on {keyLabel} - removing from rotation");
                    RemoveApiKeyAtIndex(keyIdx);
                    initialKeyCount = Math.Max(0, initialKeyCount - 1);
                }
                else
                {
                    _logger.LogWarning($"[WARN] 400 on {keyLabel} but key may be valid - skipping for this request");
                }
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning($"[WARN] {(int)response.StatusCode} on {keyLabel} - switching to next key ({attempts}/{initialKeyCount})");
                response.Dispose();
                continue;
            }

            return response;
        }

        _logger.LogError("All API keys exhausted or removed. Please add more keys or wait.", null);
        throw new InvalidOperationException("All API keys are unavailable. Please try again later.");
    }

    /// <summary>Sends a single message (for /chat endpoint backward compatibility)</summary>
    public async Task<GeminiResponse> SendMessageAsync(string message, CancellationToken cancellationToken = default)
    {
        _logger.LogDebug($"Sending message: {message.Substring(0, Math.Min(50, message.Length))}...");

        var request = new
        {
            contents = new[]
            {
                new { parts = new[] { new { text = message } } }
            }
        };

        return await SendRequestAsync(request, cancellationToken);
    }

    private async Task<GeminiResponse> SendRequestAsync(object request, CancellationToken cancellationToken)
    {
        // Try each key in turn; give up if all keys fail. If a key returns 400, remove it from rotation.
        var initialKeyCount = _config.ApiKeys.Count;
        var attempts = 0;
        var retryRound = 0;
        const int MaxRetryRounds = 2; // 503全滅時の最大再試行ラウンド数

        while (_config.ApiKeys.Count > 0 && attempts < initialKeyCount)
        {
            attempts++;
            var (apiKey, keyIdx) = GetNextApiKey();
            // If concurrency removed the key, retry
            if (keyIdx >= _rateLimiters.Length)
            {
                continue;
            }

            var rateLimiter = _rateLimiters[keyIdx];
            var currentRequests = rateLimiter.GetRequestsInLastMinute();
            var keyLabel = $"key[{keyIdx}]({MaskKey(apiKey)})";
            var url = $"{BaseUrl}/{_config.Model}:generateContent?key={apiKey}";

            _logger.LogDebug($"Rate limit status for {keyLabel}: {currentRequests}/{_config.MaxRequestsPerMinute}");
            if (currentRequests >= _config.MaxRequestsPerMinute)
            {
                _logger.LogInfo($"[WAIT] Rate limit reached for {keyLabel} ({currentRequests}/{_config.MaxRequestsPerMinute}). Waiting for slot...");
            }

            await rateLimiter.WaitForSlotAsync(cancellationToken);
            _logger.LogDebug($"Rate limit slot acquired for {keyLabel}");

            try
            {
                var reqNum = rateLimiter.GetRequestsInLastMinute();
                _logger.LogInfo($"Proxy →→→ AiModel: [{_config.Model}] [{reqNum}/{_config.MaxRequestsPerMinute} req/min] via {keyLabel}");
                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                var response = await _httpClient.PostAsJsonAsync(url, request, cancellationToken);
                stopwatch.Stop();

                if ((int)response.StatusCode == 429)
                {
                    _logger.LogInfo($"[WARN] 429 on {keyLabel} - switching to next key ({attempts}/{initialKeyCount})");
                    continue;
                }

                if ((int)response.StatusCode == 503)
                {
                    _logger.LogWarning($"[WARN] 503 on {keyLabel} - switching to next key ({attempts}/{initialKeyCount})");
                    // 503 はGemini全体の過負荷の可能性が高い。全キー503なら少し待って再試行
                    if (attempts >= initialKeyCount && retryRound < MaxRetryRounds)
                    {
                        retryRound++;
                        _logger.LogInfo($"[WAIT] All keys returned 503 (Gemini overloaded). Waiting 3s... (round {retryRound}/{MaxRetryRounds})");
                        await Task.Delay(3000, cancellationToken);
                        attempts = 0;
                        initialKeyCount = _config.ApiKeys.Count;
                    }
                    continue;
                }

                if ((int)response.StatusCode == 400)
                {
                    var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
                    _logger.LogWarning($"[ERROR] 400 on {keyLabel} - body: {errorBody}");
                    // 400 はキー無効の場合もあるが、リクエストの問題の場合もある。
                    // キー無効を示すエラーコードが含まれる場合のみ削除
                    if (errorBody.Contains("API_KEY_INVALID") || errorBody.Contains("API key not valid"))
                    {
                        _logger.LogWarning($"[ERROR] Invalid key detected on {keyLabel} - removing from rotation");
                        RemoveApiKeyAtIndex(keyIdx);
                        initialKeyCount = Math.Max(0, initialKeyCount - 1);
                    }
                    else
                    {
                        // キーは有効だがリクエストの問題の可能性があるのでキーは履いたまま次のキーへ
                        _logger.LogWarning($"[WARN] 400 on {keyLabel} but key may be valid - skipping for this request");
                    }
                    continue;
                }

                response.EnsureSuccessStatusCode();
                _logger.LogInfo($"Proxy ←←← AiModel: [{_config.Model}] response via {keyLabel} ({stopwatch.ElapsedMilliseconds}ms)");

                var result = await response.Content.ReadFromJsonAsync<GeminiResponse>(cancellationToken: cancellationToken);
                return result ?? throw new InvalidOperationException("Failed to parse response");
            }
            catch (OperationCanceledException ex) when (ex.InnerException is TimeoutException or IOException)
            {
                _logger.LogWarning($"[WARN] Timeout/connection error on {keyLabel} ({ex.GetType().Name}) - switching to next key ({attempts}/{initialKeyCount})", ex);
                if (attempts < initialKeyCount) continue;
                throw new InvalidOperationException($"All API keys failed due to timeout/connection errors", ex);
            }
            catch (HttpRequestException ex) when (ex.InnerException is TimeoutException or IOException)
            {
                _logger.LogWarning($"[WARN] Timeout/connection error on {keyLabel} (HttpRequestException) - switching to next key ({attempts}/{initialKeyCount})", ex);
                if (attempts < initialKeyCount) continue;
                throw new InvalidOperationException($"All API keys failed due to timeout/connection errors", ex);
            }
            catch (InvalidOperationException)
            {
                throw;
            }
            catch (HttpRequestException ex)
            {
                _logger.LogError($"Failed to call [{_config.Model}] with {keyLabel}", ex);
                throw new InvalidOperationException($"Failed to call API: {ex.Message}", ex);
            }
        }

        _logger.LogError("All API keys exhausted or removed. Please add more keys or wait.", null);
        throw new InvalidOperationException("All API keys are unavailable. Please try again later.");
    }

    private void RemoveApiKeyAtIndex(int index)
    {
        lock (_keyLock)
        {
            if (index < 0 || index >= _config.ApiKeys.Count)
                return;

            var removedKey = _config.ApiKeys[index];
            _config.ApiKeys.RemoveAt(index);

            var newLimiters = new List<RateLimiter>();
            for (int i = 0; i < _rateLimiters.Length; i++)
            {
                if (i == index) continue;
                newLimiters.Add(_rateLimiters[i]);
            }

            _rateLimiters = newLimiters.ToArray();

            if (_config.ApiKeys.Count > 0)
                _keyIndex = _keyIndex % _config.ApiKeys.Count;
            else
                _keyIndex = 0;

            _logger.LogInfo($"Removed API key {MaskKey(removedKey)} from rotation. Remaining keys: {_config.ApiKeys.Count}");
        }
    }

    public int GetCurrentRateLimit() => _rateLimiters.Sum(limiter => limiter.GetRequestsInLastMinute());
    public string GetModel() => _config.Model;
}

public class GeminiResponse
{
    public GeminiContent[]? Candidates { get; set; }
    public GeminiUsageMetadata? UsageMetadata { get; set; }
}

public class GeminiContent
{
    public GeminiContentBody? Content { get; set; }
    public string? FinishReason { get; set; }
}

public class GeminiContentBody
{
    public GeminiPart[]? Parts { get; set; }
}

public class GeminiPart
{
    public string? Text { get; set; }
}

public class GeminiUsageMetadata
{
    public int PromptTokenCount { get; set; }
    public int CandidatesTokenCount { get; set; }
    public int TotalTokenCount { get; set; }
}
