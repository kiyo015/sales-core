namespace SalesCore.Application;

// 発注の API の入力と出力(2026-12-11)。金額は円。状態は英語の名前(Ordered など。受注と同じ)。

/// <summary>
/// 発注の登録。単価を省くと、発注日に有効な仕入単価(無ければ拒む。明細で入れてもらう)。入荷する倉庫は発注に1つ。
/// 発注日は省けない(省いた日付を 0001-01-01 にしない。入金日・見積日と同じ)。
/// </summary>
public sealed record CreatePurchaseOrder(string SupplierCode, string WarehouseCode, DateOnly? OrderedOn, IReadOnlyList<CreatePurchaseOrderLine>? Lines);

public sealed record CreatePurchaseOrderLine(string ProductCode, decimal Quantity, decimal? UnitCost = null);

public sealed record PurchaseOrderView(
    long Id, string Number, string Status, string SupplierCode, string WarehouseCode, DateOnly OrderedOn, decimal Amount,
    IReadOnlyList<PurchaseOrderLineView> Lines);

public sealed record PurchaseOrderLineView(long Id, string ProductCode, decimal Quantity, decimal UnitCost, decimal ReceivedQuantity, decimal RemainingQuantity);

/// <summary>発注の一覧の1行。金額は税抜合計。</summary>
public sealed record PurchaseOrderSummary(long Id, string Number, string Status, string SupplierCode, string WarehouseCode, DateOnly OrderedOn, decimal Amount);
