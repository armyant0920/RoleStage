# 需要的 NuGet 套件

擁有者公司的電腦連不到 nuget.org，只能用內部的套件來源（Weberp 等）。RoleStage 的套件版本一律選內部來源有的版本，和 ChatNow 的 `ERP` 分支相同。
這份清單是還原時實際用到的全部套件（直接引用的加上它們的相依套件），由 `obj/project.assets.json` 產生。

還原時出現 NU1101（找不到套件）或 NU1102（找不到版本），代表內部來源缺少那個套件或版本，請把錯誤清單交給維護的人，或請 IT 把它加進內部來源。
內部來源缺少某個相依套件的指定版本、但有較新的版本時，NuGet 會改用較新的並提出 NU1603 警告；這種情況多半仍可正常執行，所以不讓建置失敗。

.NET SDK 自帶的「目標套件」（`Microsoft.NETCore.App.Ref`、`Microsoft.AspNetCore.App.Ref` 等）隨 Visual Studio 安裝，不需要從套件來源下載。

## 執行 RoleStage（61 個）

`RoleStage.Server`、`RoleStage.Data`、`RoleStage.Data.SqlServer` 用到的套件，全部都在 ChatNow `ERP` 分支已經從內部來源還原過的清單裡。

| 套件 | 版本 | |
|---|---|---|
| Azure.Core | 1.38.0 |  |
| Azure.Identity | 1.11.4 |  |
| Microsoft.Bcl.AsyncInterfaces | 1.1.1 |  |
| Microsoft.CSharp | 4.5.0 |  |
| Microsoft.Data.SqlClient.SNI.runtime | 5.1.1 |  |
| Microsoft.Data.SqlClient | 5.1.6 |  |
| Microsoft.EntityFrameworkCore.Abstractions | 8.0.11 |  |
| Microsoft.EntityFrameworkCore.Analyzers | 8.0.11 |  |
| Microsoft.EntityFrameworkCore.Relational | 8.0.11 | 直接引用 |
| Microsoft.EntityFrameworkCore.SqlServer | 8.0.11 | 直接引用 |
| Microsoft.EntityFrameworkCore | 8.0.11 | 直接引用 |
| Microsoft.Extensions.ApiDescription.Server | 6.0.5 |  |
| Microsoft.Extensions.Caching.Abstractions | 8.0.0 |  |
| Microsoft.Extensions.Caching.Memory | 8.0.1 |  |
| Microsoft.Extensions.Configuration.Abstractions | 8.0.0 |  |
| Microsoft.Extensions.DependencyInjection.Abstractions | 8.0.2 |  |
| Microsoft.Extensions.DependencyInjection | 8.0.1 |  |
| Microsoft.Extensions.Logging.Abstractions | 8.0.2 |  |
| Microsoft.Extensions.Logging | 8.0.1 |  |
| Microsoft.Extensions.Options | 8.0.2 |  |
| Microsoft.Extensions.Primitives | 8.0.0 |  |
| Microsoft.Identity.Client.Extensions.Msal | 4.61.3 |  |
| Microsoft.Identity.Client | 4.61.3 |  |
| Microsoft.IdentityModel.Abstractions | 6.35.0 |  |
| Microsoft.IdentityModel.JsonWebTokens | 6.35.0 |  |
| Microsoft.IdentityModel.Logging | 6.35.0 |  |
| Microsoft.IdentityModel.Protocols.OpenIdConnect | 6.35.0 |  |
| Microsoft.IdentityModel.Protocols | 6.35.0 |  |
| Microsoft.IdentityModel.Tokens | 6.35.0 |  |
| Microsoft.NETCore.Platforms | 1.1.0 |  |
| Microsoft.NETCore.Targets | 1.1.0 |  |
| Microsoft.OpenApi | 1.6.14 |  |
| Microsoft.SqlServer.Server | 1.0.0 |  |
| Microsoft.Win32.SystemEvents | 6.0.0 |  |
| Swashbuckle.AspNetCore.Swagger | 6.8.0 |  |
| Swashbuckle.AspNetCore.SwaggerGen | 6.8.0 |  |
| Swashbuckle.AspNetCore.SwaggerUI | 6.8.0 |  |
| Swashbuckle.AspNetCore | 6.8.0 | 直接引用 |
| System.ClientModel | 1.0.0 |  |
| System.Configuration.ConfigurationManager | 6.0.1 |  |
| System.Diagnostics.DiagnosticSource | 6.0.1 |  |
| System.Drawing.Common | 6.0.0 |  |
| System.Formats.Asn1 | 8.0.1 |  |
| System.IdentityModel.Tokens.Jwt | 6.35.0 |  |
| System.Memory.Data | 1.0.2 |  |
| System.Memory | 4.5.4 |  |
| System.Numerics.Vectors | 4.5.0 |  |
| System.Runtime.Caching | 6.0.0 |  |
| System.Runtime.CompilerServices.Unsafe | 6.0.0 |  |
| System.Runtime | 4.3.0 |  |
| System.Security.AccessControl | 6.0.0 |  |
| System.Security.Cryptography.Cng | 5.0.0 |  |
| System.Security.Cryptography.ProtectedData | 6.0.0 |  |
| System.Security.Permissions | 6.0.0 |  |
| System.Security.Principal.Windows | 5.0.0 |  |
| System.Text.Encoding.CodePages | 6.0.0 |  |
| System.Text.Encoding | 4.3.0 |  |
| System.Text.Encodings.Web | 6.0.0 |  |
| System.Text.Json | 4.7.2 |  |
| System.Threading.Tasks.Extensions | 4.5.4 |  |
| System.Windows.Extensions | 6.0.0 |  |

## 測試專案另外需要（37 個）

`tests/RoleStage.Server.Tests` 用到的。直接引用的 4 個已從內部來源的錯誤訊息確認有那個版本；相依套件沒有逐一確認。
測試專案缺套件時只影響測試，按 F5 執行 RoleStage 不受影響（Visual Studio 預設只建置啟動專案和它的相依專案）。

| 套件 | 版本 | |
|---|---|---|
| Microsoft.AspNetCore.Mvc.Testing | 8.0.11 | 直接引用 |
| Microsoft.AspNetCore.TestHost | 8.0.11 |  |
| Microsoft.CodeCoverage | 18.11.0 |  |
| Microsoft.Extensions.Configuration.Binder | 8.0.2 |  |
| Microsoft.Extensions.Configuration.CommandLine | 8.0.0 |  |
| Microsoft.Extensions.Configuration.EnvironmentVariables | 8.0.0 |  |
| Microsoft.Extensions.Configuration.FileExtensions | 8.0.1 |  |
| Microsoft.Extensions.Configuration.Json | 8.0.1 |  |
| Microsoft.Extensions.Configuration.UserSecrets | 8.0.1 |  |
| Microsoft.Extensions.Configuration | 8.0.0 |  |
| Microsoft.Extensions.DependencyModel | 8.0.2 |  |
| Microsoft.Extensions.Diagnostics.Abstractions | 8.0.1 |  |
| Microsoft.Extensions.Diagnostics | 8.0.1 |  |
| Microsoft.Extensions.FileProviders.Abstractions | 8.0.0 |  |
| Microsoft.Extensions.FileProviders.Physical | 8.0.0 |  |
| Microsoft.Extensions.FileSystemGlobbing | 8.0.0 |  |
| Microsoft.Extensions.Hosting.Abstractions | 8.0.1 |  |
| Microsoft.Extensions.Hosting | 8.0.1 |  |
| Microsoft.Extensions.Logging.Configuration | 8.0.1 |  |
| Microsoft.Extensions.Logging.Console | 8.0.1 |  |
| Microsoft.Extensions.Logging.Debug | 8.0.1 |  |
| Microsoft.Extensions.Logging.EventLog | 8.0.1 |  |
| Microsoft.Extensions.Logging.EventSource | 8.0.1 |  |
| Microsoft.Extensions.Options.ConfigurationExtensions | 8.0.0 |  |
| Microsoft.NET.Test.Sdk | 18.11.0 | 直接引用 |
| Microsoft.TestPlatform.ObjectModel | 18.11.0 |  |
| Microsoft.TestPlatform.TestHost | 18.11.0 |  |
| System.Diagnostics.EventLog | 8.0.1 |  |
| System.IO.Pipelines | 8.0.0 |  |
| xunit.abstractions | 2.0.3 |  |
| xunit.analyzers | 1.16.0 |  |
| xunit.assert | 2.9.2 |  |
| xunit.core | 2.9.2 |  |
| xunit.extensibility.core | 2.9.2 |  |
| xunit.extensibility.execution | 2.9.2 |  |
| xunit.runner.visualstudio | 4.0.1 | 直接引用 |
| xunit | 2.9.2 | 直接引用 |

## 新增遷移時才需要的設計工具

`Microsoft.EntityFrameworkCore.Design` 只有新增遷移（`dotnet ef migrations add`）時需要，它會帶進 Roslyn、Humanizer 等一串套件，所以平常不引用。
在一般環境的電腦上新增遷移時，先設定環境變數 `RoleStageEfTools=true`（見 `CLAUDE.md`）。擁有者的電腦只執行、不新增遷移，不需要這個套件。

## 升級套件之前

先確認內部來源有新版本（例如在公司的 Visual Studio 用「管理 NuGet 套件」查看），再改 `Directory.Packages.props`，
並在一般環境還原後，依各專案 `obj/project.assets.json` 的 `libraries` 更新這份清單。
