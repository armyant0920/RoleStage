using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Infrastructure;

namespace RoleStage.Server.Ai;

/// <summary>一次 AI 呼叫。Effort＝"low" 時請模型少想一點（場景的「角色精簡思考」）；不支援的來源忽略。</summary>
public sealed record AiRequest(string Prompt, string Tier = "default", string? Effort = null, IReadOnlyList<AiImage>? Images = null);

/// <summary>隨附的圖片（base64，不含 data: 前綴）。</summary>
public sealed record AiImage(string MediaType, string Base64);

/// <summary>送到某個來源的內容（已選好模型）。</summary>
public sealed record AiCall(string Prompt, string? Effort = null, IReadOnlyList<AiImage>? Images = null);

public sealed record AiResult(string Text, string Model, int? InputTokens, int? OutputTokens, int DurationMs, int ProviderId);

/// <summary>呼叫 AI 失敗。Code：unavailable、rate_limited、timeout、bad_response、no_provider、error。</summary>
public sealed class AiException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
    /// <summary>來源回應的 HTTP 狀態碼（有的話）。</summary>
    public int? Status { get; init; }
}

/// <summary>某一種 AI 來源的實作。</summary>
public interface IAiBackend
{
    AiProviderKind Kind { get; }
    Task<(string Text, int? In, int? Out)> CompleteAsync(AiProvider p, string? apiKey, string model, string prompt, CancellationToken ct);

    /// <summary>帶額外選項的呼叫。沒有實作的來源只送提示。</summary>
    Task<(string Text, int? In, int? Out)> CompleteAsync(AiProvider p, string? apiKey, string model, AiCall call, CancellationToken ct)
        => CompleteAsync(p, apiKey, model, call.Prompt, ct);
}

/// <summary>選擇 AI 來源、限制同時呼叫數、計時。</summary>
public sealed class AiService(IServiceScopeFactory scopes, IEnumerable<IAiBackend> backends, Secrets secrets)
{
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _gates = new();
    private readonly ConcurrentDictionary<int, int> _limits = new();

    public static string ModelFor(AiProvider p, string tier) => tier switch
    {
        "quick" when !string.IsNullOrWhiteSpace(p.ModelQuick) => p.ModelQuick!,
        "complex" when !string.IsNullOrWhiteSpace(p.ModelComplex) => p.ModelComplex!,
        _ => p.ModelDefault,
    };

    public async Task<AiProvider?> ResolveAsync(int? providerId, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RoleStageDb>();
        if (providerId != null)
        {
            var p = await db.AiProviders.AsNoTracking().FirstOrDefaultAsync(x => x.Id == providerId, ct);
            if (p != null) return p;
        }
        return await db.AiProviders.AsNoTracking().OrderByDescending(x => x.IsDefault).ThenBy(x => x.Id).FirstOrDefaultAsync(ct);
    }

    /// <summary>每次呼叫最多隨附幾張圖（成品的 imgMax，最多 6）。來源沒標示支援圖片、或是 Claude Code 時是 0。</summary>
    public static int ImageLimit(AiProvider? p) => p is { SupportsImages: true } && p.Kind != AiProviderKind.ClaudeCode ? 6 : 0;

    public async Task<AiResult> CompleteAsync(int? providerId, AiRequest req, CancellationToken ct)
    {
        var p = await ResolveAsync(providerId, ct) ?? throw new AiException("no_provider", "還沒有設定 AI 來源");
        return await CompleteWithAsync(p, req, ct);
    }

    public async Task<AiResult> CompleteWithAsync(AiProvider p, AiRequest req, CancellationToken ct)
    {
        var backend = backends.FirstOrDefault(b => b.Kind == p.Kind) ?? throw new AiException("no_provider", "不支援的 AI 來源類型");
        // 存了金鑰卻解不開：不要不帶金鑰就送出（對方只會回「沒有金鑰」，看不出原因）
        if (secrets.Unreadable(p.ProtectedApiKey))
            throw new AiException("key_unreadable", "AI 來源「" + p.Name + "」的金鑰無法解密：" + Secrets.UnreadableHelp + "。請到「AI 來源」重新輸入金鑰。");
        var gate = Gate(p);
        await gate.WaitAsync(ct);
        var sw = Stopwatch.StartNew();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(p.TimeoutSeconds, 10, 1800)));
            var model = ModelFor(p, req.Tier);
            try
            {
                var (text, i, o) = await backend.CompleteAsync(p, secrets.Unprotect(p.ProtectedApiKey), model, new AiCall(req.Prompt, req.Effort, req.Images), cts.Token);
                return new AiResult(text, model, i, o, (int)sw.ElapsedMilliseconds, p.Id);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new AiException("timeout", $"超過 {p.TimeoutSeconds} 秒沒有回應");
            }
            catch (HttpRequestException e)
            {
                throw new AiException("unavailable", "連不上 AI 來源：" + e.Message);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private SemaphoreSlim Gate(AiProvider p)
    {
        var limit = Math.Clamp(p.MaxConcurrency, 1, 32);
        // 上限改過就換一個新的；舊的等手上的呼叫自然結束
        if (_limits.TryGetValue(p.Id, out var old) && old != limit) _gates.TryRemove(p.Id, out _);
        _limits[p.Id] = limit;
        return _gates.GetOrAdd(p.Id, _ => new SemaphoreSlim(limit, limit));
    }

    /// <summary>測試連線：請它回一個簡短的字。</summary>
    public async Task<(bool Ok, string Message)> TestAsync(AiProvider p, CancellationToken ct)
    {
        try
        {
            var r = await CompleteWithAsync(p, new AiRequest("這是連線測試。請只回覆「OK」兩個字，不要其他文字。"), ct);
            var t = r.Text.Trim();
            return (true, $"成功（{r.DurationMs / 1000.0:0.0} 秒，模型 {(string.IsNullOrWhiteSpace(r.Model) ? "預設" : r.Model)}）：{(t.Length > 200 ? t[..200] + "…" : t)}");
        }
        catch (AiException e)
        {
            return (false, e.Message);
        }
    }
}
