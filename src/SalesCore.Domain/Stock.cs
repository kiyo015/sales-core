namespace SalesCore.Domain;

/// <summary>入出庫の理由。</summary>
public enum StockMovementReason
{
    /// <summary>棚卸の調整(数えた数 − 帳簿の数)。最初の在庫も棚卸で入れる(2026-12-03 本人の決定)。</summary>
    StocktakeAdjustment,

    /// <summary>出荷の確定による出庫(2026-12-09)。</summary>
    Shipment,

    /// <summary>検収で合格した数の入庫(仕入。2026-12-14)。</summary>
    Purchase,

    /// <summary>仕入の取消(赤伝)による出庫。</summary>
    PurchaseCancellation,
}

/// <summary>
/// 在庫(商品 × 倉庫の実在庫)。在庫の数の正は入出庫の履歴(<see cref="StockMovement"/>)で、ここはその合計の写し(業務ルール集「6. 在庫」)。
/// 実在庫を変えるのは <see cref="Move"/> だけで、必ず入出庫の行を1つ作る。写しと履歴の一致は結合テストが確かめる。
/// </summary>
public sealed class Stock
{
    private Stock()
    {
        // DB から読み込むとき(EF Core)に使う
    }

    public Stock(Product product, Warehouse warehouse)
    {
        Product = product;
        Warehouse = warehouse;
    }

    public long Id { get; private set; }

    public Product Product { get; private set; } = null!;

    public Warehouse Warehouse { get; private set; } = null!;

    /// <summary>実在庫(入出庫の履歴の合計)。負にならない(Domain と DB の検査制約 ck_stocks_on_hand)。</summary>
    public decimal OnHandQuantity { get; private set; }

    /// <summary>引当済み(確定していない出荷の指示の数の合計)。0以上・実在庫以下(Domain と DB の検査制約 ck_stocks_allocated)。</summary>
    public decimal AllocatedQuantity { get; private set; }

    /// <summary>使える数(実在庫 − 引当済み)。出荷の指示はこれを超えられない。</summary>
    public decimal AvailableQuantity => OnHandQuantity - AllocatedQuantity;

    /// <summary>入庫は正、出庫は負。実在庫を負にする出庫と、引当済みより少なくする出庫は止める。</summary>
    public StockMovement Move(decimal quantity, StockMovementReason reason, DateOnly movedOn, StocktakeLine? stocktakeLine = null) =>
        Move(quantity, reason, movedOn, stocktakeLine, shipmentLine: null, purchaseRecordLine: null);

    private StockMovement Move(decimal quantity, StockMovementReason reason, DateOnly movedOn, StocktakeLine? stocktakeLine, ShipmentLine? shipmentLine,
        PurchaseRecordLine? purchaseRecordLine)
    {
        if (quantity == 0m)
        {
            throw new InvalidInputException("入出庫の数を0にしない。", nameof(quantity));
        }
        if (OnHandQuantity + quantity < 0m)
        {
            throw new BusinessRuleException(
                $"実在庫が負になる入出庫はできない({Product.Code}・{Warehouse.Code}: 実在庫 {OnHandQuantity:0.###}、入出庫 {quantity:0.###})。");
        }
        if (OnHandQuantity + quantity < AllocatedQuantity)
        {
            throw new BusinessRuleException(
                $"実在庫が出荷の指示の引当済みより少なくなる入出庫はできない({Product.Code}・{Warehouse.Code}: 実在庫 {OnHandQuantity:0.###}、引当済み {AllocatedQuantity:0.###}、入出庫 {quantity:0.###})。");
        }
        OnHandQuantity += quantity;
        return new StockMovement(Product, Warehouse, quantity, reason, movedOn, stocktakeLine, shipmentLine, purchaseRecordLine);
    }

    internal void Allocate(decimal quantity) => AllocatedQuantity += quantity;

    internal void Release(decimal quantity)
    {
        if (quantity > AllocatedQuantity)
        {
            // 指示した時に引き当てた数しか戻さないので、ここに来るのは写しが壊れた時だけ
            throw new InvalidOperationException($"{Product.Code}・{Warehouse.Code} の引当済み {AllocatedQuantity:0.###} より多く戻そうとした({quantity:0.###})。");
        }
        AllocatedQuantity -= quantity;
    }

    internal StockMovement Ship(decimal quantity, DateOnly shippedOn, ShipmentLine line)
    {
        Release(quantity);
        return Move(-quantity, StockMovementReason.Shipment, shippedOn, stocktakeLine: null, line, purchaseRecordLine: null);
    }

    /// <summary>仕入の入庫(赤伝なら出庫)。</summary>
    internal StockMovement Purchase(PurchaseRecordLine line, DateOnly movedOn) =>
        Move(line.Quantity, line.Quantity > 0m ? StockMovementReason.Purchase : StockMovementReason.PurchaseCancellation, movedOn,
            stocktakeLine: null, shipmentLine: null, line);
}

/// <summary>入出庫の履歴の1行。消さず、直さない(取消は打ち消しの入出庫)。</summary>
public sealed class StockMovement
{
    private StockMovement()
    {
        // DB から読み込むとき(EF Core)に使う
    }

    internal StockMovement(Product product, Warehouse warehouse, decimal quantity, StockMovementReason reason, DateOnly movedOn, StocktakeLine? stocktakeLine,
        ShipmentLine? shipmentLine, PurchaseRecordLine? purchaseRecordLine)
    {
        Product = product;
        Warehouse = warehouse;
        Quantity = quantity;
        Reason = reason;
        MovedOn = movedOn;
        StocktakeLine = stocktakeLine;
        ShipmentLine = shipmentLine;
        PurchaseRecordLine = purchaseRecordLine;
    }

    public long Id { get; private set; }

    public Product Product { get; private set; } = null!;

    public Warehouse Warehouse { get; private set; } = null!;

    /// <summary>入庫は正、出庫は負(0にはしない)。</summary>
    public decimal Quantity { get; private set; }

    public StockMovementReason Reason { get; private set; }

    /// <summary>入出庫の日(棚卸の調整は棚卸日)。</summary>
    public DateOnly MovedOn { get; private set; }

    /// <summary>棚卸の調整の時、その明細。</summary>
    public StocktakeLine? StocktakeLine { get; private set; }

    /// <summary>出荷の確定の出庫の時、その出荷明細。</summary>
    public ShipmentLine? ShipmentLine { get; private set; }

    /// <summary>仕入の入庫(赤伝の出庫)の時、その仕入明細。</summary>
    public PurchaseRecordLine? PurchaseRecordLine { get; private set; }
}

/// <summary>出荷明細とその商品の組。受注明細は商品を持たないので、ユースケースが DB から読んで渡す。</summary>
public readonly record struct ShipmentLineProduct(ShipmentLine Line, Product Product);

/// <summary>
/// 出荷と在庫の連動(業務ルール集「6. 在庫」)。引当の表は作らず、確定していない出荷の指示の数を在庫の引当済みに足す。
/// 指示で引き当て(使える数が足りなければ止める)、確定で引当を外して出庫し、指示の取消で引当を戻す。
/// 同時の指示は在庫の版数(楽観ロック)が止める。
/// </summary>
public static class StockAllocation
{
    /// <param name="stocks">在庫(ほかの倉庫の分があってもよい)。在庫の行が無い商品は使える数0。</param>
    public static void Allocate(Warehouse warehouse, IEnumerable<ShipmentLineProduct> lines, IEnumerable<Stock> stocks)
    {
        var byProduct = Of(warehouse, stocks);
        var wanted = lines.GroupBy(l => l.Product)
            .Select(g => (Product: g.Key, Quantity: g.Sum(l => l.Line.Quantity), Stock: byProduct.GetValueOrDefault(g.Key)))
            .OrderBy(w => w.Product.Code, StringComparer.Ordinal)
            .ToList();
        // 足りない商品をすべて並べる(2026-12-09 本人の決定)。1つでも足りなければ、どれも引き当てない
        var shortages = wanted.Where(w => w.Quantity > (w.Stock?.AvailableQuantity ?? 0m))
            .Select(w => $"{w.Product.Code} は指示 {w.Quantity:0.###}、使える数 {w.Stock?.AvailableQuantity ?? 0m:0.###}" +
                         $"(実在庫 {w.Stock?.OnHandQuantity ?? 0m:0.###}、引当済み {w.Stock?.AllocatedQuantity ?? 0m:0.###})")
            .ToList();
        if (shortages.Count > 0)
        {
            throw new BusinessRuleException($"倉庫 {warehouse.Code} の在庫が足りない: {string.Join("、", shortages)}。");
        }
        foreach (var (_, quantity, stock) in wanted)
        {
            stock!.Allocate(quantity);
        }
    }

    /// <summary>指示の取消。指示した時に引き当てた数を戻す。</summary>
    public static void Release(Warehouse warehouse, IEnumerable<ShipmentLineProduct> lines, IEnumerable<Stock> stocks)
    {
        var byProduct = Of(warehouse, stocks);
        foreach (var line in lines)
        {
            StockFor(byProduct, line).Release(line.Line.Quantity);
        }
    }

    /// <summary>確定。引当を外し、出荷日の出庫を明細ごとに作る(実在庫と引当済みが同じ数だけ減る)。</summary>
    public static IReadOnlyList<StockMovement> Ship(Warehouse warehouse, IEnumerable<ShipmentLineProduct> lines, IEnumerable<Stock> stocks, DateOnly shippedOn)
    {
        var byProduct = Of(warehouse, stocks);
        return lines.Select(line => StockFor(byProduct, line).Ship(line.Line.Quantity, shippedOn, line.Line)).ToList();
    }

    private static Dictionary<Product, Stock> Of(Warehouse warehouse, IEnumerable<Stock> stocks) =>
        stocks.Where(s => s.Warehouse == warehouse).ToDictionary(s => s.Product);

    private static Stock StockFor(Dictionary<Product, Stock> byProduct, ShipmentLineProduct line) =>
        byProduct.GetValueOrDefault(line.Product)
            ?? throw new InvalidOperationException($"引き当てた在庫が無い({line.Product.Code})。指示した時に引き当てていれば、在庫の行はある。");
}
