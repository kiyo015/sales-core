namespace SalesCore.Domain;

/// <summary>入出庫の理由。出荷(Day67)・入荷(Day70)は作る日に足す。</summary>
public enum StockMovementReason
{
    /// <summary>棚卸の調整(数えた数 − 帳簿の数)。最初の在庫も棚卸で入れる(2026-12-03 本人の決定)。</summary>
    StocktakeAdjustment,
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

    /// <summary>入庫は正、出庫は負。実在庫を負にする出庫は止める。</summary>
    public StockMovement Move(decimal quantity, StockMovementReason reason, DateOnly movedOn, StocktakeLine? stocktakeLine = null)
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
        OnHandQuantity += quantity;
        return new StockMovement(Product, Warehouse, quantity, reason, movedOn, stocktakeLine);
    }
}

/// <summary>入出庫の履歴の1行。消さず、直さない(取消は打ち消しの入出庫)。</summary>
public sealed class StockMovement
{
    private StockMovement()
    {
        // DB から読み込むとき(EF Core)に使う
    }

    internal StockMovement(Product product, Warehouse warehouse, decimal quantity, StockMovementReason reason, DateOnly movedOn, StocktakeLine? stocktakeLine)
    {
        Product = product;
        Warehouse = warehouse;
        Quantity = quantity;
        Reason = reason;
        MovedOn = movedOn;
        StocktakeLine = stocktakeLine;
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
}
