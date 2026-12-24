using RoleStage.Data.Entities;

namespace RoleStage.Server.Relay;

/// <summary>一種處理方式做哪些事（介面上的說明表）。</summary>
public sealed record RelayModeInfo(RelayMode Mode, string Name, string Summary, string Opens, string Stores, string Replies, string Learn, string Memory);

/// <summary>代答的處理方式與它們的定義。「代答」頁、對話頁與擴充功能的面板都用同一套說法。</summary>
public static class RelayModes
{
    private const string Stored = "對話名稱、列表上的預覽，以及打開後看到的完整訊息（存在這個對話自己的紀錄）";
    private const string CanLearn = "可以：背景準備的學習建議與「自己選對話學習」會用（分身代答的話不算）；都要你確認才寫入角色";
    private const string MemoryIf = "不會自動寫入。學習建議經你確認時，才把你自己說的話與對方說的話整理進記憶（分身代答的話不算）";

    /// <summary>由少到多的順序。</summary>
    public static readonly IReadOnlyList<RelayModeInfo> All =
    [
        new(RelayMode.Ignore, "忽略", "什麼都不做，連預覽都不存", "否", "只有對話名稱（讓你之後還能改回來）", "否", "否", "否"),
        new(RelayMode.Record, "不代答", "不打開、不回覆，只存列表上那一行預覽", "否",
            "對話名稱與列表上那一行預覽（最後一則的前幾十個字、時間、未讀數；新的蓋掉舊的）", "否", "否", "否"),
        new(RelayMode.ReadOnly, "只讀不回", "打開讀完整訊息、存起來當學習材料，從不回覆", "會（對方看到已讀）", Stored, "否", CanLearn, MemoryIf),
        new(RelayMode.Draft, "寫草稿", "有新訊息時分身寫好回覆，等你按「送出」", "會（對方看到已讀）", Stored, "寫成草稿，等你按「送出」或「不要」", CanLearn, MemoryIf),
        new(RelayMode.Auto, "自動送出", "分身寫好就送（送出前倒數，可以取消）", "會（對方看到已讀）", Stored, "自動送出（送出前等幾秒，可以改成草稿）", CanLearn, MemoryIf),
    ];

    public static RelayModeInfo Of(RelayMode m) => All.FirstOrDefault(x => x.Mode == m) ?? All[1];

    /// <summary>有新訊息時要打開讀的處理方式。</summary>
    public static bool Reads(RelayMode m) => m is RelayMode.ReadOnly or RelayMode.Draft or RelayMode.Auto;

    /// <summary>會回覆的處理方式。</summary>
    public static bool Replies(RelayMode m) => m is RelayMode.Draft or RelayMode.Auto;
}
