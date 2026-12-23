namespace RoleStage.Server.Infrastructure;

/// <summary>
/// 加密金鑰（ASP.NET Data Protection）放在哪裡。預設放在這台電腦的使用者資料夾（%LOCALAPPDATA%\RoleStage\keys），
/// 和 LocalDB 一樣跟著 Windows 帳號，不跟著程式資料夾：把程式重新下載到別的資料夾、或從不同的資料夾執行，都用同一組金鑰。
/// 可以用設定 DataProtection:KeysPath 指定（例如正式架設時）。沒有使用者資料夾的環境（例如 IIS 沒有載入使用者設定檔）放在程式資料夾的 data/keys。
/// </summary>
public static class KeyStore
{
    public static string Resolve(string? configured, string contentRoot)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrEmpty(local) ? Legacy(contentRoot) : Path.Combine(local, "RoleStage", "keys");
    }

    /// <summary>以前（2026-12-23 之前）放在程式資料夾的位置。</summary>
    public static string Legacy(string contentRoot) => Path.Combine(contentRoot, "data", "keys");

    /// <summary>
    /// 把另一個位置的金鑰檔（key-*.xml）複製過來合併，已經有的不覆蓋。這樣以前用那組金鑰加密的資料，在新位置也解得開。
    /// 傳回複製了幾個；讀寫失敗就算了（不影響啟動）。
    /// </summary>
    public static int Merge(string from, string to)
    {
        try
        {
            if (!Directory.Exists(from) || Path.GetFullPath(from).TrimEnd(Path.DirectorySeparatorChar) == Path.GetFullPath(to).TrimEnd(Path.DirectorySeparatorChar)) return 0;
            Directory.CreateDirectory(to);
            var n = 0;
            foreach (var file in Directory.GetFiles(from, "key-*.xml"))
            {
                var target = Path.Combine(to, Path.GetFileName(file));
                if (File.Exists(target)) continue;
                File.Copy(file, target);
                n++;
            }
            return n;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}
