namespace SalesCore.Web.Components.Pages.Purchasing;

/// <summary>発注の状態の表示名(業務ルール集「5. 購買」の名前)。ユースケースは英語の名前(Ordered など)で返す。</summary>
public static class PurchaseOrderStatusText
{
    // 状態を足したら、ここにも足す(PurchasingPageTests が止める)
    public static IReadOnlyDictionary<string, string> Labels { get; } = new Dictionary<string, string>
    {
        ["Ordered"] = "発注済",
        ["PartiallyReceived"] = "一部入荷",
        ["Received"] = "入荷済",
        ["Cancelled"] = "取消",
    };

    public static string Of(string status) => Labels.GetValueOrDefault(status, status);
}

/// <summary>仕入先の請求書の状態の表示名(2026-12-16)。照合済 ／ 不一致 → 照合済・取消。</summary>
public static class SupplierInvoiceStatusText
{
    // 状態を足したら、ここにも足す(SupplierInvoicePageTests が止める)
    public static IReadOnlyDictionary<string, string> Labels { get; } = new Dictionary<string, string>
    {
        ["Matched"] = "照合済",
        ["Unmatched"] = "不一致",
        ["Cancelled"] = "取消",
    };

    public static string Of(string status) => Labels.GetValueOrDefault(status, status);
}

/// <summary>入荷の状態の表示名。入荷(検収待ち) → 検収済。</summary>
public static class GoodsReceiptStatusText
{
    public static IReadOnlyDictionary<string, string> Labels { get; } = new Dictionary<string, string>
    {
        ["Received"] = "検収待ち",
        ["Inspected"] = "検収済",
    };

    public static string Of(string status) => Labels.GetValueOrDefault(status, status);
}
