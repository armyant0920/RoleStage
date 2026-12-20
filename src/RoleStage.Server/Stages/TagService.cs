using Microsoft.EntityFrameworkCore;
using RoleStage.Data;
using RoleStage.Data.Entities;

namespace RoleStage.Server.Stages;

public sealed record TagInfo(int Id, string Name, string Color, int Count);

/// <summary>
/// 角色標籤（比照 ChatNow 的標籤設計）：名稱最多 20 字、不分大小寫不能重複、最多 50 個；
/// 顏色用名稱（blue、green…），沒指定時自動挑；刪除標籤只是拿掉分類，角色本身不受影響。
/// 標籤只用在管理頁的分類與篩選，不進提示、不給用戶端。
/// </summary>
public sealed class TagService(RoleStageDb db, TimeProvider time)
{
    public async Task<List<TagInfo>> ListAsync(CancellationToken ct)
        => await db.Tags.AsNoTracking().OrderBy(t => t.Name)
            .Select(t => new TagInfo(t.Id, t.Name, t.Color, t.Roles.Count)).ToListAsync(ct);

    public async Task<Tag> CreateAsync(string name, string? color, CancellationToken ct)
    {
        name = RequireName(name);
        var count = await db.Tags.CountAsync(ct);
        if (count >= Tag.MaxCount) throw new StageException(400, "tag_limit_reached", "最多只能建立 " + Tag.MaxCount + " 個標籤");
        await EnsureNameAvailableAsync(name, null, ct);
        var tag = new Tag
        {
            Name = name, NormalizedName = Tag.Normalize(name),
            Color = string.IsNullOrEmpty(color) ? Tag.Colors[count % Tag.Colors.Count] : RequireColor(color),
            CreatedAt = time.GetUtcNow().UtcDateTime,
        };
        db.Tags.Add(tag);
        await SaveAsync(ct);
        return tag;
    }

    public async Task UpdateAsync(int id, string? name, string? color, CancellationToken ct)
    {
        var tag = await FindAsync(id, ct);
        if (name != null)
        {
            name = RequireName(name);
            await EnsureNameAvailableAsync(name, id, ct);
            tag.Name = name;
            tag.NormalizedName = Tag.Normalize(name);
        }
        if (color != null) tag.Color = RequireColor(color);
        await SaveAsync(ct);
    }

    /// <summary>刪除標籤：只是拿掉這個分類，角色本身不受影響。</summary>
    public async Task<Tag> DeleteAsync(int id, CancellationToken ct)
    {
        var tag = await FindAsync(id, ct);
        db.Tags.Remove(tag);
        await db.SaveChangesAsync(ct);
        return tag;
    }

    /// <summary>設定某個角色的標籤（以這份清單取代原本的）。</summary>
    public async Task SetRoleTagsAsync(int roleId, IEnumerable<int> tagIds, CancellationToken ct)
    {
        var wanted = await RequireTagsAsync(tagIds, ct);
        var current = await db.RoleTags.Where(x => x.RoleId == roleId).ToListAsync(ct);
        db.RoleTags.RemoveRange(current.Where(x => !wanted.Contains(x.TagId)));
        db.RoleTags.AddRange(wanted.Where(id => current.All(x => x.TagId != id)).Select(id => new RoleTag { TagId = id, RoleId = roleId }));
        await SaveAsync(ct);
    }

    /// <summary>批次：替多個角色加上或拿掉一個標籤。回傳實際有變動的角色數。</summary>
    public async Task<int> ApplyAsync(int tagId, IReadOnlyCollection<int> roleIds, bool add, CancellationToken ct)
    {
        await FindAsync(tagId, ct);
        var ids = await db.Roles.Where(r => roleIds.Contains(r.Id)).Select(r => r.Id).ToListAsync(ct);
        var has = await db.RoleTags.Where(x => x.TagId == tagId && ids.Contains(x.RoleId)).ToListAsync(ct);
        if (add) db.RoleTags.AddRange(ids.Where(id => has.All(x => x.RoleId != id)).Select(id => new RoleTag { TagId = tagId, RoleId = id }));
        else db.RoleTags.RemoveRange(has);
        await SaveAsync(ct);
        return add ? ids.Count - has.Count : has.Count;
    }

    /// <summary>
    /// 匯入時用：照名稱找標籤，沒有的建立（顏色自動挑）。超過上限或名稱不合格的不建立，放進 skipped。
    /// </summary>
    public async Task<List<int>> EnsureByNamesAsync(IEnumerable<string> names, List<string>? skipped, CancellationToken ct)
    {
        var ids = new List<int>();
        foreach (var raw in names.Select(n => (n ?? "").Trim()).Where(n => n.Length > 0).DistinctBy(Tag.Normalize))
        {
            if (raw.Length > Tag.MaxNameLength) { skipped?.Add("標籤「" + raw + "」超過 " + Tag.MaxNameLength + " 字"); continue; }
            var norm = Tag.Normalize(raw);
            var tag = await db.Tags.FirstOrDefaultAsync(t => t.NormalizedName == norm, ct);
            if (tag == null)
            {
                try { tag = await CreateAsync(raw, null, ct); }
                catch (StageException e) { skipped?.Add("標籤「" + raw + "」：" + e.Message); continue; }
            }
            ids.Add(tag.Id);
        }
        return ids;
    }

    /// <summary>替角色加上標籤（保留原本的）。</summary>
    public async Task AddToRoleAsync(int roleId, IEnumerable<int> tagIds, CancellationToken ct)
    {
        var has = await db.RoleTags.Where(x => x.RoleId == roleId).Select(x => x.TagId).ToListAsync(ct);
        db.RoleTags.AddRange(tagIds.Distinct().Where(id => !has.Contains(id)).Select(id => new RoleTag { TagId = id, RoleId = roleId }));
        await SaveAsync(ct);
    }

    private async Task<Tag> FindAsync(int id, CancellationToken ct)
        => await db.Tags.FirstOrDefaultAsync(t => t.Id == id, ct) ?? throw new StageException(404, "tag_not_found", "找不到這個標籤");

    private async Task<HashSet<int>> RequireTagsAsync(IEnumerable<int> tagIds, CancellationToken ct)
    {
        var wanted = tagIds.ToHashSet();
        var n = await db.Tags.CountAsync(t => wanted.Contains(t.Id), ct);
        return n == wanted.Count ? wanted : throw new StageException(404, "tag_not_found", "找不到這個標籤");
    }

    private async Task EnsureNameAvailableAsync(string name, int? exceptId, CancellationToken ct)
    {
        var norm = Tag.Normalize(name);
        if (await db.Tags.AnyAsync(t => t.NormalizedName == norm && t.Id != exceptId, ct))
            throw new StageException(409, "tag_name_taken", "已經有同名的標籤「" + name + "」");
    }

    private async Task SaveAsync(CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            // 同時從兩個分頁建立同名標籤，或同時貼上同一個標籤時，由唯一索引擋下
            db.ChangeTracker.Clear();
            throw new StageException(409, "tags_changed", "標籤剛剛在其他地方有變動，請重新整理後再試一次");
        }
    }

    private static string RequireName(string name)
    {
        var t = (name ?? "").Trim();
        if (t.Length == 0) throw new StageException(400, "tag_name_required", "請輸入標籤名稱");
        if (t.Length > Tag.MaxNameLength) throw new StageException(400, "tag_name_too_long", "標籤名稱最多 " + Tag.MaxNameLength + " 個字");
        return t;
    }

    private static string RequireColor(string color)
        => Tag.Colors.Contains(color) ? color : throw new StageException(400, "invalid_tag_color", "不支援這個顏色");

    /// <summary>顏色名稱的中文說明（下拉選單用）。</summary>
    public static string ColorLabel(string c) => c switch
    {
        "blue" => "藍", "green" => "綠", "orange" => "橘", "purple" => "紫", "red" => "紅", "teal" => "青", "pink" => "粉紅", "yellow" => "黃", _ => "灰",
    };
}
