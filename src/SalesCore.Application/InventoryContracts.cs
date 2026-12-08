namespace SalesCore.Application;

// 在庫と棚卸の画面の入力と出力(2026-12-08)。商品・倉庫はコードで指す。

/// <summary>在庫(商品 × 倉庫の実在庫)。</summary>
public sealed record StockView(string WarehouseCode, string ProductCode, string ProductName, decimal OnHandQuantity);

/// <summary>棚卸。状態は 実施中・確定・中止。</summary>
public sealed record StocktakeView(long Id, string WarehouseCode, DateOnly CountedOn, string Status, IReadOnlyList<StocktakeLineView> Lines);

/// <summary>棚卸の明細。数えた数は、まだ数えていなければ null。</summary>
public sealed record StocktakeLineView(string ProductCode, string ProductName, decimal BookQuantity, decimal? CountedQuantity);

/// <summary>数えた数を入れる(明細に無い商品は足す)。</summary>
public sealed record CountStocktakeLine(string ProductCode, decimal Quantity);
