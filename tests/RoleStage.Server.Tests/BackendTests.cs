using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using RoleStage.Data.Entities;
using RoleStage.Server.Ai;
using RoleStage.Server.Infrastructure;

namespace RoleStage.Server.Tests;

/// <summary>三種 AI 來源，對假的伺服器與假的 Claude Code 測試。</summary>
public class BackendTests : IDisposable
{
    private readonly HttpListener _http = new();
    private readonly string _url;
    public List<(string Path, Dictionary<string, string> Headers, string Body)> Requests { get; } = [];
    /// <summary>依送來的內容（request body）決定回應。</summary>
    public Func<string, (int Status, string Body)> Reply { get; set; } = _ => (200, "{}");
    private readonly ServiceProvider _sp;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rs-cli-" + Guid.NewGuid().ToString("N")[..8]);

    public BackendTests()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        _url = $"http://127.0.0.1:{port}/";
        _http.Prefixes.Add(_url);
        _http.Start();
        _ = Task.Run(Serve);
        Directory.CreateDirectory(_dir);
        var services = new ServiceCollection();
        services.AddHttpClient("ai");
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddSingleton<Secrets>();
        services.AddSingleton<IWebHostEnvironment>(new Env { ContentRootPath = _dir });
        services.AddSingleton<IAiBackend, OpenAiCompatibleBackend>();
        services.AddSingleton<IAiBackend, AnthropicBackend>();
        services.AddSingleton<IAiBackend, ClaudeCodeBackend>();
        services.AddSingleton<AiService>();
        _sp = services.BuildServiceProvider();
    }

    private sealed class Env : IWebHostEnvironment
    {
        public string WebRootPath { get; set; } = "";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ApplicationName { get; set; } = "test";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = "";
        public string EnvironmentName { get; set; } = "Testing";
    }

    private async Task Serve()
    {
        while (_http.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _http.GetContextAsync(); }
            catch (Exception) { return; }
            using var r = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
            var body = await r.ReadToEndAsync();
            var headers = ctx.Request.Headers.AllKeys.Where(k => k != null).ToDictionary(k => k!.ToLowerInvariant(), k => ctx.Request.Headers[k]!);
            lock (Requests) Requests.Add((ctx.Request.Url!.AbsolutePath, headers, body));
            var (status, resp) = Reply(body);
            ctx.Response.StatusCode = status;
            var bytes = Encoding.UTF8.GetBytes(resp);
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        }
    }

    public void Dispose()
    {
        _http.Stop();
        _sp.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
        GC.SuppressFinalize(this);
    }

    private AiService Ai => _sp.GetRequiredService<AiService>();
    private string Protect(string k) => _sp.GetRequiredService<Secrets>().Protect(k);

    [Fact]
    public async Task OpenAI相容_送出模型與金鑰_去掉思考段落()
    {
        Reply = _ => (200, """{"choices":[{"message":{"content":"<think>先想一想……</think>\n{\"urgency\":3}"}}],"usage":{"prompt_tokens":12,"completion_tokens":4}}""");
        var p = new AiProvider { Id = 1, Kind = AiProviderKind.OpenAiCompatible, Endpoint = _url + "v1", ModelDefault = "qwen-big", ModelQuick = "qwen-small", ProtectedApiKey = Protect("sk-test"), MaxConcurrency = 2, TimeoutSeconds = 30 };
        var r = await Ai.CompleteWithAsync(p, new AiRequest("你好", "quick"), default);
        Assert.Equal("{\"urgency\":3}", r.Text);
        Assert.Equal("qwen-small", r.Model);
        Assert.Equal(12, r.InputTokens);
        var req = Requests.Last();
        Assert.Equal("/v1/chat/completions", req.Path);
        Assert.Equal("Bearer sk-test", req.Headers["authorization"]);
        var body = JsonNode.Parse(req.Body)!;
        Assert.Equal("qwen-small", body["model"]!.GetValue<string>());
        Assert.Equal("你好", body["messages"]![0]!["content"]!.GetValue<string>());
        // 一般等級
        await Ai.CompleteWithAsync(p, new AiRequest("x"), default);
        Assert.Equal("qwen-big", JsonNode.Parse(Requests.Last().Body)!["model"]!.GetValue<string>());
    }

    [Fact]
    public async Task OpenAI相容_錯誤碼對應()
    {
        var p = new AiProvider { Id = 2, Kind = AiProviderKind.OpenAiCompatible, Endpoint = _url + "v1", ModelDefault = "m", TimeoutSeconds = 30 };
        Reply = _ => (429, "{\"error\":\"slow down\"}");
        Assert.Equal("rate_limited", (await Assert.ThrowsAsync<AiException>(() => Ai.CompleteWithAsync(p, new AiRequest("x"), default))).Code);
        Reply = _ => (404, "{\"error\":\"model not found\"}");
        var e = await Assert.ThrowsAsync<AiException>(() => Ai.CompleteWithAsync(p, new AiRequest("x"), default));
        Assert.Contains("模型", e.Message);
        var down = new AiProvider { Id = 3, Kind = AiProviderKind.OpenAiCompatible, Endpoint = "http://127.0.0.1:9/v1", ModelDefault = "m", TimeoutSeconds = 10 };
        Assert.Equal("unavailable", (await Assert.ThrowsAsync<AiException>(() => Ai.CompleteWithAsync(down, new AiRequest("x"), default))).Code);
        var (ok, msg) = await Ai.TestAsync(down, default);
        Assert.False(ok);
        Assert.Contains("連不上", msg);
    }

    [Fact]
    public async Task 存了金鑰但解不開_不送出並說明要重新輸入()
    {
        // 換了電腦或重新下載程式到別的資料夾：資料庫裡的金鑰是用別台電腦的加密金鑰加密的
        var other = new ServiceCollection().AddDataProtection().UseEphemeralDataProtectionProvider().Services.BuildServiceProvider();
        var foreign = new Secrets(other.GetRequiredService<IDataProtectionProvider>()).Protect("sk-別台電腦");
        var before = Requests.Count;
        foreach (var bad in new[] { foreign, "不是加密過的值" })
        {
            var p = new AiProvider { Id = 9, Name = "公司閘道", Kind = AiProviderKind.OpenAiCompatible, Endpoint = _url + "v1", ModelDefault = "m", ProtectedApiKey = bad, TimeoutSeconds = 30 };
            var e = await Assert.ThrowsAsync<AiException>(() => Ai.CompleteWithAsync(p, new AiRequest("x"), default));
            Assert.Equal("key_unreadable", e.Code);
            Assert.Contains("「公司閘道」的金鑰無法解密", e.Message);
            Assert.Contains("重新輸入金鑰", e.Message);
            var (ok, msg) = await Ai.TestAsync(p, default);
            Assert.False(ok);
            Assert.Contains("無法解密", msg);
        }
        // 沒有送出不帶金鑰的請求
        Assert.Equal(before, Requests.Count);
    }

    [Fact]
    public async Task Anthropic_標頭與回覆()
    {
        Reply = _ => (200, """{"content":[{"type":"text","text":"OK"}],"usage":{"input_tokens":20,"output_tokens":1}}""");
        var p = new AiProvider { Id = 4, Kind = AiProviderKind.Anthropic, Endpoint = _url.TrimEnd('/'), ModelDefault = "claude-x", ProtectedApiKey = Protect("ak-1"), TimeoutSeconds = 30 };
        var (ok, msg) = await Ai.TestAsync(p, default);
        Assert.True(ok, msg);
        var req = Requests.Last();
        Assert.Equal("/v1/messages", req.Path);
        Assert.Equal("ak-1", req.Headers["x-api-key"]);
        Assert.Equal("2023-06-01", req.Headers["anthropic-version"]);
        Assert.Equal("claude-x", JsonNode.Parse(req.Body)!["model"]!.GetValue<string>());
        var noKey = new AiProvider { Id = 5, Kind = AiProviderKind.Anthropic, ModelDefault = "m", TimeoutSeconds = 30 };
        Assert.Contains("金鑰", (await Assert.ThrowsAsync<AiException>(() => Ai.CompleteWithAsync(noKey, new AiRequest("x"), default))).Message);
    }

    [Fact]
    public async Task 精簡思考_送出_effort_不支援時拿掉再試()
    {
        // Anthropic：output_config.effort
        var p = new AiProvider { Id = 6, Kind = AiProviderKind.Anthropic, Endpoint = _url.TrimEnd('/'), ModelDefault = "claude-x", ProtectedApiKey = Protect("ak-1"), TimeoutSeconds = 30 };
        Reply = _ => (200, """{"content":[{"type":"text","text":"OK"}]}""");
        await Ai.CompleteWithAsync(p, new AiRequest("x", "default", "low"), default);
        Assert.Equal("low", JsonNode.Parse(Requests.Last().Body)!["output_config"]!["effort"]!.GetValue<string>());
        await Ai.CompleteWithAsync(p, new AiRequest("x"), default);
        Assert.Null(JsonNode.Parse(Requests.Last().Body)!["output_config"]);
        Reply = b => b.Contains("output_config") ? (400, """{"type":"error","error":{"type":"invalid_request_error","message":"effort is not supported on this model"}}""") : (200, """{"content":[{"type":"text","text":"OK"}]}""");
        var n = Requests.Count;
        Assert.Equal("OK", (await Ai.CompleteWithAsync(p, new AiRequest("x", "default", "low"), default)).Text);
        Assert.Equal(n + 2, Requests.Count);
        // OpenAI 相容：reasoning_effort
        var o = new AiProvider { Id = 7, Kind = AiProviderKind.OpenAiCompatible, Endpoint = _url + "v1", ModelDefault = "qwen", TimeoutSeconds = 30 };
        Reply = b => b.Contains("reasoning_effort") ? (400, """{"error":{"message":"Unrecognized request argument supplied: reasoning_effort"}}""") : (200, """{"choices":[{"message":{"content":"好"}}]}""");
        n = Requests.Count;
        Assert.Equal("好", (await Ai.CompleteWithAsync(o, new AiRequest("x", "default", "low"), default)).Text);
        Assert.Equal(n + 2, Requests.Count);
        // 其他 400 不重試
        Reply = _ => (400, """{"error":{"message":"bad model"}}""");
        n = Requests.Count;
        await Assert.ThrowsAsync<AiException>(() => Ai.CompleteWithAsync(o, new AiRequest("x", "default", "low"), default));
        Assert.Equal(n + 1, Requests.Count);
    }

    [Fact]
    public async Task 附圖的送法()
    {
        var imgs = new[] { new AiImage("image/jpeg", "QUJD") };
        var o = new AiProvider { Id = 8, Kind = AiProviderKind.OpenAiCompatible, Endpoint = _url + "v1", ModelDefault = "qwen-vl", TimeoutSeconds = 30 };
        Reply = _ => (200, """{"choices":[{"message":{"content":"好"}}]}""");
        await Ai.CompleteWithAsync(o, new AiRequest("看圖", "default", null, imgs), default);
        var content = JsonNode.Parse(Requests.Last().Body)!["messages"]![0]!["content"]!.AsArray();
        Assert.Equal("text", content[0]!["type"]!.GetValue<string>());
        Assert.Equal("看圖", content[0]!["text"]!.GetValue<string>());
        Assert.Equal("data:image/jpeg;base64,QUJD", content[1]!["image_url"]!["url"]!.GetValue<string>());

        var a = new AiProvider { Id = 9, Kind = AiProviderKind.Anthropic, Endpoint = _url.TrimEnd('/'), ModelDefault = "claude-x", ProtectedApiKey = Protect("ak-1"), TimeoutSeconds = 30 };
        Reply = _ => (200, """{"content":[{"type":"text","text":"OK"}]}""");
        await Ai.CompleteWithAsync(a, new AiRequest("看圖", "default", null, imgs), default);
        var ac = JsonNode.Parse(Requests.Last().Body)!["messages"]![0]!["content"]!.AsArray();
        Assert.Equal("image", ac[0]!["type"]!.GetValue<string>());
        Assert.Equal("base64", ac[0]!["source"]!["type"]!.GetValue<string>());
        Assert.Equal("image/jpeg", ac[0]!["source"]!["media_type"]!.GetValue<string>());
        Assert.Equal("QUJD", ac[0]!["source"]!["data"]!.GetValue<string>());
        Assert.Equal("看圖", ac[1]!["text"]!.GetValue<string>());
        // 沒有圖時 content 照舊是字串
        await Ai.CompleteWithAsync(a, new AiRequest("不帶圖"), default);
        Assert.Equal("不帶圖", JsonNode.Parse(Requests.Last().Body)!["messages"]![0]!["content"]!.GetValue<string>());
    }

    [Fact]
    public async Task ClaudeCode_提示走標準輸入_關掉工具()
    {
        if (OperatingSystem.IsWindows()) return; // 假的 claude 是 shell 腳本
        var script = Path.Combine(_dir, "fake-claude");
        var log = Path.Combine(_dir, "args.txt");
        await File.WriteAllTextAsync(script, "#!/bin/sh\nfor a in \"$@\"; do printf '[%s]' \"$a\"; done > '" + log + "'\npwd >> '" + log + "'\nIN=$(cat)\nprintf '{\"type\":\"result\",\"is_error\":false,\"result\":\"收到 %s 字\",\"usage\":{\"input_tokens\":7,\"cache_creation_input_tokens\":100,\"cache_read_input_tokens\":900,\"output_tokens\":2}}' \"${#IN}\"\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var p = new AiProvider { Id = 6, Kind = AiProviderKind.ClaudeCode, Endpoint = script, ModelDefault = "sonnet", TimeoutSeconds = 30 };
        var r = await Ai.CompleteWithAsync(p, new AiRequest("一二三四五"), default);
        Assert.StartsWith("收到", r.Text);
        // input_tokens 只是沒用到快取的部分，加上快取的部分才是整份提示
        Assert.Equal(1007, r.InputTokens);
        var args = await File.ReadAllTextAsync(log);
        Assert.Contains("[-p][--output-format][json][--tools][][--system-prompt][" + ClaudeCodeBackend.SystemPrompt + "][--model][sonnet]", args);
        Assert.Contains(Path.Combine(_dir, "data", "cli-sandbox"), args);

        // 錯誤回報
        await File.WriteAllTextAsync(script, "#!/bin/sh\ncat > /dev/null\necho '{\"is_error\":true,\"result\":\"Usage limit reached\"}'\n");
        Assert.Equal("rate_limited", (await Assert.ThrowsAsync<AiException>(() => Ai.CompleteWithAsync(p, new AiRequest("x"), default))).Code);
        // 找不到執行檔
        var missing = new AiProvider { Id = 7, Kind = AiProviderKind.ClaudeCode, Endpoint = Path.Combine(_dir, "nope"), TimeoutSeconds = 30 };
        Assert.Equal("unavailable", (await Assert.ThrowsAsync<AiException>(() => Ai.CompleteWithAsync(missing, new AiRequest("x"), default))).Code);
    }

    [Fact]
    public async Task 逾時()
    {
        if (OperatingSystem.IsWindows()) return;
        var script = Path.Combine(_dir, "slow-claude");
        await File.WriteAllTextAsync(script, "#!/bin/sh\ncat > /dev/null\nsleep 30\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var p = new AiProvider { Id = 8, Kind = AiProviderKind.ClaudeCode, Endpoint = script, TimeoutSeconds = 10 };
        var t0 = DateTime.UtcNow;
        var e = await Assert.ThrowsAsync<AiException>(() => Ai.CompleteWithAsync(p, new AiRequest("x"), default));
        Assert.Equal("timeout", e.Code);
        Assert.True((DateTime.UtcNow - t0).TotalSeconds < 20);
    }
}
