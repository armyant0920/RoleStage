using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.OpenApi.Models;
using RoleStage.Data;
using RoleStage.Server.Ai;
using RoleStage.Server.Auth;
using RoleStage.Server.Engine;
using RoleStage.Server.Infrastructure;
using RoleStage.Server.Stages;

var builder = WebApplication.CreateBuilder(args);
// 精靈寫入的本機設定（資料庫連線字串），不進版本控制。放在 appsettings.*.json 之後、環境變數之前，
// 所以環境變數與命令列參數仍可以覆蓋它。
{
    var sources = builder.Configuration.Sources;
    var at = sources.ToList().FindLastIndex(x => x is JsonConfigurationSource j && j.Path?.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase) == true);
    sources.Insert(at + 1, new JsonConfigurationSource { Path = DatabaseConfig.LocalFileName, Optional = true, ReloadOnChange = false });
}

// 加密金鑰跟著 Windows 帳號放（見 KeyStore）；以前放在程式資料夾的金鑰合併過來，已經存的金鑰照樣解得開
var keysDir = KeyStore.Resolve(builder.Configuration["DataProtection:KeysPath"], builder.Environment.ContentRootPath);
KeyStore.Merge(KeyStore.Legacy(builder.Environment.ContentRootPath), keysDir);
builder.Services.AddDataProtection()
    .SetApplicationName("RoleStage")
    .PersistKeysToFileSystem(new DirectoryInfo(keysDir));

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<DatabaseConfig>();
builder.Services.AddSingleton<SetupState>();
builder.Services.AddDbContext<RoleStageDb>((sp, o) => sp.GetRequiredService<DatabaseConfig>().Configure(o));
builder.Services.AddSingleton<Secrets>();
builder.Services.AddSingleton<HostLinks>();
builder.Services.AddHttpClient("ai");
// ChatNow 接頭（DESIGN 4.5）：以角色機器人呼叫 ChatNow；通道的背景工作送出發言、處理 Webhook、補齊訊息
builder.Services.AddHttpClient("chatnow", c => c.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddSingleton<RoleStage.Server.Channels.ChatNowApi>();
builder.Services.AddScoped<RoleStage.Server.Channels.ChatNowService>();
builder.Services.AddScoped<RoleStage.Server.Channels.IStageChannel, RoleStage.Server.Channels.ChatNowChannel>();
builder.Services.AddSingleton<RoleStage.Server.Channels.ChannelWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RoleStage.Server.Channels.ChannelWorker>());
builder.Services.AddSingleton<RoleStage.Server.Channels.PresenceWorker>();
builder.Services.AddScoped<RoleStage.Server.Relay.RelayLearn>();
builder.Services.AddHostedService<RoleStage.Server.Relay.RelayLearnWorker>();
builder.Services.AddSingleton<RoleStage.Server.Stages.AutoMemoryWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RoleStage.Server.Stages.AutoMemoryWorker>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<RoleStage.Server.Channels.PresenceWorker>());
builder.Services.AddSingleton<IAiBackend, OpenAiCompatibleBackend>();
builder.Services.AddSingleton<IAiBackend, AnthropicBackend>();
builder.Services.AddSingleton<IAiBackend, ClaudeCodeBackend>();
builder.Services.AddSingleton<AiService>();
// 建置完才讀設定（測試或部署覆寫的值才會生效）
builder.Services.AddSingleton(sp => sp.GetRequiredService<IConfiguration>().GetSection("Engine").Get<EngineOptions>() ?? new EngineOptions());
builder.Services.AddSingleton<StageStore>();
builder.Services.AddSingleton<StageEngine>();
builder.Services.AddHostedService<EngineHostedService>();
builder.Services.AddScoped<StageService>();
builder.Services.AddScoped<RoleStage.Server.Relay.RelayService>();
builder.Services.AddScoped<RoleStage.Server.Infrastructure.AppSettingsStore>();
builder.Services.AddScoped<RoleStage.Server.Auth.SecurityLog>();
builder.Services.AddSingleton<RoleStage.Server.Auth.LoginGuard>();
builder.Services.AddScoped<RoleStage.Server.Infrastructure.DataMaintenance>();
builder.Services.AddHostedService<RoleStage.Server.Infrastructure.DataMaintenanceWorker>();
builder.Services.AddScoped<RoleStage.Server.Social.SocialService>();
builder.Services.AddHostedService<RoleStage.Server.Social.SocialScheduleWorker>();
builder.Services.AddScoped<RoleLibrary>();
builder.Services.AddSingleton<MeetingService>();
builder.Services.AddScoped<StageExport>();
builder.Services.AddScoped<ConversationImport>();
builder.Services.AddScoped<TagService>();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<PendingImports>();
builder.Services.AddScoped<InviteService>();

builder.Services.AddAuthentication(AuthNames.Cookie)
    .AddCookie(AuthNames.Cookie, o =>
    {
        o.LoginPath = "/login";
        o.Cookie.Name = "rolestage";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.ExpireTimeSpan = TimeSpan.FromHours(12);
        o.SlidingExpiration = true;
        // 改密碼、改兩步驟驗證、按「登出所有裝置」後，舊的登入失效（主持連結進來的人沒有這個宣告，不檢查）
        o.Events.OnValidatePrincipal = async ctx =>
        {
            var sv = ctx.Principal?.FindFirst(RoleStage.Server.Pages.LoginModel.SessionClaim)?.Value;
            var role = ctx.Principal?.IsInRole(AuthNames.AdminRole) ?? false;
            if (!role) return;
            var idText = ctx.Principal!.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            var db = ctx.HttpContext.RequestServices.GetRequiredService<RoleStage.Data.RoleStageDb>();
            var current = int.TryParse(idText, out var uid)
                ? await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstOrDefaultAsync(db.AdminUsers.Where(u => u.Id == uid).Select(u => (int?)u.SessionVersion))
                : null;
            if (current == null || current.ToString() != (sv ?? "0"))
            {
                ctx.RejectPrincipal();
                await ctx.HttpContext.SignOutAsync(AuthNames.Cookie);
            }
        };
        o.Events.OnRedirectToLogin = ctx =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api")) return ApiProblem.WriteAsync(ctx.HttpContext, 401, "unauthorized", "需要登入");
            ctx.Response.Redirect(ctx.RedirectUri);
            return Task.CompletedTask;
        };
        o.Events.OnRedirectToAccessDenied = ctx =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api")) return ApiProblem.WriteAsync(ctx.HttpContext, 403, "forbidden", "沒有權限");
            ctx.Response.Redirect("/login");
            return Task.CompletedTask;
        };
    })
    .AddScheme<AuthenticationSchemeOptions, ApiKeyHandler>(AuthNames.ApiKey, null);
builder.Services.AddAuthorization(o =>
{
    o.AddPolicy(AuthNames.AdminPolicy, p => p.AddAuthenticationSchemes(AuthNames.Cookie).RequireRole(AuthNames.AdminRole));
    o.AddPolicy(AuthNames.ClientPolicy, p => p.AddAuthenticationSchemes(AuthNames.ApiKey).RequireClaim(AuthNames.ClientIdClaim));
});

// 頁面裡的中文原樣輸出，不編成 &#x...; 字元參照
builder.Services.Configure<Microsoft.Extensions.WebEncoders.WebEncoderOptions>(o =>
    o.TextEncoderSettings = new System.Text.Encodings.Web.TextEncoderSettings(System.Text.Unicode.UnicodeRanges.All));
builder.Services.AddRazorPages(o =>
{
    o.Conventions.AuthorizeFolder("/", AuthNames.AdminPolicy);
    o.Conventions.AllowAnonymousToPage("/Setup");
    o.Conventions.AllowAnonymousToPage("/Login");
    o.Conventions.AllowAnonymousToPage("/Login2fa");
    o.Conventions.AllowAnonymousToPage("/HostEnter");
    o.Conventions.AllowAnonymousToPage("/Error");
    // 主持頁：管理員或持主持連結的人，頁面自己檢查
    o.Conventions.AllowAnonymousToPage("/Host");
    o.Conventions.AllowAnonymousToPage("/Stages/Setup");
    // 邀請連結：頁面自己檢查
    o.Conventions.AllowAnonymousToPage("/Join");
    o.Conventions.AllowAnonymousToPage("/Chat");
    o.Conventions.AllowAnonymousToPage("/Logs/Detail");
});
builder.Services.AddControllers().AddJsonOptions(o =>
{
    o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
    o.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});
builder.Services.Configure<Microsoft.AspNetCore.Mvc.ApiBehaviorOptions>(o =>
{
    o.InvalidModelStateResponseFactory = ctx =>
    {
        var errors = ctx.ModelState.Where(x => x.Value?.Errors.Count > 0)
            .ToDictionary(x => x.Key, x => x.Value!.Errors.Select(e => e.ErrorMessage).ToArray());
        var p = new Microsoft.AspNetCore.Mvc.ValidationProblemDetails(errors) { Status = 400, Title = "輸入資料不正確" };
        p.Extensions["code"] = "validation_failed";
        return new Microsoft.AspNetCore.Mvc.BadRequestObjectResult(p) { ContentTypes = { "application/problem+json" } };
    };
});
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o =>
{
    o.SwaggerDoc("v1", new OpenApiInfo { Title = "RoleStage API", Version = "v1", Description = "多角色對話伺服器。以 Authorization: Bearer rsk_… 呼叫。" });
    var xml = Path.Combine(AppContext.BaseDirectory, "RoleStage.Server.xml");
    if (File.Exists(xml)) o.IncludeXmlComments(xml);
    o.AddSecurityDefinition("bearer", new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer", Description = "用戶端金鑰 rsk_…" });
    o.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        [new OpenApiSecurityScheme { Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "bearer" } }] = Array.Empty<string>(),
    });
});

var app = builder.Build();

// 命令列：dotnet RoleStage.Server.dll --reset-2fa 帳號
// 手機弄丟、備用碼也找不到時，在 RoleStage 那台電腦上關掉那個帳號的兩步驟驗證、解除鎖定、讓所有登入失效
if (args.Length >= 2 && args[0] == "--reset-2fa")
{
    using var scope = app.Services.CreateScope();
    var rdb = scope.ServiceProvider.GetRequiredService<RoleStage.Data.RoleStageDb>();
    var norm = args[1].Trim().ToUpperInvariant();
    var admin = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstOrDefaultAsync(rdb.AdminUsers, x => x.NormalizedUserName == norm);
    if (admin == null) { Console.WriteLine("找不到管理員帳號：" + args[1]); return; }
    admin.TotpEnabled = false;
    admin.TotpSecret = null;
    admin.RecoveryCodes = "";
    admin.LockedUntil = null;
    admin.FailedLogins = 0;
    admin.SessionVersion++;
    rdb.SecurityEvents.Add(new RoleStage.Data.Entities.SecurityEvent { At = app.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime, Kind = "cli", UserName = admin.UserName, Ip = "本機", Detail = "用命令列關閉兩步驟驗證並解除鎖定" });
    await rdb.SaveChangesAsync();
    Console.WriteLine("已關閉 " + admin.UserName + " 的兩步驟驗證、解除鎖定，所有登入都已失效。請用密碼登入後重新設定。");
    return;
}

// API 的未處理例外一律回 problem+json（原因記在記錄檔，不回給用戶端）；網頁在正式環境顯示錯誤頁
app.UseWhen(c => c.Request.Path.StartsWithSegments("/api"), a => a.UseExceptionHandler(e => e.Run(ctx =>
    ApiProblem.WriteAsync(ctx, 500, "internal_error", "伺服器發生錯誤，請稍後再試"))));
if (!app.Environment.IsDevelopment())
    app.UseWhen(c => !c.Request.Path.StartsWithSegments("/api"), a => a.UseExceptionHandler("/Error"));
// 經過本機的反向代理（例如 tailscale serve）時，記下真正的來源 IP（只相信本機轉來的標頭）
app.UseForwardedHeaders(new Microsoft.AspNetCore.Builder.ForwardedHeadersOptions
{
    ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto,
});
app.UseMiddleware<RoleStage.Server.Auth.NetworkGuard>();
app.UseStaticFiles();
app.UseMiddleware<SetupGateMiddleware>();
app.UseSwagger(o => o.RouteTemplate = "openapi/{documentName}.json");
app.UseSwaggerUI(o =>
{
    o.RoutePrefix = "openapi";
    o.SwaggerEndpoint("v1.json", "RoleStage API v1");
});
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.MapGet("/health", (DatabaseConfig db) => Results.Json(new { status = db.IsReady ? "ok" : db.IsConfigured ? "database_unavailable" : "setup_required" }));
app.MapRazorPages();
app.MapControllers();
app.Run();

public partial class Program;
