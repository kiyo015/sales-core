namespace SalesCore.Domain.Tests;

/// <summary>
/// 在庫(商品 × 倉庫)と入出庫の履歴、棚卸。業務ルール集「6. 在庫」。
/// 棚卸は 2026-12-08 本人の決定: 開始 → 数えた数を入れる → 確定 の2段。開始の時に倉庫の帳簿にある商品を全部並べ、全行を数えないと確定できない。
/// 棚卸日は開始した日。実施中は中止できる。確定すると、数えた数 − 帳簿の数 を調整の入出庫にする。
/// </summary>
public class InventoryTests
{
    private static readonly TaxCategory Standard = new("STD", "標準");
    private static readonly Product Bolt = new("P001", "ボルト", "箱", Standard, 100m);
    private static readonly Product Nut = new("P002", "ナット", "箱", Standard, 50m);
    private static readonly Product Washer = new("P003", "ワッシャー", "箱", Standard, 10m);
    private static readonly Warehouse Main = new("W01", "本社倉庫");
    private static readonly Warehouse Other = new("W02", "第二倉庫");
    private static readonly DateOnly Today = new(2030, 4, 1);

    private static Stock StockOf(Product product, Warehouse warehouse, decimal onHand)
    {
        var stock = new Stock(product, warehouse);
        if (onHand != 0m) stock.Move(onHand, StockMovementReason.StocktakeAdjustment, Today.AddDays(-30));
        return stock;
    }

    [Fact]
    public void 入出庫で実在庫が増減し_入出庫の行ができる()
    {
        var stock = new Stock(Bolt, Main);

        var received = stock.Move(10m, StockMovementReason.StocktakeAdjustment, Today);
        var shipped = stock.Move(-3.5m, StockMovementReason.StocktakeAdjustment, Today.AddDays(1));

        Assert.Equal(6.5m, stock.OnHandQuantity);
        Assert.Equal((Bolt, Main, 10m, Today), (received.Product, received.Warehouse, received.Quantity, received.MovedOn));
        Assert.Equal((-3.5m, Today.AddDays(1)), (shipped.Quantity, shipped.MovedOn));
    }

    // 境目: 実在庫ちょうどの出庫は通り(0になる)、0.001 多いと止まる
    [Fact]
    public void 実在庫を負にする出庫は止まり_実在庫は変わらない()
    {
        var stock = StockOf(Bolt, Main, 5m);

        var error = Assert.Throws<BusinessRuleException>(() => stock.Move(-5.001m, StockMovementReason.StocktakeAdjustment, Today));

        Assert.Contains("実在庫が負になる", error.Message);
        Assert.Equal(5m, stock.OnHandQuantity);
        stock.Move(-5m, StockMovementReason.StocktakeAdjustment, Today);
        Assert.Equal(0m, stock.OnHandQuantity);
    }

    [Fact]
    public void 数が0の入出庫は作らない()
    {
        var stock = StockOf(Bolt, Main, 5m);

        Assert.Throws<InvalidInputException>(() => stock.Move(0m, StockMovementReason.StocktakeAdjustment, Today));
    }

    [Fact]
    public void 開始すると_その倉庫の帳簿にある商品が明細に並び_棚卸日は開始した日()
    {
        Stock[] stocks = [StockOf(Nut, Main, 4m), StockOf(Bolt, Main, 10m), StockOf(Washer, Main, 0m), StockOf(Bolt, Other, 7m)];

        var stocktake = Stocktake.Start(Main, Today, stocks, inProgress: null);

        Assert.Equal((Main, Today, StocktakeStatus.InProgress), (stocktake.Warehouse, stocktake.CountedOn, stocktake.Status));
        // 実在庫が0の商品は並べない(数えるものが無い。あれば足せる)。並びは商品コードの順
        Assert.Equal([(Bolt, 10m, (decimal?)null), (Nut, 4m, null)], stocktake.Lines.Select(l => (l.Product, l.BookQuantity, l.CountedQuantity)));
    }

    [Fact]
    public void 実施中の棚卸がある倉庫では_開始できない()
    {
        var first = Stocktake.Start(Main, Today, [], inProgress: null);

        var error = Assert.Throws<BusinessRuleException>(() => Stocktake.Start(Main, Today, [], inProgress: first));

        Assert.Contains("W01 は棚卸の実施中", error.Message);
    }

    [Fact]
    public void 中止した棚卸の後は_開始できる()
    {
        var cancelled = Stocktake.Start(Main, Today, [], inProgress: null);
        cancelled.Cancel();

        var next = Stocktake.Start(Main, Today, [], inProgress: cancelled);

        Assert.Equal(StocktakeStatus.InProgress, next.Status);
    }

    [Fact]
    public void 数えた数を入れると明細に入り_帳簿に無い商品は帳簿の数0で足す()
    {
        var stocktake = Stocktake.Start(Main, Today, [StockOf(Bolt, Main, 10m)], inProgress: null);

        stocktake.Count(Bolt, 8m);
        stocktake.Count(Nut, 2.5m);
        stocktake.Count(Bolt, 9m); // 数え直しは上書き

        Assert.Equal([(Bolt, 10m, (decimal?)9m), (Nut, 0m, 2.5m)], stocktake.Lines.Select(l => (l.Product, l.BookQuantity, l.CountedQuantity)));
    }

    [Theory]
    [InlineData("-0.001", "0以上")]
    [InlineData("0.0001", "小数3桁まで")]
    [InlineData("1000000000000", "整数部12桁まで")]
    public void 数えた数の誤りは_理由をつけて拒む(string counted, string expected)
    {
        var stocktake = Stocktake.Start(Main, Today, [StockOf(Bolt, Main, 10m)], inProgress: null);

        var error = Assert.Throws<InvalidInputException>(() => stocktake.Count(Bolt, decimal.Parse(counted)));

        Assert.Contains(expected, error.Message);
        Assert.Null(stocktake.Lines.Single().CountedQuantity);
    }

    [Fact]
    public void 数えた数は0にできる()
    {
        var stocktake = Stocktake.Start(Main, Today, [StockOf(Bolt, Main, 10m)], inProgress: null);

        stocktake.Count(Bolt, 0m);

        Assert.Equal(0m, stocktake.Lines.Single().CountedQuantity);
    }

    [Fact]
    public void 数えていない商品が残っていれば_確定できない()
    {
        Stock[] stocks = [StockOf(Bolt, Main, 10m), StockOf(Nut, Main, 4m), StockOf(Washer, Main, 1m)];
        var stocktake = Stocktake.Start(Main, Today, stocks, inProgress: null);
        stocktake.Count(Nut, 4m);

        var error = Assert.Throws<BusinessRuleException>(() => stocktake.Confirm(stocks));

        Assert.Contains("数えていない商品がある(P001、P003)", error.Message);
        Assert.Equal(StocktakeStatus.InProgress, stocktake.Status);
    }

    [Fact]
    public void 明細が無い棚卸は_確定できない()
    {
        var stocktake = Stocktake.Start(Main, Today, [], inProgress: null);

        Assert.Throws<BusinessRuleException>(() => stocktake.Confirm([]));
    }

    // 減る(10 → 8)・増える(帳簿に無い商品 0 → 5)・同じ(3 → 3、入出庫を作らない)
    [Fact]
    public void 確定すると_数えた数と帳簿の数の差が棚卸日の調整の入出庫になり_実在庫が数えた数になる()
    {
        var bolt = StockOf(Bolt, Main, 10m);
        var washer = StockOf(Washer, Main, 3m);
        var otherBolt = StockOf(Bolt, Other, 7m);
        Stock[] stocks = [bolt, washer, otherBolt];
        var stocktake = Stocktake.Start(Main, Today, stocks, inProgress: null);
        stocktake.Count(Bolt, 8m);
        stocktake.Count(Washer, 3m);
        stocktake.Count(Nut, 5m);

        var result = stocktake.Confirm(stocks);

        Assert.Equal(StocktakeStatus.Confirmed, stocktake.Status);
        Assert.Equal(
            [(Bolt, -2m, Today, StockMovementReason.StocktakeAdjustment), (Nut, 5m, Today, StockMovementReason.StocktakeAdjustment)],
            result.Movements.OrderBy(m => m.Product.Code).Select(m => (m.Product, m.Quantity, m.MovedOn, m.Reason)));
        Assert.All(result.Movements, m => Assert.Equal(Main, m.Warehouse));
        Assert.All(result.Movements, m => Assert.Same(stocktake.Lines.Single(l => l.Product == m.Product), m.StocktakeLine));
        var created = Assert.Single(result.Created);
        Assert.Equal((Nut, Main, 5m), (created.Product, created.Warehouse, created.OnHandQuantity));
        Assert.Equal((8m, 3m, 7m), (bolt.OnHandQuantity, washer.OnHandQuantity, otherBolt.OnHandQuantity));
    }

    // 棚卸の間は出荷・入荷を止める(2026-12-08 本人の決定。止めるのは出荷・入荷の側)。止め損ねて帳簿が動いていたら、差が誤った調整になるので確定しない
    [Fact]
    public void 開始の後に帳簿の数が動いていたら_確定できない()
    {
        var bolt = StockOf(Bolt, Main, 10m);
        var stocktake = Stocktake.Start(Main, Today, [bolt], inProgress: null);
        stocktake.Count(Bolt, 8m);
        bolt.Move(-1m, StockMovementReason.StocktakeAdjustment, Today);

        var error = Assert.Throws<BusinessRuleException>(() => stocktake.Confirm([bolt]));

        Assert.Contains("P001 の帳簿の数が、棚卸を始めた後に変わった(開始の時 10、今 9)", error.Message);
        Assert.Equal(9m, bolt.OnHandQuantity);
    }

    [Fact]
    public void 中止すると_入出庫を作らず中止になる()
    {
        var bolt = StockOf(Bolt, Main, 10m);
        var stocktake = Stocktake.Start(Main, Today, [bolt], inProgress: null);
        stocktake.Count(Bolt, 8m);

        stocktake.Cancel();

        Assert.Equal((StocktakeStatus.Cancelled, 10m), (stocktake.Status, bolt.OnHandQuantity));
    }

    [Theory]
    [InlineData(true, "Count")]
    [InlineData(true, "Confirm")]
    [InlineData(true, "Cancel")]
    [InlineData(false, "Count")]
    [InlineData(false, "Confirm")]
    [InlineData(false, "Cancel")]
    public void 確定や中止をした棚卸は_数えることも確定も中止もできない(bool confirmed, string operation)
    {
        var bolt = StockOf(Bolt, Main, 10m);
        var stocktake = Stocktake.Start(Main, Today, [bolt], inProgress: null);
        stocktake.Count(Bolt, 8m);
        if (confirmed) stocktake.Confirm([bolt]);
        else stocktake.Cancel();
        var status = stocktake.Status;

        Action act = operation switch
        {
            "Count" => () => stocktake.Count(Bolt, 7m),
            "Confirm" => () => stocktake.Confirm([bolt]),
            _ => stocktake.Cancel,
        };

        Assert.Contains("実施中の棚卸だけ", Assert.Throws<BusinessRuleException>(act).Message);
        Assert.Equal((status, confirmed ? 8m : 10m), (stocktake.Status, bolt.OnHandQuantity));
    }
}
