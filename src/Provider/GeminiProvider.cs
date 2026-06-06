using System.Net.Http.Headers;
using UrsaFreeAIProxy.Config;
using UrsaFreeAIProxy.Logging;
using UrsaFreeAIProxy.RateLimit;

namespace UrsaFreeAIProxy.Provider;

public class GeminiProvider
{
    private readonly GeminiConfig _config;
    private RateLimiter[] _rateLimiters;
    private readonly HttpClient _httpClient;
    private readonly ILogger _logger;
    private const string GeminiBaseUrl = "https://generativelanguage.googleapis.com";

    private int _keyIndex = 0;
    private readonly object _keyLock = new();

    public GeminiProvider(GeminiConfig config)
    {
        config.Validate();
        _config = config;
        _rateLimiters = config.ApiKeys
            .Select(_ => new RateLimiter(config.MaxRequestsPerMinute))
            .ToArray();
        _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(300) };
        _logger = LoggerProvider.GetLogger(nameof(GeminiProvider));
        _logger.LogInfo($"Loaded {_config.ApiKeys.Count} API key(s)");
    }

    public static string MaskKey(string key)
        => key.Length >= 8 ? $"...{key[^8..]}" : "****";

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

    /// <summary>
    /// リクエストをそのままGemini APIに転送する。
    /// APIキーのみラウンドロビンで差し替え、429/503/キー無効時は自動リトライ。
    /// </summary>
    public async Task<HttpResponseMessage> ForwardAsync(
        string pathAndQuery,
        byte[] body,
        CancellationToken cancellationToken = default)
    {
        var isStreaming = pathAndQuery.Contains(":streamGenerateContent", StringComparison.OrdinalIgnoreCase);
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

            if (rateLimiter.GetRequestsInLastMinute() >= _config.MaxRequestsPerMinute)
                _logger.LogInfo($"[WAIT] Rate limit reached for {keyLabel}. Waiting...");

            await rateLimiter.WaitForSlotAsync(cancellationToken);

            var separator = pathAndQuery.Contains('?') ? "&" : "?";
            var url = $"{GeminiBaseUrl}{pathAndQuery}{separator}key={apiKey}";

            var reqNum = rateLimiter.GetRequestsInLastMinute();
            _logger.LogInfo($"Proxy →→→ Gemini: [{(isStreaming ? "stream" : "request")}] [{reqNum}/{_config.MaxRequestsPerMinute} req/min] via {keyLabel}");

            var content = new ByteArrayContent(body);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            var httpRequest = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };

            HttpResponseMessage response;
            try
            {
                var completionOption = isStreaming
                    ? HttpCompletionOption.ResponseHeadersRead
                    : HttpCompletionOption.ResponseContentRead;
                response = await _httpClient.SendAsync(httpRequest, completionOption, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"[WARN] Connection error on {keyLabel} - next key ({attempts}/{initialKeyCount})", ex);
                continue;
            }

            if ((int)response.StatusCode == 429)
            {
                _logger.LogInfo($"[WARN] 429 on {keyLabel} - next key ({attempts}/{initialKeyCount})");
                response.Dispose();
                continue;
            }

            if ((int)response.StatusCode == 503)
            {
                _logger.LogWarning($"[WARN] 503 on {keyLabel} - next key ({attempts}/{initialKeyCount})");
                response.Dispose();
                if (attempts >= initialKeyCount && retryRound < MaxRetryRounds)
                {
                    retryRound++;
                    _logger.LogInfo($"[WAIT] All keys returned 503. Waiting 3s... (round {retryRound}/{MaxRetryRounds})");
                    await Task.Delay(3000, cancellationToken);
                    attempts = 0;
                    initialKeyCount = _config.ApiKeys.Count;
                }
                continue;
            }

            if ((int)response.StatusCode == 400)
            {
                var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
                response.Dispose();
                _logger.LogWarning($"[ERROR] 400 on {keyLabel}: {errorBody[..Math.Min(200, errorBody.Length)]}");

                if (errorBody.Contains("API_KEY_INVALID") || errorBody.Contains("API key not valid"))
                {
                    _logger.LogWarning($"[ERROR] Invalid key on {keyLabel} - removing from rotation");
                    RemoveApiKeyAtIndex(keyIdx);
                    initialKeyCount = Math.Max(0, initialKeyCount - 1);
                    continue;
                }

                // リクエスト自体の問題 → 他のキーで試しても意味がないのでそのまま返す
                var errorResponse = new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest);
                errorResponse.Content = new StringContent(errorBody, System.Text.Encoding.UTF8, "application/json");
                return errorResponse;
            }

            return response;
        }

        _logger.LogError("All API keys exhausted or removed.", null);
        throw new InvalidOperationException("All API keys are unavailable. Please try again later.");
    }

    private void RemoveApiKeyAtIndex(int index)
    {
        lock (_keyLock)
        {
            if (index < 0 || index >= _config.ApiKeys.Count) return;

            var removedKey = _config.ApiKeys[index];
            _config.ApiKeys.RemoveAt(index);

            var newLimiters = new List<RateLimiter>();
            for (int i = 0; i < _rateLimiters.Length; i++)
            {
                if (i != index) newLimiters.Add(_rateLimiters[i]);
            }
            _rateLimiters = newLimiters.ToArray();

            _keyIndex = _config.ApiKeys.Count > 0 ? _keyIndex % _config.ApiKeys.Count : 0;

            _logger.LogInfo($"Removed key {MaskKey(removedKey)}. Remaining: {_config.ApiKeys.Count}");
        }
    }

    public int GetCurrentRateLimit() => _rateLimiters.Sum(l => l.GetRequestsInLastMinute());
    public string GetModel() => _config.Model;
}

// Program.cs の --test モードで使用するDTO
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
