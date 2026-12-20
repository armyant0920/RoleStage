using RoleStage.Data.Entities;
using RoleStage.Server.Infrastructure;

namespace RoleStage.Server.Pages.Providers;

/// <summary>AI 來源的表單（設定精靈與 AI 來源頁共用）。</summary>
public sealed class ProviderForm
{
    public AiProviderKind Kind { get; set; } = AiProviderKind.OpenAiCompatible;
    public string? Name { get; set; }
    public string? Endpoint { get; set; }
    /// <summary>留空表示不變更。</summary>
    public string? ApiKey { get; set; }
    public bool ClearKey { get; set; }
    public string? ModelQuick { get; set; }
    public string? ModelDefault { get; set; }
    public string? ModelComplex { get; set; }
    public int MaxConcurrency { get; set; } = 3;
    public int TimeoutSeconds { get; set; } = 180;
    public bool IsDefault { get; set; }
    /// <summary>模型看得懂圖片：角色會收到資料與對話的附圖。</summary>
    public bool SupportsImages { get; set; }

    public static string KindName(AiProviderKind k) => k switch
    {
        AiProviderKind.OpenAiCompatible => "OpenAI 相容（Ollama、vLLM、內部模型）",
        AiProviderKind.Anthropic => "Anthropic API（金鑰計費）",
        AiProviderKind.ClaudeCode => "Claude Code（這台電腦已登入的訂閱）",
        _ => k.ToString(),
    };

    public static ProviderForm From(AiProvider p) => new()
    {
        Kind = p.Kind, Name = p.Name, Endpoint = p.Endpoint, ModelQuick = p.ModelQuick, ModelDefault = p.ModelDefault,
        ModelComplex = p.ModelComplex, MaxConcurrency = p.MaxConcurrency, TimeoutSeconds = p.TimeoutSeconds, IsDefault = p.IsDefault, SupportsImages = p.SupportsImages,
    };

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Name)) return "請輸入名稱";
        if (Kind == AiProviderKind.OpenAiCompatible && !Uri.TryCreate(Endpoint?.Trim(), UriKind.Absolute, out _)) return "請輸入 API 位址，例如 http://localhost:11434/v1";
        if (Kind == AiProviderKind.Anthropic && !string.IsNullOrWhiteSpace(Endpoint) && !Uri.TryCreate(Endpoint.Trim(), UriKind.Absolute, out _)) return "API 位址格式不正確";
        if (Kind != AiProviderKind.ClaudeCode && string.IsNullOrWhiteSpace(ModelDefault)) return "請輸入模型名稱";
        if (MaxConcurrency is < 1 or > 32) return "同時呼叫上限需為 1 到 32";
        if (TimeoutSeconds is < 10 or > 1800) return "逾時需為 10 到 1800 秒";
        return null;
    }

    public void ApplyTo(AiProvider p, Secrets secrets)
    {
        p.Kind = Kind;
        p.Name = Name!.Trim();
        p.Endpoint = string.IsNullOrWhiteSpace(Endpoint) ? null : Endpoint.Trim();
        if (ClearKey) { p.ProtectedApiKey = null; p.ApiKeyHint = null; }
        else if (!string.IsNullOrWhiteSpace(ApiKey))
        {
            p.ProtectedApiKey = secrets.Protect(ApiKey.Trim());
            p.ApiKeyHint = Secrets.Hint(ApiKey.Trim());
        }
        p.ModelQuick = string.IsNullOrWhiteSpace(ModelQuick) ? null : ModelQuick.Trim();
        p.ModelDefault = ModelDefault?.Trim() ?? "";
        p.ModelComplex = string.IsNullOrWhiteSpace(ModelComplex) ? null : ModelComplex.Trim();
        p.MaxConcurrency = MaxConcurrency;
        p.TimeoutSeconds = TimeoutSeconds;
        p.IsDefault = IsDefault;
        p.SupportsImages = SupportsImages && Kind != AiProviderKind.ClaudeCode;
    }
}
