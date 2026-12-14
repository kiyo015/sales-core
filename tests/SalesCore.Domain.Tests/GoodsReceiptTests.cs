namespace SalesCore.Domain.Tests;

/// <summary>
/// 入荷・検収と仕入(業務ルール集「5. 購買」。2026-12-14 本人の決定)。
/// 入荷は発注の累計に足すだけで在庫も仕入も動かさない。検収で合格した数だけ、検収日に仕入を立てて入庫する。
/// 不合格の数と、取り消した仕入の数は発注の残りに戻す。仕入の取消は赤伝(取り消した日の日付・負の数)。
/// </summary>
public class GoodsReceiptTests
{
    private static readonly DateOnly Today = new(2026, 12, 14);
    private static readonly DateOnly OrderedOn = new(2026, 12, 10);
    private static readonly Supplier Maker = new("S001", "部品メーカー", 31);
    private static readonly Warehouse Main = new("W01", "本社倉庫");
    private static readonly TaxCategory Standard = new("STD", "標準");
    private static readonly Product Bolt = new("P001", "ボルト", "箱", Standard, 100m);
    private static readonly Product Nut = new("P002", "ナット", "箱", Standard, 50m);
    private static readonly Dictionary<Product, TaxRate> TaxRates = new() { [Bolt] = TaxRate.Of(10m), [Nut] = TaxRate.Of(8m) };

    // ボルト10(単価80)とナット5(単価33.33)の発注
    private static PurchaseOrder Order() =>
        new(Maker, Main, OrderedOn, [new PurchaseOrderLine(Bolt, 10m, 80m), new PurchaseOrderLine(Nut, 5m, 33.33m)], Today);

    private static (PurchaseOrder Order, GoodsReceipt Receipt) Received(decimal bolt = 10m, decimal nut = 5m)
    {
        var order = Order();
        var receipt = order.Receive(Today, [new(order.Lines[0], bolt), new(order.Lines[1], nut)], Today);
        return (order, receipt);
    }

    private static PurchaseRecord? Inspect(GoodsReceipt receipt, params decimal[] accepted) =>
        receipt.Inspect(Today, receipt.Lines.Select((line, i) => new AcceptedQuantity(line, accepted[i])), TaxRates, Today);

    // ── 入荷 ──
    [Fact]
    public void 入荷は検収待ちの伝票を作り_発注の累計に足すが_仕入はまだ無い()
    {
        var (order, receipt) = Received(bolt: 4m, nut: 5m);

        Assert.Equal((GoodsReceiptStatus.Received, Today, (DateOnly?)null), (receipt.Status, receipt.ReceivedOn, receipt.InspectedOn));
        Assert.Same(order, receipt.PurchaseOrder);
        Assert.Equal([(order.Lines[0], 4m), (order.Lines[1], 5m)], receipt.Lines.Select(l => (l.OrderLine, l.Quantity)));
        Assert.All(receipt.Lines, l => Assert.Null(l.AcceptedQuantity));
        Assert.Equal((4m, 5m), (order.Lines[0].ReceivedQuantity, order.Lines[1].ReceivedQuantity));
        Assert.Equal(PurchaseOrderStatus.PartiallyReceived, order.Status);
    }

    // 入荷日は入力し、発注日から日本時間の今日まで(2026-12-14 本人の決定)
    [Fact]
    public void 入荷日は発注日から今日まで_前日と明日は拒み_発注を変えない()
    {
        var order = Order();
        Assert.Throws<InvalidInputException>(() => order.Receive(OrderedOn.AddDays(-1), [new(order.Lines[0], 1m)], Today));
        var error = Assert.Throws<InvalidInputException>(() => order.Receive(Today.AddDays(1), [new(order.Lines[0], 1m)], Today));
        Assert.Contains("2026-12-15", error.Message);
        Assert.Equal((0m, PurchaseOrderStatus.Ordered), (order.Lines[0].ReceivedQuantity, order.Status));

        Assert.Equal(OrderedOn, order.Receive(OrderedOn, [new(order.Lines[0], 1m)], Today).ReceivedOn);
    }

    // ── 検収 ──
    // 検収で合格した数だけ仕入を立てる(2026-12-14 本人の決定)。不合格の数は発注の残りに戻す(同じ発注で入荷し直せる)
    [Fact]
    public void 検収で合格した数だけ検収日に仕入を立て_不合格は発注の残りに戻す()
    {
        var (order, receipt) = Received();

        var record = Inspect(receipt, 7m, 5m)!;

        Assert.Equal((GoodsReceiptStatus.Inspected, (DateOnly?)Today), (receipt.Status, receipt.InspectedOn));
        Assert.Equal([7m, 5m], receipt.Lines.Select(l => l.AcceptedQuantity!.Value));
        Assert.Equal((Today, Maker, (PurchaseRecord?)null), (record.RecordedOn, record.Supplier, record.Reverses));
        Assert.Same(receipt, record.GoodsReceipt);
        Assert.Equal((7m, 0m), (order.Lines[0].ReceivedQuantity, order.Lines[1].RemainingQuantity)); // 不合格の3はボルトの残りに戻る
        Assert.Equal(PurchaseOrderStatus.PartiallyReceived, order.Status);

        order.Receive(Today, [new(order.Lines[0], 3m)], Today); // 再納品
        Assert.Equal(PurchaseOrderStatus.Received, order.Status);
    }

    // 単価は発注明細の単価、税率は検収日の税率を写す(金額は累計差分。累計0からの1回目なので単価 × 数量の四捨五入と同じ。消費税は仕入先の請求書で丸める。2026-12-14 本人の決定)
    [Fact]
    public void 仕入の明細は_発注の単価と検収日の税率を写し_合格の数の金額を累計差分で決める()
    {
        var (_, receipt) = Received(bolt: 10m, nut: 3m);

        var record = Inspect(receipt, 10m, 3m)!;

        Assert.Equal(
            [(Bolt, 10m, 80m, TaxRate.Of(10m), Money.Of(800m)), (Nut, 3m, 33.33m, TaxRate.Of(8m), Money.Of(100m))], // 33.33 × 3 = 99.99 → 100
            record.Lines.Select(l => (l.Product, l.Quantity, l.UnitCost, l.TaxRate, l.Amount)));
        Assert.Equal(receipt.Lines, record.Lines.Select(l => l.GoodsReceiptLine));
        Assert.Equal(Money.Of(900m), record.Amount);
    }

    [Fact]
    public void 合格が0の明細は仕入に入れず_全部不合格なら仕入を立てずに発注は発注済に戻る()
    {
        var (order, receipt) = Received(bolt: 10m, nut: 5m);
        Assert.Equal([Bolt], Inspect(receipt, 10m, 0m)!.Lines.Select(l => l.Product));

        var (order2, receipt2) = Received(bolt: 2m, nut: 1m);
        Assert.Null(Inspect(receipt2, 0m, 0m));
        Assert.Equal(GoodsReceiptStatus.Inspected, receipt2.Status);
        Assert.Equal((0m, 0m, PurchaseOrderStatus.Ordered), (order2.Lines[0].ReceivedQuantity, order2.Lines[1].ReceivedQuantity, order2.Status));
        Assert.Equal((10m, 0m), (order.Lines[0].ReceivedQuantity, order.Lines[1].ReceivedQuantity));
    }

    // 検収日は入力し、入荷日から日本時間の今日まで(2026-12-14 本人の決定)
    [Fact]
    public void 検収日は入荷日から今日まで_前日と明日は拒む()
    {
        var order = Order();
        var receipt = order.Receive(OrderedOn.AddDays(1), [new(order.Lines[0], 1m)], Today);
        AcceptedQuantity[] all = [new(receipt.Lines[0], 1m)];

        Assert.Throws<InvalidInputException>(() => receipt.Inspect(OrderedOn, all, TaxRates, Today));
        var error = Assert.Throws<InvalidInputException>(() => receipt.Inspect(Today.AddDays(1), all, TaxRates, Today));
        Assert.Contains("2026-12-15", error.Message);
        Assert.Equal(GoodsReceiptStatus.Received, receipt.Status);

        Assert.Equal(OrderedOn.AddDays(1), receipt.Inspect(OrderedOn.AddDays(1), all, TaxRates, Today)!.RecordedOn);
    }

    // 合格の数は全行に1度ずつ。0以上・入荷数以下・小数3桁まで。1行でも誤れば、どの行も変えない
    public static TheoryData<string, decimal, decimal> WrongAcceptances() => new()
    {
        { "入荷数を超える", 10.001m, 5m },
        { "負", -1m, 5m },
        { "小数4桁", 1.0001m, 5m },
        { "2行目だけ超える", 10m, 5.001m },
    };

    [Theory]
    [MemberData(nameof(WrongAcceptances))]
    public void 合格の数を誤れば検収せず_どの行も変えない(string _, decimal bolt, decimal nut)
    {
        var (order, receipt) = Received();

        Assert.Throws<InvalidInputException>(() => Inspect(receipt, bolt, nut));

        Assert.Equal(GoodsReceiptStatus.Received, receipt.Status);
        Assert.All(receipt.Lines, l => Assert.Null(l.AcceptedQuantity));
        Assert.Equal((10m, 5m), (order.Lines[0].ReceivedQuantity, order.Lines[1].ReceivedQuantity));
    }

    [Fact]
    public void 検収の明細は_この入荷の全行に1度ずつ()
    {
        var (_, receipt) = Received();
        var (_, other) = Received();
        var (bolt, nut) = (receipt.Lines[0], receipt.Lines[1]);

        Assert.Throws<InvalidInputException>(() => receipt.Inspect(Today, [new(bolt, 10m)], TaxRates, Today)); // ナットが無い
        Assert.Throws<InvalidInputException>(() => receipt.Inspect(Today, [new(bolt, 10m), new(bolt, 10m)], TaxRates, Today));
        Assert.Throws<InvalidInputException>(() => receipt.Inspect(Today, [new(bolt, 10m), new(other.Lines[1], 5m)], TaxRates, Today));
        Assert.Equal(GoodsReceiptStatus.Received, receipt.Status);
        _ = nut;
    }

    [Fact]
    public void 検収済の入荷はもう検収できない()
    {
        var (order, receipt) = Received();
        Inspect(receipt, 7m, 5m);

        Assert.Throws<BusinessRuleException>(() => Inspect(receipt, 10m, 5m));
        Assert.Equal(7m, order.Lines[0].ReceivedQuantity);
    }

    // ── 入庫 ──
    [Fact]
    public void 仕入の数だけ検収日に入庫し_在庫の行が無い商品は作る()
    {
        var (_, receipt) = Received();
        var record = Inspect(receipt, 7m, 5m)!;
        var boltStock = new Stock(Bolt, Main);
        boltStock.Move(2m, StockMovementReason.StocktakeAdjustment, OrderedOn);
        var stocks = new List<Stock> { boltStock, new(Nut, new Warehouse("W02", "第二倉庫")) };

        var movements = record.MoveStocks(stocks);

        Assert.Equal(
            [(Bolt, Main, 7m, StockMovementReason.Purchase, Today), (Nut, Main, 5m, StockMovementReason.Purchase, Today)],
            movements.Select(m => (m.Product, m.Warehouse, m.Quantity, m.Reason, m.MovedOn)));
        Assert.Equal(record.Lines, movements.Select(m => m.PurchaseRecordLine));
        Assert.Equal(9m, boltStock.OnHandQuantity);
        var nutStock = Assert.Single(stocks, s => s.Product == Nut && s.Warehouse == Main); // ほかの倉庫の行は使わない
        Assert.Equal(5m, nutStock.OnHandQuantity);
    }

    // ── 仕入の取消(赤黒。2026-12-14 本人の決定) ──
    [Fact]
    public void 取消は取り消した日の赤伝を作り_取り消した数を発注の残りに戻す()
    {
        var (order, receipt) = Received();
        var record = Inspect(receipt, 10m, 5m)!;
        Assert.Equal(PurchaseOrderStatus.Received, order.Status);
        var cancelledOn = Today.AddDays(3);

        var reversal = record.Cancel(cancelledOn);

        Assert.True(record.IsCancelled);
        Assert.Equal((cancelledOn, Maker, false), (reversal.RecordedOn, reversal.Supplier, reversal.IsCancelled));
        Assert.Same(record, reversal.Reverses);
        Assert.Same(receipt, reversal.GoodsReceipt);
        Assert.Equal(
            [(Bolt, -10m, 80m, TaxRate.Of(10m), Money.Of(-800m)), (Nut, -5m, 33.33m, TaxRate.Of(8m), Money.Of(-167m))], // 33.33 × 5 = 166.65 → 167
            reversal.Lines.Select(l => (l.Product, l.Quantity, l.UnitCost, l.TaxRate, l.Amount)));
        Assert.Equal(Money.Zero, record.Amount + reversal.Amount);
        Assert.Equal((0m, 0m, PurchaseOrderStatus.Ordered), (order.Lines[0].ReceivedQuantity, order.Lines[1].ReceivedQuantity, order.Status));
    }

    [Fact]
    public void 一部入荷のうち1件の仕入を取り消すと_ほかの入荷の分は残る()
    {
        var order = Order();
        var first = order.Receive(Today, [new(order.Lines[0], 6m)], Today);
        var second = order.Receive(Today, [new(order.Lines[0], 4m), new(order.Lines[1], 5m)], Today);
        first.Inspect(Today, [new(first.Lines[0], 6m)], TaxRates, Today);
        var record = second.Inspect(Today, [new(second.Lines[0], 4m), new(second.Lines[1], 5m)], TaxRates, Today)!;

        record.Cancel(Today);

        Assert.Equal((6m, 0m, PurchaseOrderStatus.PartiallyReceived), (order.Lines[0].ReceivedQuantity, order.Lines[1].ReceivedQuantity, order.Status));
    }

    // 分割入荷の仕入の額は累計差分(業務ルール集「1.」。仕入の累計 × 発注明細の単価を丸めた額の差)。
    // 33.33円 × 1個を3回検収すると 33・34・33 で、一括の 100円と合う(1回ごとに丸めると 99円)。
    // 赤伝も累計差分なので、元の仕入と1円違うことがある。全部取り消せば、仕入の合計は 0 に戻る
    [Fact]
    public void 分割入荷の仕入の額は累計差分で_1個ずつ3回でも一括と同じ_取消も累計差分()
    {
        var order = Order();
        var records = Enumerable.Range(0, 3)
            .Select(_ => Inspect(order.Receive(Today, [new(order.Lines[1], 1m)], Today), 1m)!)
            .ToList();
        Assert.Equal([33m, 34m, 33m], records.Select(r => r.Amount.Yen)); // 33.33 → 33、66.66 → 67、99.99 → 100

        var middle = records[1].Cancel(Today);
        Assert.Equal(-33m, middle.Amount.Yen); // 累計 3 → 2: 67 − 100。元の仕入の 34 とは1円違う
        var reversals = new[] { middle, records[0].Cancel(Today), records[2].Cancel(Today) };

        Assert.Equal(0m, records.Concat(reversals).Sum(r => r.Amount.Yen));
        Assert.Equal(0m, order.Lines[1].PurchasedQuantity);
    }

    [Fact]
    public void 赤伝と_取り消した仕入は_取り消せない()
    {
        var (order, receipt) = Received();
        var record = Inspect(receipt, 10m, 5m)!;
        var reversal = record.Cancel(Today);

        Assert.Throws<BusinessRuleException>(() => record.Cancel(Today));
        Assert.Throws<BusinessRuleException>(() => reversal.Cancel(Today));
        Assert.Equal((0m, 0m), (order.Lines[0].ReceivedQuantity, order.Lines[1].ReceivedQuantity)); // 2度戻さない
    }

    [Fact]
    public void 赤伝は入庫を打ち消す出庫を作り_実在庫が足りなければ止める()
    {
        var (_, receipt) = Received();
        var record = Inspect(receipt, 10m, 5m)!;
        var stocks = new List<Stock>();
        record.MoveStocks(stocks);
        var reversal = record.Cancel(Today);

        var movements = reversal.MoveStocks(stocks);

        Assert.Equal([(-10m, StockMovementReason.PurchaseCancellation), (-5m, StockMovementReason.PurchaseCancellation)],
            movements.Select(m => (m.Quantity, m.Reason)));
        Assert.All(stocks, s => Assert.Equal(0m, s.OnHandQuantity));

        var (_, receipt2) = Received();
        var record2 = Inspect(receipt2, 10m, 5m)!;
        var shipped = new List<Stock>();
        record2.MoveStocks(shipped);
        shipped[0].Move(-1m, StockMovementReason.StocktakeAdjustment, Today); // ボルトを1つ減らした
        Assert.Throws<BusinessRuleException>(() => record2.Cancel(Today).MoveStocks(shipped));
    }
}
