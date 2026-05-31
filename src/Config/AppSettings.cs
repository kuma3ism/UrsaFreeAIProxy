namespace UrsaFreeAIProxy.Config;

public class AppSettings
{
    public AiSettings? Ai { get; set; }
    public ServerSettings? Server { get; set; }
    public LoggingSettings? Logging { get; set; }
}

public class AiSettings
{
    /// <summary>後方互換用。ApiKeysが空の場合にフォールバックとして使用される。</summary>
    public string? ApiKey { get; set; }

    /// <summary>複数APIキーのリスト。設定するとラウンドロビンでローテーションされる。</summary>
    public List<string>? ApiKeys { get; set; }

    public string Model { get; set; } = "gemini-1.5-flash";
    public int MaxRequestsPerMinute { get; set; } = 5;

    /// <summary>有効なAPIキー一覧を返す。ApiKeysが優先、なければApiKeyを使用。プレースホルダーは除外。</summary>
    public List<string> GetEffectiveApiKeys()
    {
        static bool IsValidKey(string k) =>
            !string.IsNullOrWhiteSpace(k) && !k.StartsWith("YOUR_GEMINI_API_KEY");

        if (ApiKeys != null && ApiKeys.Any(IsValidKey))
            return ApiKeys.Where(IsValidKey).ToList();

        if (!string.IsNullOrWhiteSpace(ApiKey) && IsValidKey(ApiKey))
            return new List<string> { ApiKey };

        return new List<string>();
    }
}

public class ServerSettings
{
    public int Port { get; set; } = 8080;
}

public class LoggingSettings
{
    public Dictionary<string, string>? LogLevel { get; set; }
}
