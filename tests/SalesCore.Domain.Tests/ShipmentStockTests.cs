namespace SalesCore.Domain.Tests;

/// <summary>
/// 出荷と在庫の連動(業務ルール集「6. 在庫」)。出荷を指示した時に引き当て、確定で出庫し、指示の取消で引当を戻す(2026-12-03 本人の決定)。
/// 足りない時は、足りない商品をすべて並べ、指示した数と使える数を出す(2026-12-09 本人の決定)。
/// 実施中の棚卸がある倉庫と、最後に確定した棚卸日以前の日付では、出荷を確定できない(2026-12-08・2026-12-09 本人の決定)。
/// </summary>
public class ShipmentStockTests
{
    private static readonly TaxCategory StandardCategory = new("STD", "標準");
    private static readonly Product Bolt = new("P001", "ボルト", "箱", StandardCategory, 100m);
    private static readonly Product Nut = new("P002", "ナット", "箱", StandardCategory, 50m);
    private static readonly Product Washer = new("P003", "ワッシャー", "箱", StandardCategory, 10m);
    private static readonly Warehouse Main = new("W01", "本社倉庫");
    private static readonly Warehouse Other = new("W02", "第二倉庫");
    private static readonly Customer HeadOffice = new("C001", "本社", 31);
    private static readonly DateOnly Today = new(2030, 4, 15);

    private static Stock StockOf(Product product, Warehouse warehouse, decimal onHand)
    {
        var stock = new Stock(product, warehouse);
        if (onHand != 0m) stock.Move(onHand, StockMovementReason.StocktakeAdjustment, Today.AddDays(-30));
        return stock;
    }

    // 受注明細は商品を持たないので、テストでは明細と商品の組を作って渡す(ユースケースは DB の商品を渡す)
    private static List<ShipmentLineProduct> Instruct(params (Product Product, decimal Quantity)[] lines)
    {
        var orderLines = lines.Select(l => new SalesOrderLine(l.Quantity + 100m, 100m, TaxRate.Of(10m))).ToList();
        var order = new SalesOrder(HeadOffice, Today.AddDays(-60), orderLines, Money.Of(1_000_000m));
        order.Approve();
        var shipment = order.InstructShipment(orderLines.Select((line, i) => new OrderLineQuantity(line, lines[i].Quantity)));
        return shipment.Lines.Select((line, i) => new ShipmentLineProduct(line, lines[i].Product)).ToList();
    }

    [Fact]
    public void 指示すると引当済みが増えて使える数が減り_実在庫は変わらない()
    {
        var stock = StockOf(Bolt, Main, 10m);

        StockAllocation.Allocate(Main, Instruct((Bolt, 3m)), [stock]);

        Assert.Equal((10m, 3m, 7m), (stock.OnHandQuantity, stock.AllocatedQuantity, stock.AvailableQuantity));
    }

    // 境目: 使える数ちょうどは通り、0.001 多いと止まる
    [Fact]
    public void 使える数ちょうどは引き当てられ_少しでも多いと止まる()
    {
        var stock = StockOf(Bolt, Main, 10m);
        StockAllocation.Allocate(Main, Instruct((Bolt, 7m)), [stock]);

        var error = Assert.Throws<BusinessRuleException>(() => StockAllocation.Allocate(Main, Instruct((Bolt, 3.001m)), [stock]));
        StockAllocation.Allocate(Main, Instruct((Bolt, 3m)), [stock]);

        Assert.Equal("倉庫 W01 の在庫が足りない: P001 は指示 3.001、使える数 3(実在庫 10、引当済み 7)。", error.Message);
        Assert.Equal((10m, 10m, 0m), (stock.OnHandQuantity, stock.AllocatedQuantity, stock.AvailableQuantity));
    }

    // 足りない商品をすべて商品コードの順に並べる(2026-12-09 本人の決定)。足りる商品も含め、どれも引き当てない
    [Fact]
    public void 足りない商品をすべて並べて止まり_足りる商品も引き当てない()
    {
        var bolt = StockOf(Bolt, Main, 10m);
        var washer = StockOf(Washer, Main, 1m);
        StockAllocation.Allocate(Main, Instruct((Bolt, 7m)), [bolt]);

        var error = Assert.Throws<BusinessRuleException>(() =>
            StockAllocation.Allocate(Main, Instruct((Washer, 2m), (Nut, 1m), (Bolt, 1m)), [bolt, washer]));

        Assert.Equal(
            "倉庫 W01 の在庫が足りない: P002 は指示 1、使える数 0(実在庫 0、引当済み 0)、P003 は指示 2、使える数 1(実在庫 1、引当済み 0)。",
            error.Message);
        Assert.Equal((7m, 0m), (bolt.AllocatedQuantity, washer.AllocatedQuantity));
    }

    [Fact]
    public void 同じ商品の明細は合わせて足りるかを見る()
    {
        var stock = StockOf(Bolt, Main, 7m);

        var error = Assert.Throws<BusinessRuleException>(() => StockAllocation.Allocate(Main, Instruct((Bolt, 4m), (Bolt, 4m)), [stock]));

        Assert.Equal("倉庫 W01 の在庫が足りない: P001 は指示 8、使える数 7(実在庫 7、引当済み 0)。", error.Message);
        Assert.Equal(0m, stock.AllocatedQuantity);
    }

    [Fact]
    public void ほかの倉庫の在庫は使わない()
    {
        var other = StockOf(Bolt, Other, 10m);

        var error = Assert.Throws<BusinessRuleException>(() => StockAllocation.Allocate(Main, Instruct((Bolt, 1m)), [other]));

        Assert.Equal("倉庫 W01 の在庫が足りない: P001 は指示 1、使える数 0(実在庫 0、引当済み 0)。", error.Message);
        Assert.Equal(0m, other.AllocatedQuantity);
    }

    [Fact]
    public void 確定すると実在庫と引当済みが同じ数だけ減り_出荷日の出庫ができる()
    {
        var bolt = StockOf(Bolt, Main, 10m);
        var nut = StockOf(Nut, Main, 5m);
        var lines = Instruct((Bolt, 3m), (Nut, 5m));
        StockAllocation.Allocate(Main, lines, [bolt, nut]);

        var movements = StockAllocation.Ship(Main, lines, [bolt, nut], Today);

        Assert.Equal((7m, 0m, 7m), (bolt.OnHandQuantity, bolt.AllocatedQuantity, bolt.AvailableQuantity));
        Assert.Equal((0m, 0m), (nut.OnHandQuantity, nut.AllocatedQuantity));
        Assert.Equal(
            [(Bolt, Main, -3m, StockMovementReason.Shipment, Today, lines[0].Line), (Nut, Main, -5m, StockMovementReason.Shipment, Today, lines[1].Line)],
            movements.Select(m => (m.Product, m.Warehouse, m.Quantity, m.Reason, m.MovedOn, m.ShipmentLine)));
    }

    [Fact]
    public void 指示を取り消すと引当済みが戻る()
    {
        var stock = StockOf(Bolt, Main, 10m);
        var lines = Instruct((Bolt, 3m));
        StockAllocation.Allocate(Main, lines, [stock]);

        StockAllocation.Release(Main, lines, [stock]);

        Assert.Equal((10m, 0m, 10m), (stock.OnHandQuantity, stock.AllocatedQuantity, stock.AvailableQuantity));
    }

    // 引当済みは実在庫以下(DB の検査制約 ck_stocks_allocated と同じ)。棚卸の調整でも、引当済みより少なくはできない
    [Fact]
    public void 実在庫を引当済みより少なくする入出庫は止まる()
    {
        var stock = StockOf(Bolt, Main, 10m);
        StockAllocation.Allocate(Main, Instruct((Bolt, 6m)), [stock]);

        var error = Assert.Throws<BusinessRuleException>(() => stock.Move(-4.001m, StockMovementReason.StocktakeAdjustment, Today));
        stock.Move(-4m, StockMovementReason.StocktakeAdjustment, Today);

        Assert.Equal("実在庫が出荷の指示の引当済みより少なくなる入出庫はできない(P001・W01: 実在庫 10、引当済み 6、入出庫 -4.001)。", error.Message);
        Assert.Equal((6m, 6m), (stock.OnHandQuantity, stock.AllocatedQuantity));
    }

    [Fact]
    public void 数えた数が引当済みより少ない棚卸は確定せず_理由を出す()
    {
        var stock = StockOf(Bolt, Main, 10m);
        StockAllocation.Allocate(Main, Instruct((Bolt, 6m)), [stock]);
        var stocktake = Stocktake.Start(Main, Today, [stock], inProgress: null);
        stocktake.Count(Bolt, 5m);

        var error = Assert.Throws<BusinessRuleException>(() => stocktake.Confirm([stock]));
        stocktake.Count(Bolt, 6m);
        stocktake.Confirm([stock]);

        Assert.Equal("P001 の数えた数 5 が、出荷の指示の引当済み 6 より少ない。出荷の指示を取り消してから確定する。", error.Message);
        Assert.Equal((6m, 6m, StocktakeStatus.Confirmed), (stock.OnHandQuantity, stock.AllocatedQuantity, stocktake.Status));
    }

    [Fact]
    public void 実施中の棚卸がある倉庫では_出荷を確定できない()
    {
        var inProgress = Stocktake.Start(Main, Today.AddDays(-1), [], inProgress: null);

        var error = Assert.Throws<BusinessRuleException>(() => Stocktake.EnsureCanMove(Main, [inProgress], Today, "出荷日"));

        Assert.Equal("倉庫 W01 は棚卸の実施中。棚卸を確定か中止してから。", error.Message);
    }

    // 境目: 最後に確定した棚卸の棚卸日と同じ日は止まり、翌日は通る(2026-12-09 本人の決定)。中止した棚卸とほかの倉庫の棚卸は見ない
    [Fact]
    public void 最後に確定した棚卸日以前の日付では_出荷を確定できない()
    {
        var older = Confirmed(Main, Today.AddDays(-10));
        var last = Confirmed(Main, Today);
        var cancelled = Stocktake.Start(Main, Today.AddDays(5), [], inProgress: null);
        cancelled.Cancel();
        var other = Confirmed(Other, Today.AddDays(5));

        var error = Assert.Throws<BusinessRuleException>(() => Stocktake.EnsureCanMove(Main, [older, last, cancelled, other], Today, "出荷日"));
        Stocktake.EnsureCanMove(Main, [older, last, cancelled, other], Today.AddDays(1), "出荷日");

        Assert.Equal("出荷日 2030-04-15 は、倉庫 W01 の最後の棚卸日(2030-04-15)より後にする(棚卸で数えた後の物だけを出庫にする)。", error.Message);
    }

    private static Stocktake Confirmed(Warehouse warehouse, DateOnly countedOn)
    {
        var stocktake = Stocktake.Start(warehouse, countedOn, [], inProgress: null);
        stocktake.Count(Washer, 0m);
        stocktake.Confirm([]);
        return stocktake;
    }
}
