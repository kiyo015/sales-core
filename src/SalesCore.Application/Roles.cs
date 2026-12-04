namespace SalesCore.Application;

/// <summary>
/// 役割(業務ルール集「8. 利用者とログイン」の「役割」、2026-10-26 決定)。名前は AspNetRoles.Name にそのまま入る。
/// 1人に複数付けられ、できる操作は付いた役割の合計。役割ごとにできる操作は業務ルール集の表が唯一の定義元。
/// </summary>
public static class Roles
{
    public const string Sales = "営業";
    public const string Accounting = "経理";
    public const string Purchasing = "購買"; // 2026-12-03 本人の決定(段階4。発注・入荷・検収・棚卸)
    public const string Admin = "管理者";

    // 並びは業務ルール集の表の列と同じ(PermissionTests が見出しと比べる)
    public static IReadOnlyList<string> All { get; } = [Sales, Accounting, Purchasing, Admin];
}
