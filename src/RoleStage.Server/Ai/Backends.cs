using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using RoleStage.Data.Entities;

namespace RoleStage.Server.Ai;

internal static partial class AiText
{
    [GeneratedRegex(@"<think>[\s\S]*?</think>", RegexOptions.IgnoreCase)]
    private static partial Regex ThinkBlock();

    /// <summary>去掉推理模型回覆中的 &lt;think&gt; 段落。</summary>
    public static string StripThink(string s)
    {
        s = ThinkBlock().Replace(s, "");
        // 只有結尾標籤（開頭被伺服器吃掉）時，拿掉它之前的內容
        var i = s.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        return (i >= 0 ? s[(i + "</think>".Length)..] : s).Trim();
    }

    public static AiException FromStatus(HttpStatusCode status, string body)
    {
        var detail = body.Length > 300 ? body[..300] + "…" : body;
        return (int)status switch
        {
            429 => new AiException("rate_limited", "AI 來源回應使用量限制（429）"),
            529 or 503 => new AiException("unavailable", $"AI 來源暫時無法服務（{(int)status}）"),
            401 or 403 => new AiException("unavailable", $"AI 來源拒絕存取（{(int)status}），請檢查金鑰：{detail}"),
            404 => new AiException("unavailable", $"找不到 API 或模型（404），請檢查位址與模型名稱：{detail}"),
            _ => new AiException("error", $"AI 來源回應錯誤（{(int)status}）：{detail}") { Status = (int)status },
        };
    }
}

/// <summary>OpenAI 相容的 chat/completions（Ollama、vLLM、LM Studio、內部模型）。</summary>
public sealed class OpenAiCompatibleBackend(IHttpClientFactory http) : IAiBackend
{
    public AiProviderKind Kind => AiProviderKind.OpenAiCompatible;

    public Task<(string, int?, int?)> CompleteAsync(AiProvider p, string? apiKey, string model, string prompt, CancellationToken ct)
        => CompleteAsync(p, apiKey, model, new AiCall(prompt), ct);

    public async Task<(string, int?, int?)> CompleteAsync(AiProvider p, string? apiKey, string model, AiCall call, CancellationToken ct)
    {
        try { return await SendAsync(p, apiKey, model, call, call.Effort, ct); }
        // 不是推理模型的來源可能不認得 reasoning_effort：拿掉再試一次
        catch (AiException e) when (call.Effort != null && e.Status == 400 && e.Message.Contains("reasoning_effort", StringComparison.OrdinalIgnoreCase))
        {
            return await SendAsync(p, apiKey, model, call, null, ct);
        }
    }

    private async Task<(string, int?, int?)> SendAsync(AiProvider p, string? apiKey, string model, AiCall call, string? effort, CancellationToken ct)
    {
        var prompt = call.Prompt;
        var baseUrl = (p.Endpoint ?? "").TrimEnd('/');
        if (baseUrl.Length == 0) throw new AiException("unavailable", "沒有設定 API 位址");
        var url = baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase) ? baseUrl : baseUrl + "/chat/completions";
        var body = new JsonObject
        {
            ["model"] = model,
            ["stream"] = false,
            ["messages"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["content"] = call.Images is { Count: > 0 } imgs
                    ? new JsonArray(imgs.Select(i => (JsonNode)new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = "data:" + i.MediaType + ";base64," + i.Base64 } })
                        .Prepend(new JsonObject { ["type"] = "text", ["text"] = prompt }).ToArray())
                    : prompt,
            }),
        };
        if (effort != null) body["reasoning_effort"] = effort;
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        if (!string.IsNullOrEmpty(apiKey)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var res = await http.CreateClient("ai").SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw AiText.FromStatus(res.StatusCode, text);
        try
        {
            var j = JsonNode.Parse(text);
            var content = j?["choices"]?[0]?["message"]?["content"]?.GetValue<string>() ?? throw new AiException("bad_response", "回覆裡沒有 choices[0].message.content");
            var u = j?["usage"];
            return (AiText.StripThink(content), u?["prompt_tokens"]?.GetValue<int>(), u?["completion_tokens"]?.GetValue<int>());
        }
        catch (JsonException)
        {
            throw new AiException("bad_response", "回覆不是 JSON");
        }
    }
}

/// <summary>Anthropic Messages API。</summary>
public sealed class AnthropicBackend(IHttpClientFactory http) : IAiBackend
{
    public AiProviderKind Kind => AiProviderKind.Anthropic;

    public Task<(string, int?, int?)> CompleteAsync(AiProvider p, string? apiKey, string model, string prompt, CancellationToken ct)
        => CompleteAsync(p, apiKey, model, new AiCall(prompt), ct);

    public async Task<(string, int?, int?)> CompleteAsync(AiProvider p, string? apiKey, string model, AiCall call, CancellationToken ct)
    {
        try { return await SendAsync(p, apiKey, model, call, call.Effort, ct); }
        // 較舊的模型不支援 output_config.effort（回 400）：拿掉再試一次
        catch (AiException e) when (call.Effort != null && e.Status == 400 && (e.Message.Contains("effort", StringComparison.OrdinalIgnoreCase) || e.Message.Contains("output_config", StringComparison.OrdinalIgnoreCase)))
        {
            return await SendAsync(p, apiKey, model, call, null, ct);
        }
    }

    private async Task<(string, int?, int?)> SendAsync(AiProvider p, string? apiKey, string model, AiCall call, string? effort, CancellationToken ct)
    {
        var prompt = call.Prompt;
        if (string.IsNullOrEmpty(apiKey)) throw new AiException("unavailable", "沒有設定 API 金鑰");
        var baseUrl = string.IsNullOrWhiteSpace(p.Endpoint) ? "https://api.anthropic.com" : p.Endpoint!.TrimEnd('/');
        var body = new JsonObject
        {
            ["model"] = model,
            ["max_tokens"] = 4096,
            ["messages"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["content"] = call.Images is { Count: > 0 } imgs
                    ? new JsonArray(imgs.Select(i => (JsonNode)new JsonObject { ["type"] = "image", ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = i.MediaType, ["data"] = i.Base64 } })
                        .Append(new JsonObject { ["type"] = "text", ["text"] = prompt }).ToArray())
                    : prompt,
            }),
        };
        if (effort != null) body["output_config"] = new JsonObject { ["effort"] = effort };
        using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/v1/messages") { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        req.Headers.Add("x-api-key", apiKey);
        req.Headers.Add("anthropic-version", "2023-06-01");
        using var res = await http.CreateClient("ai").SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw AiText.FromStatus(res.StatusCode, text);
        try
        {
            var j = JsonNode.Parse(text);
            var parts = (j?["content"] as JsonArray ?? [])
                .Where(x => x?["type"]?.GetValue<string>() == "text")
                .Select(x => x?["text"]?.GetValue<string>() ?? "");
            var u = j?["usage"];
            // 有用到提示快取時，input_tokens 不含快取的部分，要加回來
            var input = u?["input_tokens"]?.GetValue<int>() is int i ? i + (u?["cache_creation_input_tokens"]?.GetValue<int>() ?? 0) + (u?["cache_read_input_tokens"]?.GetValue<int>() ?? 0) : (int?)null;
            return (string.Concat(parts).Trim(), input, u?["output_tokens"]?.GetValue<int>());
        }
        catch (JsonException)
        {
            throw new AiException("bad_response", "回覆不是 JSON");
        }
    }
}

/// <summary>
/// 以子行程呼叫這台電腦上已登入的 Claude Code（用訂閱額度）。提示由標準輸入送進去；
/// 關掉所有工具，並換掉它寫程式用的系統提示，避免干擾角色。
/// </summary>
public sealed class ClaudeCodeBackend(IWebHostEnvironment env) : IAiBackend
{
    public AiProviderKind Kind => AiProviderKind.ClaudeCode;

    public const string SystemPrompt = "Follow the instructions in the message exactly and reply with only what it asks for. Do not use tools.";

    public async Task<(string, int?, int?)> CompleteAsync(AiProvider p, string? apiKey, string model, string prompt, CancellationToken ct)
    {
        var exe = string.IsNullOrWhiteSpace(p.Endpoint) ? "claude" : p.Endpoint!.Trim();
        var args = new List<string> { "-p", "--output-format", "json", "--tools", "", "--system-prompt", SystemPrompt };
        if (!string.IsNullOrWhiteSpace(model)) { args.Add("--model"); args.Add(model); }
        var sandbox = Path.Combine(env.ContentRootPath, "data", "cli-sandbox");
        Directory.CreateDirectory(sandbox);
        var psi = new ProcessStartInfo
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = sandbox,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        // Windows 上 npm 安裝的 claude 是 .cmd，要經過 cmd.exe
        if (OperatingSystem.IsWindows() && !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            psi.FileName = "cmd.exe";
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(exe);
        }
        else
        {
            psi.FileName = exe;
        }
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new AiException("unavailable", $"無法執行 {exe}：{e.Message}。請確認已安裝 Claude Code 並登入。");
        }
        var stdout = proc.StandardOutput.ReadToEndAsync(ct);
        var stderr = proc.StandardError.ReadToEndAsync(ct);
        try
        {
            await proc.StandardInput.WriteAsync(prompt.AsMemory(), ct);
            proc.StandardInput.Close();
            await proc.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
        var outText = await stdout;
        var errText = await stderr;
        JsonNode? j;
        try
        {
            j = JsonNode.Parse(outText);
        }
        catch (JsonException)
        {
            var msg = (errText + " " + outText).Trim();
            msg = msg.Length > 300 ? msg[..300] + "…" : msg;
            throw new AiException("error", proc.ExitCode == 0
                ? "Claude Code 的輸出不是預期的 JSON 格式（版本太舊或執行檔不是 Claude Code？）：" + msg
                : $"Claude Code 結束碼 {proc.ExitCode}：{msg}");
        }
        var result = j?["result"]?.GetValue<string>() ?? "";
        if (j?["is_error"]?.GetValue<bool>() == true)
        {
            var low = result.ToLowerInvariant();
            throw new AiException(low.Contains("limit") ? "rate_limited" : "error", "Claude Code 回報錯誤：" + (result.Length > 300 ? result[..300] + "…" : result));
        }
        var u = j?["usage"];
        int? Num(string k) => u?[k] is JsonValue v && v.TryGetValue<int>(out var n) ? n : null;
        // input_tokens 只算沒有用到快取的部分（常常只有個位數）；加上寫入與讀取快取的部分才是整份提示的大小
        int? input = Num("input_tokens") is int i ? i + (Num("cache_creation_input_tokens") ?? 0) + (Num("cache_read_input_tokens") ?? 0) : null;
        return (result.Trim(), input, Num("output_tokens"));
    }
}
