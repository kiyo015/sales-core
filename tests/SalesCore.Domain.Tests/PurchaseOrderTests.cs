namespace SalesCore.Domain.Tests;

/// <summary>
/// 発注の状態遷移と入荷の累計。規則の定義元は業務ルール集「5. 購買」(2026-12-11 本人の決定)。
/// 状態は 発注済 → 一部入荷 → 入荷済 ／ 取消 で、逆戻りしない。承認は無い。取消は入荷が1件も無い時(発注済)だけ。
/// 状態×操作の全組み合わせをここで固定する。入荷の操作(入荷の伝票)は Day70 に作り、ここでは発注の累計だけを確かめる。
/// </summary>
public class PurchaseOrderTests
{
    private static readonly DateOnly Today = new(2026, 12, 11);
    private static readonly Supplier Maker = new("S001", "部品メーカー", 31);
    private static readonly Warehouse Main = new("W01", "本社倉庫");
    private static readonly Product Bolt = new("P001", "ボルト", "箱", new TaxCategory("STD", "標準"), 100m);
    private static readonly Product Nut = new("P002", "ナット", "箱", new TaxCategory("STD", "標準"), 50m);

    private static PurchaseOrderLine Line(decimal quantity = 10m, decimal unitCost = 80m, Product? product = null) =>
        new(product ?? Bolt, quantity, unitCost);

    private static PurchaseOrder Order(params PurchaseOrderLine[] lines) =>
        new(Maker, Main, Today, lines.Length == 0 ? [Line()] : lines, Today);

    // 明細1行(数量10)の発注を、その状態にする
    private static PurchaseOrder In(PurchaseOrderStatus status)
    {
        var order = Order();
        var line = order.Lines[0];
        switch (status)
        {
            case PurchaseOrderStatus.Ordered:
                break;
            case PurchaseOrderStatus.PartiallyReceived:
                order.Receive(Today, [new(line, 4m)], Today);
                break;
            case PurchaseOrderStatus.Received:
                order.Receive(Today, [new(line, 10m)], Today);
                break;
            case PurchaseOrderStatus.Cancelled:
                order.Cancel();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(status));
        }
        Assert.Equal(status, order.Status);
        return order;
    }

    // ── 状態の進み方 ──
    [Fact]
    public void 登録した発注は発注済で始まり_承認は無い()
    {
        var order = Order(Line(10m, 80m), Line(3m, 33.33m, Nut));

        Assert.Equal(PurchaseOrderStatus.Ordered, order.Status);
        Assert.Equal((Maker, Main, Today), (order.Supplier, order.Warehouse, order.OrderedOn));
        Assert.Equal(Money.Of(800m + 100m), order.Amount); // 33.33 × 3 = 99.99 → 100(明細ごとに四捨五入)
    }

    // ── 状態×操作の全組み合わせ(2026-12-11 本人の決定) ──
    // 取消は発注済だけ(入荷が1件も無い時)。入荷は発注済と一部入荷。入荷済と取消は何もできない
    public static TheoryData<PurchaseOrderStatus, string, bool> StatusOperations()
    {
        var allowed = new Dictionary<string, PurchaseOrderStatus[]>
        {
            ["取消"] = [PurchaseOrderStatus.Ordered],
            ["入荷"] = [PurchaseOrderStatus.Ordered, PurchaseOrderStatus.PartiallyReceived],
        };
        var data = new TheoryData<PurchaseOrderStatus, string, bool>();
        foreach (var status in Enum.GetValues<PurchaseOrderStatus>())
        {
            foreach (var (operation, statuses) in allowed)
            {
                data.Add(status, operation, statuses.Contains(status));
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(StatusOperations))]
    public void 状態ごとにできる操作が決まっている(PurchaseOrderStatus status, string operation, bool allowed)
    {
        var order = In(status);
        var line = order.Lines[0];
        var receivedBefore = line.ReceivedQuantity;
        Action act = operation switch
        {
            "取消" => order.Cancel,
            "入荷" => () => order.Receive(Today, [new(line, 1m)], Today),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };

        if (allowed)
        {
            act();
            var expected = operation switch
            {
                "取消" => PurchaseOrderStatus.Cancelled,
                // 1 足しても 10 に届かない(発注済 0 → 1、一部入荷 4 → 5)
                "入荷" => PurchaseOrderStatus.PartiallyReceived,
                _ => status,
            };
            Assert.Equal(expected, order.Status);
        }
        else
        {
            Assert.Throws<BusinessRuleException>(act);
            Assert.Equal(status, order.Status); // 拒んだ時は状態を変えない
            Assert.Equal(receivedBefore, line.ReceivedQuantity); // 入荷の累計も変えない
        }
    }

    // ── 入荷の累計(Day70 の入荷が呼ぶ) ──
    [Fact]
    public void 入荷の累計が発注の数量に届くと入荷済_届かなければ一部入荷()
    {
        var order = Order(Line(10m), Line(5m, product: Nut));
        var (bolt, nut) = (order.Lines[0], order.Lines[1]);

        order.Receive(Today, [new(bolt, 10m)], Today);
        Assert.Equal(PurchaseOrderStatus.PartiallyReceived, order.Status); // ナットがまだ
        order.Receive(Today, [new(nut, 2m)], Today);
        order.Receive(Today, [new(nut, 3m)], Today);

        Assert.Equal(PurchaseOrderStatus.Received, order.Status);
        Assert.Equal((10m, 0m, 5m, 0m), (bolt.ReceivedQuantity, bolt.RemainingQuantity, nut.ReceivedQuantity, nut.RemainingQuantity));
    }

    [Fact]
    public void 入荷の累計は発注の数量を超えられず_1行でも超えればどの行も変えない()
    {
        var order = Order(Line(10m), Line(5m, product: Nut));
        var (bolt, nut) = (order.Lines[0], order.Lines[1]);
        order.Receive(Today, [new(bolt, 7m)], Today);

        var error = Assert.Throws<BusinessRuleException>(() => order.Receive(Today, [new(nut, 5m), new(bolt, 3.001m)], Today));

        Assert.Contains("残り 3", error.Message);
        Assert.Equal((7m, 0m), (bolt.ReceivedQuantity, nut.ReceivedQuantity));
        Assert.Equal(PurchaseOrderStatus.PartiallyReceived, order.Status);
    }

    [Fact]
    public void 入荷の明細は_この発注の明細で_同じ明細を2度入れず_数量は0より大きい()
    {
        var order = Order();
        var line = order.Lines[0];

        Assert.Throws<InvalidInputException>(() => order.Receive(Today, [], Today));
        Assert.Throws<InvalidInputException>(() => order.Receive(Today, [new(Order().Lines[0], 1m)], Today));
        Assert.Throws<InvalidInputException>(() => order.Receive(Today, [new(line, 1m), new(line, 1m)], Today));
        Assert.Throws<InvalidInputException>(() => order.Receive(Today, [new(line, 0m)], Today));
        Assert.Throws<InvalidInputException>(() => order.Receive(Today, [new(line, 0.0001m)], Today));
        Assert.Equal(0m, line.ReceivedQuantity);
    }

    // ── 登録の決まり ──
    // 発注日は日本時間の今日まで(2026-12-11 本人の決定。受注日・入金日と同じ)。今日はよく、明日は拒む
    [Fact]
    public void 発注日は今日まで_明日は拒む()
    {
        Assert.Equal(Today, new PurchaseOrder(Maker, Main, Today, [Line()], Today).OrderedOn);
        var error = Assert.Throws<InvalidInputException>(() => new PurchaseOrder(Maker, Main, Today.AddDays(1), [Line()], Today));
        Assert.Contains("2026-12-12", error.Message);
    }

    [Fact]
    public void 発注には明細が1行以上要る()
    {
        Assert.Throws<InvalidInputException>(() => new PurchaseOrder(Maker, Main, Today, [], Today));
    }

    // 数量と単価の決まりは受注明細と同じ(業務ルール集「1. 金額と数量」)
    [Theory]
    [InlineData(0, 80)]
    [InlineData(-1, 80)]
    [InlineData(1.0001, 80)]
    [InlineData(1, -1)]
    [InlineData(1, 80.001)]
    public void 明細の数量は0より大きく小数3桁まで_単価は0以上で小数2桁まで(decimal quantity, decimal unitCost)
    {
        Assert.Throws<InvalidInputException>(() => Line(quantity, unitCost));
    }

    [Fact]
    public void 単価0の明細は発注できる()
    {
        Assert.Equal(Money.Zero, Order(Line(10m, 0m)).Amount);
    }
}
