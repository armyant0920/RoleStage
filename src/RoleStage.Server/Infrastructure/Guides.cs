using Microsoft.EntityFrameworkCore;
using RoleStage.Data;

namespace RoleStage.Server.Infrastructure;

/// <summary>給其他 AI 看的撰寫引導（docs/*.md 內嵌在組件裡）。</summary>
public static class Guides
{
    public static string Scene { get; } = Load("ImportGuide.md");
    public static string RolePack { get; } = Load("RolePackGuide.md");

    private static string Load(string name)
    {
        using var s = typeof(Guides).Assembly.GetManifestResourceStream(name)!;
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    /// <summary>角色庫已有的角色：只列名字與別名，不附人格、記憶等設定。</summary>
    public static async Task<string> RoleNamesAsync(RoleStageDb db, string intro)
    {
        var list = await db.Roles.AsNoTracking().OrderBy(r => r.Name).ToListAsync();
        return "\n## 角色庫已有的角色\n\n" + intro + "\n\n"
            + (list.Count == 0 ? "（目前沒有）\n" : string.Concat(list.Select(r => "- " + r.Name + (r.AliasList().Any() ? "（別名：" + string.Join("、", r.AliasList()) + "）" : "") + "\n")));
    }
}
