using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;
using RoleStage.Server.Infrastructure;

namespace RoleStage.Server.Auth;

/// <summary>手機驗證器 App 用的一次性密碼（RFC 6238：30 秒一組、6 位數、HMAC-SHA1），以及金鑰的 Base32。</summary>
public static class Totp
{
    public const int Step = 30;
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string NewSecret() => Base32(RandomNumberGenerator.GetBytes(20));

    public static string Base32(byte[] data)
    {
        var sb = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5) { sb.Append(Alphabet[(buffer >> (bits - 5)) & 31]); bits -= 5; }
        }
        if (bits > 0) sb.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }

    public static byte[] FromBase32(string s)
    {
        s = s.Replace(" ", "").TrimEnd('=').ToUpperInvariant();
        var bytes = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var c in s)
        {
            var v = Alphabet.IndexOf(c);
            if (v < 0) throw new FormatException("Base32 格式不正確");
            buffer = (buffer << 5) | v;
            bits += 5;
            if (bits >= 8) { bytes.Add((byte)((buffer >> (bits - 8)) & 0xFF)); bits -= 8; }
        }
        return bytes.ToArray();
    }

    public static long StepOf(DateTimeOffset t) => t.ToUnixTimeSeconds() / Step;

    public static string Code(byte[] key, long step)
    {
        var msg = new byte[8];
        for (var i = 7; i >= 0; i--) { msg[i] = (byte)(step & 0xFF); step >>= 8; }
        var hash = HMACSHA1.HashData(key, msg);
        var o = hash[^1] & 0x0F;
        var bin = ((hash[o] & 0x7F) << 24) | (hash[o + 1] << 16) | (hash[o + 2] << 8) | hash[o + 3];
        return (bin % 1_000_000).ToString("D6");
    }

    /// <summary>驗證碼對的話傳回它的時間格（前後各容許一格，手機時間差一點也可以）；用過的時間格（≤ lastStep）不再接受。</summary>
    public static long? Verify(string secret, string? code, DateTimeOffset now, long lastStep)
    {
        code = new string((code ?? "").Where(char.IsDigit).ToArray());
        if (code.Length != 6) return null;
        byte[] key;
        try { key = FromBase32(secret); } catch (FormatException) { return null; }
        var s = StepOf(now);
        for (var d = -1; d <= 1; d++)
        {
            var step = s + d;
            if (step <= lastStep) continue;
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(key, step)), Encoding.ASCII.GetBytes(code))) return step;
        }
        return null;
    }

    /// <summary>手機 App 掃描或點開用的網址（otpauth://）。</summary>
    public static string Uri(string issuer, string user, string secret)
        => "otpauth://totp/" + System.Uri.EscapeDataString(issuer + ":" + user) + "?secret=" + secret + "&issuer=" + System.Uri.EscapeDataString(issuer) + "&digits=6&period=30";
}

/// <summary>備用碼：手機不在身邊時用，一個只能用一次。存雜湊。</summary>
public static class RecoveryCodes
{
    public static List<string> New(int n = 8) => Enumerable.Range(0, n)
        .Select(_ => Convert.ToHexString(RandomNumberGenerator.GetBytes(5)).ToLowerInvariant().Insert(5, "-")).ToList();

    public static string Hash(string code) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code.Trim().ToLowerInvariant().Replace(" ", "")))).ToLowerInvariant();

    /// <summary>用掉一個備用碼：對的話從清單刪掉並傳回 true。</summary>
    public static bool Use(AdminUser u, string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return false;
        var h = Hash(code);
        var list = u.RecoveryCodes.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (!list.Remove(h)) return false;
        u.RecoveryCodes = string.Join("\n", list);
        return true;
    }

    public static int Count(AdminUser u) => u.RecoveryCodes.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
}

/// <summary>安全紀錄。</summary>
public sealed class SecurityLog(RoleStageDb db, TimeProvider time)
{
    public const int Keep = 1000;

    public async Task AddAsync(string kind, string user, HttpContext? ctx, string detail = "", CancellationToken ct = default)
    {
        db.SecurityEvents.Add(new SecurityEvent
        {
            At = time.GetUtcNow().UtcDateTime, Kind = kind, UserName = Clip(user, 64), Ip = Clip(ctx?.Connection.RemoteIpAddress?.ToString() ?? "", 64), Detail = Clip(detail, 300),
        });
        await db.SaveChangesAsync(ct);
        if (Random.Shared.Next(50) == 0)
        {
            var cut = await db.SecurityEvents.OrderByDescending(e => e.Id).Skip(Keep).Select(e => (long?)e.Id).FirstOrDefaultAsync(ct);
            if (cut is long c) await db.SecurityEvents.Where(e => e.Id <= c).ExecuteDeleteAsync(ct);
        }
    }

    private static string Clip(string s, int n) => s.Length <= n ? s : s[..n];
}

/// <summary>
/// 登入防護（記憶體）：同一個來源 15 分鐘內失敗 20 次就擋 15 分鐘（不論帳號，避免猜很多帳號）。
/// 帳號本身連續失敗 5 次鎖 15 分鐘記在資料庫（AdminUser.LockedUntil）。
/// </summary>
public sealed class LoginGuard(TimeProvider time)
{
    public const int IpLimit = 20;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    public const int AccountLimit = 5;
    public static readonly TimeSpan AccountLock = TimeSpan.FromMinutes(15);

    private readonly ConcurrentDictionary<string, List<DateTime>> _fails = new();

    private static string Key(HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString() ?? "?";

    public bool Blocked(HttpContext ctx)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (!_fails.TryGetValue(Key(ctx), out var list)) return false;
        lock (list) { list.RemoveAll(t => now - t > Window); return list.Count >= IpLimit; }
    }

    public void Fail(HttpContext ctx)
    {
        var list = _fails.GetOrAdd(Key(ctx), _ => []);
        lock (list) list.Add(time.GetUtcNow().UtcDateTime);
    }

    public void Success(HttpContext ctx) => _fails.TryRemove(Key(ctx), out _);
}

/// <summary>
/// 連線來源限制：設定了允許清單（IP 或網段，一行一個）時，只有清單裡的來源與本機能連線，其他的一律回 403。
/// 清單空白表示不限制（RoleStage 預設只聽本機，外面本來就連不到）。設定存在 AppSettings，30 秒內生效。
/// </summary>
public sealed class NetworkGuard(RequestDelegate next, IServiceScopeFactory scopes, TimeProvider time, ILogger<NetworkGuard> log)
{
    public const string Key = "security:allow";
    private static (DateTime At, List<(IPAddress Net, int Bits)> List) _cache = (DateTime.MinValue, []);
    private static DateTime _lastLog = DateTime.MinValue;

    /// <summary>設定改了：下一個請求就重新讀。</summary>
    public static void Reset() => _cache = (DateTime.MinValue, []);

    /// <summary>解析一行一個的 IP 或網段（例如 100.64.0.0/10、192.168.1.20）。看不懂的行傳回在 errors。</summary>
    public static List<(IPAddress Net, int Bits)> Parse(string? text, out List<string> errors)
    {
        errors = [];
        var list = new List<(IPAddress, int)>();
        foreach (var raw in (text ?? "").Split(new[] { '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var line = raw.Split('#')[0].Trim();
            if (line.Length == 0) continue;
            var parts = line.Split('/');
            if (!IPAddress.TryParse(parts[0], out var ip)) { errors.Add(raw); continue; }
            var max = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128;
            var bits = max;
            if (parts.Length == 2 && (!int.TryParse(parts[1], out bits) || bits < 0 || bits > max)) { errors.Add(raw); continue; }
            list.Add((ip, bits));
        }
        return list;
    }

    public static bool Contains(List<(IPAddress Net, int Bits)> list, IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        foreach (var (net, bits) in list)
        {
            var a = net.GetAddressBytes();
            var b = ip.GetAddressBytes();
            if (a.Length != b.Length) continue;
            var full = bits / 8;
            var rest = bits % 8;
            var ok = true;
            for (var i = 0; i < full && ok; i++) ok = a[i] == b[i];
            if (ok && rest > 0) ok = (a[full] >> (8 - rest)) == (b[full] >> (8 - rest));
            if (ok) return true;
        }
        return false;
    }

    public async Task InvokeAsync(HttpContext ctx)
    {
        var ip = ctx.Connection.RemoteIpAddress;
        if (ip == null || IPAddress.IsLoopback(ip) || (ip.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(ip.MapToIPv4()))) { await next(ctx); return; }
        var now = time.GetUtcNow().UtcDateTime;
        var cache = _cache;
        if ((now - cache.At).TotalSeconds > 30)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var text = await scope.ServiceProvider.GetRequiredService<AppSettingsStore>().GetAsync(Key);
                cache = _cache = (now, Parse(text, out _));
            }
            catch (Exception)
            {
                // 資料庫還沒準備好（第一次設定）：不擋
                await next(ctx);
                return;
            }
        }
        if (cache.List.Count == 0 || Contains(cache.List, ip)) { await next(ctx); return; }
        if ((now - _lastLog).TotalSeconds > 60)
        {
            _lastLog = now;
            log.LogWarning("擋下不在允許清單裡的連線：{Ip} {Path}", ip, ctx.Request.Path);
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<SecurityLog>().AddAsync("blocked", "", ctx, ctx.Request.Path);
            }
            catch (Exception) { /* 紀錄失敗不影響擋下 */ }
        }
        ctx.Response.StatusCode = 403;
        ctx.Response.ContentType = "text/plain; charset=utf-8";
        await ctx.Response.WriteAsync("這個來源不在 RoleStage 允許連線的清單裡。");
    }
}
