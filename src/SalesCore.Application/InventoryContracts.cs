namespace SalesCore.Application;

// 在庫と棚卸の画面の入力と出力(2026-12-08)。商品・倉庫はコードで指す。

/// <summary>在庫(商品 × 倉庫)。使える数 = 実在庫 − 引当済み(出荷の指示のままの数)。</summary>
public sealed record StockView(string WarehouseCode, string ProductCode, string ProductName, decimal OnHandQuantity, decimal AllocatedQuantity, decimal AvailableQuantity);

/// <summary>
/// 入出庫の履歴の1行(商品 × 倉庫)。残高はその行までの合計(実在庫)。
/// 理由が出荷なら出荷の番号、棚卸の調整なら棚卸の id、仕入・仕入の取消なら仕入の番号(赤伝は赤伝の番号。2026-12-15)を持つ。
/// </summary>
public sealed record StockMovementView(DateOnly MovedOn, string Reason, decimal Quantity, decimal Balance, string? ShipmentNumber, long? StocktakeId, string? PurchaseNumber);

/// <summary>棚卸の一覧の1行。</summary>
public sealed record StocktakeSummaryView(long Id, string WarehouseCode, DateOnly CountedOn, string Status);

/// <summary>棚卸。状態は 実施中・確定・中止(表示用)。操作できるかは <c>IsInProgress</c> で見る(表記を変えても口が黙って消えないように。PR #41 の AIレビュー)。</summary>
public sealed record StocktakeView(long Id, string WarehouseCode, DateOnly CountedOn, string Status, bool IsInProgress, IReadOnlyList<StocktakeLineView> Lines);

/// <summary>棚卸の明細。数えた数は、まだ数えていなければ null。</summary>
public sealed record StocktakeLineView(string ProductCode, string ProductName, decimal BookQuantity, decimal? CountedQuantity);

/// <summary>数えた数を入れる(明細に無い商品は足す)。</summary>
public sealed record CountStocktakeLine(string ProductCode, decimal Quantity);
