using Microsoft.AspNetCore.DataProtection;
using RoleStage.Server.Infrastructure;

namespace RoleStage.Server.Tests;

/// <summary>加密金鑰改放在使用者資料夾：以前放在程式資料夾的金鑰合併過去，已經存的金鑰照樣解得開。</summary>
public class KeyStoreTests
{
    private static string TempDir() => Directory.CreateTempSubdirectory("rs-keys-").FullName;

    private static IDataProtector Protector(string dir)
        => DataProtectionProvider.Create(new DirectoryInfo(dir), b => b.SetApplicationName("RoleStage")).CreateProtector("RoleStage.Secrets.v1");

    [Fact]
    public void 舊位置的金鑰合併到新位置後_舊資料解得開_已有的不覆蓋()
    {
        var oldDir = TempDir();
        var newDir = Path.Combine(TempDir(), "RoleStage", "keys");
        var secret = Protector(oldDir).Protect("sk-舊資料夾存的金鑰");
        Assert.NotEmpty(Directory.GetFiles(oldDir, "key-*.xml"));

        // 新位置還沒有舊的金鑰：解不開
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => Protector(TempDir()).Unprotect(secret));

        Assert.Equal(Directory.GetFiles(oldDir, "key-*.xml").Length, KeyStore.Merge(oldDir, newDir));
        Assert.Equal("sk-舊資料夾存的金鑰", Protector(newDir).Unprotect(secret));
        // 再合併一次：已有的不覆蓋；同一個位置、不存在的位置不做事
        Assert.Equal(0, KeyStore.Merge(oldDir, newDir));
        Assert.Equal(0, KeyStore.Merge(newDir, newDir));
        Assert.Equal(0, KeyStore.Merge(Path.Combine(oldDir, "沒有這個"), newDir));
    }

    [Fact]
    public void 位置_有設定用設定_否則放在使用者資料夾()
    {
        Assert.Equal("/srv/keys", KeyStore.Resolve(" /srv/keys ", "/app"));
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Assert.Equal(string.IsNullOrEmpty(local) ? Path.Combine("/app", "data", "keys") : Path.Combine(local, "RoleStage", "keys"), KeyStore.Resolve(null, "/app"));
        Assert.Equal(Path.Combine("/app", "data", "keys"), KeyStore.Legacy("/app"));
    }
}
