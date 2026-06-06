using System.Net;
using System.Text;
using System.Text.Json;
using UrsaFreeAIProxy.Config;
using UrsaFreeAIProxy.Logging;
using UrsaFreeAIProxy.Provider;

namespace UrsaFreeAIProxy.Server;

public class ContinueIntegrationServer
{
    private const int MaxConcurrentRequests = 8;

    private readonly GeminiProvider _provider;
    private readonly int _port;
    private HttpListener? _listener;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _requestSemaphore = new(MaxConcurrentRequests, MaxConcurrentRequests);

    public ContinueIntegrationServer(GeminiConfig config, int port = 9090)
    {
        _provider = new GeminiProvider(config);
        _port = port;
        _logger = LoggerProvider.GetLogger(nameof(ContinueIntegrationServer));
    }

    public async Task StartAsync()
    {
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://+:{_port}/");
        _listener.Start();
        Console.WriteLine($"🚀 Server started on http://localhost:{_port}");
        Console.WriteLine($"📝 Default Model: {_provider.GetModel()}");
        Console.WriteLine($"✅ Ready to proxy Gemini API requests");

        while (_listener.IsListening)
        {
            try
            {
                var context = await _listener.GetContextAsync();
                _ = HandleRequestWithConcurrencyLimitAsync(context);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
            }
        }
    }

    private async Task HandleRequestWithConcurrencyLimitAsync(HttpListenerContext context)
    {
        if (!await _requestSemaphore.WaitAsync(TimeSpan.Zero))
        {
            try
            {
                context.Response.StatusCode = 503;
                context.Response.ContentType = "application/json";
                var json = JsonSerializer.Serialize(new
                {
                    error = new { message = "Server is busy. Please retry shortly.", type = "server_busy" }
                });
                var bytes = Encoding.UTF8.GetBytes(json);
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes);
            }
            finally
            {
                context.Response.Close();
            }
            return;
        }

        try
        {
            await HandleRequestAsync(context);
        }
        finally
        {
            _requestSemaphore.Release();
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext context)
    {
        var path = context.Request.Url?.PathAndQuery ?? "";

        try
        {
            // ヘルスチェック
            if (path == "/health")
            {
                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/json";
                var json = JsonSerializer.Serialize(new
                {
                    status = "ok",
                    model = _provider.GetModel(),
                    requestsInLastMinute = _provider.GetCurrentRateLimit()
                });
                var bytes = Encoding.UTF8.GetBytes(json);
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes);
                return;
            }

            _logger.LogInfo($"Continue →→→ Proxy: {context.Request.HttpMethod} {path}");

            // リクエストボディをそのまま読み込む
            using var ms = new MemoryStream();
            await context.Request.InputStream.CopyToAsync(ms);
            var body = ms.ToArray();

            // Geminiへ転送
            using var geminiResponse = await _provider.ForwardAsync(path, body);

            // ステータスコードをそのままコピー
            context.Response.StatusCode = (int)geminiResponse.StatusCode;

            // Content-Typeをコピー
            var contentType = geminiResponse.Content.Headers.ContentType?.ToString();
            if (!string.IsNullOrEmpty(contentType))
                context.Response.ContentType = contentType;

            var isStreaming = path.Contains(":streamGenerateContent", StringComparison.OrdinalIgnoreCase);

            if (isStreaming)
            {
                // ストリーミング: レスポンスをそのままながす
                context.Response.Headers.Add("Cache-Control", "no-cache");
                context.Response.Headers.Add("X-Accel-Buffering", "no");
                var responseStream = await geminiResponse.Content.ReadAsStreamAsync();
                await responseStream.CopyToAsync(context.Response.OutputStream);
                _logger.LogInfo($"Proxy ←←← Continue: stream forwarded");
            }
            else
            {
                // 非ストリーミング: ボディをそのままコピー
                var responseBytes = await geminiResponse.Content.ReadAsByteArrayAsync();
                context.Response.ContentLength64 = responseBytes.Length;
                await context.Response.OutputStream.WriteAsync(responseBytes);
                _logger.LogInfo($"Proxy ←←← Continue: response forwarded ({responseBytes.Length} bytes)");
            }
        }
        catch (Exception ex)
        {
            context.Response.StatusCode = 500;
            context.Response.ContentType = "application/json";
            var json = JsonSerializer.Serialize(new
            {
                error = new { message = ex.Message, type = "server_error" }
            });
            var bytes = Encoding.UTF8.GetBytes(json);
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes);
            _logger.LogError($"Proxy error on {path}", ex);
        }
        finally
        {
            context.Response.Close();
        }
    }

    public void Stop() => _listener?.Stop();
}
