namespace SalesCore.Domain.Tests;

/// <summary>
/// 仕入先の請求書の照合(業務ルール集「5. 購買」。2026-12-16 本人の決定)。
/// 締め日以前の未照合の仕入を全部入れ、税率ごとの税抜額と消費税(請求書ごと・税率ごとに1回丸める)が1円も違わなければ照合済。
/// 違えば不一致で税率ごとの差額を理由に出し、仕入は押さえない。不一致は照合し直すか取り消す。赤伝は元の仕入日で数える。
/// 手計算の数: お茶 33.33円を1個ずつ2回検収すると 33円・34円(累計差分)で税抜 67円。8% の消費税は請求書で 5.36 → 5円、
/// 仕入ごとに丸めると 2.64 → 3円と 2.72 → 3円で 6円になる(丸め方で額が変わる数。Day70 の反省)。
/// </summary>
public class SupplierInvoiceTests
{
    private static readonly DateOnly Today = new(2030, 7, 1);
    private static readonly DateOnly June30 = new(2030, 6, 30);
    private static readonly Supplier Maker = new("S001", "部品メーカー", 31);
    private static readonly Supplier Other = new("S002", "別の仕入先", 31);
    private static readonly Warehouse Main = new("W01", "本社倉庫");
    private static readonly TaxCategory Standard = new("STD", "標準");
    private static readonly TaxCategory Reduced = new("RED", "軽減");
    private static readonly Product Bolt = new("P001", "ボルト", "箱", Standard, 100m);
    private static readonly Product Tea = new("P002", "お茶", "本", Reduced, 50m);
    private static readonly Dictionary<Product, TaxRate> TaxRates = new() { [Bolt] = TaxRate.Of(10m), [Tea] = TaxRate.Of(8m) };

    // ボルト10(単価80・10%)とお茶3(単価33.33・8%)の発注(6/1)
    private static PurchaseOrder Order(Supplier? supplier = null) =>
        new(supplier ?? Maker, Main, new DateOnly(2030, 6, 1), [new PurchaseOrderLine(Bolt, 10m, 80m), new PurchaseOrderLine(Tea, 3m, 33.33m)], Today);

    // その日に入荷して全数合格で検収した仕入
    private static PurchaseRecord Purchase(PurchaseOrder order, DateOnly on, decimal bolt, decimal tea)
    {
        var lines = new List<PurchaseLineQuantity>();
        if (bolt > 0m) lines.Add(new(order.Lines[0], bolt));
        if (tea > 0m) lines.Add(new(order.Lines[1], tea));
        var receipt = order.Receive(on, lines, Today);
        return receipt.Inspect(on, receipt.Lines.Select(l => new AcceptedQuantity(l, l.Quantity)), TaxRates, Today)!;
    }

    private static SupplierInvoiceTaxLine L(decimal rate, decimal taxable, decimal tax) => new(TaxRate.Of(rate), Money.Of(taxable), Money.Of(tax));

    // 6/28 にボルト10・お茶1(800 + 33)、6/29 にお茶1(累計差分で 34)
    private static (PurchaseRecord A, PurchaseRecord B) TwoPurchases(PurchaseOrder order) =>
        (Purchase(order, new(2030, 6, 28), 10m, 1m), Purchase(order, new(2030, 6, 29), 0m, 1m));

    private static SupplierInvoice Register(IReadOnlyList<SupplierInvoiceTaxLine> lines, params PurchaseRecord[] records) =>
        SupplierInvoice.Register(Maker, "A-001", June30, lines, records, Today);

    // ── 照合 ──
    [Fact]
    public void 税率ごとの額が1円も違わなければ照合済で_仕入に請求書が付き_消費税は請求書ごと税率ごとに1回丸める()
    {
        var (a, b) = TwoPurchases(Order());
        Assert.Equal((833m, 34m), (a.Amount.Yen, b.Amount.Yen));

        var invoice = Register([L(10m, 800m, 80m), L(8m, 67m, 5m)], a, b);

        Assert.Equal((SupplierInvoiceStatus.Matched, 952m), (invoice.Status, invoice.TotalAmount.Yen));
        Assert.Equal([a, b], invoice.PurchaseRecords);
        Assert.Same(invoice, a.SupplierInvoice);
        Assert.Same(invoice, b.SupplierInvoice);
        Assert.Empty(invoice.Compare([a, b]));
        Assert.Null(SupplierInvoice.Reason(June30, invoice.Compare([a, b]), hasPurchases: true));
        Assert.Equal(("S001", "A-001", June30), (invoice.Supplier.Code, invoice.SupplierInvoiceNumber, invoice.ClosingDate));
    }

    // 仕入ごとに消費税を丸めた請求書(3 + 3 = 6円)は1円違う。仕入は押さえない(ほかの請求書で照合できる)
    [Fact]
    public void 消費税が1円違えば不一致で_税率ごとの差額を理由に出し_仕入は押さえない()
    {
        var (a, b) = TwoPurchases(Order());

        var invoice = Register([L(10m, 800m, 80m), L(8m, 67m, 6m)], a, b);

        Assert.Equal((SupplierInvoiceStatus.Unmatched, 953m), (invoice.Status, invoice.TotalAmount.Yen));
        Assert.Empty(invoice.PurchaseRecords);
        Assert.Null(a.SupplierInvoice);
        Assert.Null(b.SupplierInvoice);
        var difference = Assert.Single(invoice.Compare([a, b]));
        Assert.Equal(new SupplierInvoiceDifference(TaxRate.Of(8m), Money.Of(67m), Money.Of(67m), Money.Of(6m), Money.Of(5m)), difference);
        var reason = SupplierInvoice.Reason(June30, invoice.Compare([a, b]), hasPurchases: true);
        Assert.Equal("2030-06-30 締めの仕入と合わない: 8% の消費税は請求書 6 円・仕入 5 円(差 1 円)。", reason);
    }

    // どちらかにしか無い税率は 0 円として比べる。税抜額の差も消費税の差も出す
    [Fact]
    public void 片方にしか無い税率は0円として比べ_税抜額と消費税の差を両方出す()
    {
        var (a, b) = TwoPurchases(Order());

        var invoice = Register([L(10m, 1000m, 100m)], a, b);

        Assert.Equal(SupplierInvoiceStatus.Unmatched, invoice.Status);
        Assert.Equal(
            [
                new SupplierInvoiceDifference(TaxRate.Of(10m), Money.Of(1000m), Money.Of(800m), Money.Of(100m), Money.Of(80m)),
                new SupplierInvoiceDifference(TaxRate.Of(8m), Money.Zero, Money.Of(67m), Money.Zero, Money.Of(5m)),
            ],
            invoice.Compare([a, b]));
        Assert.Equal("2030-06-30 締めの仕入と合わない: 10% の税抜額は請求書 1,000 円・仕入 800 円(差 200 円)、10% の消費税は請求書 100 円・仕入 80 円(差 20 円)、"
            + "8% の税抜額は請求書 0 円・仕入 67 円(差 -67 円)、8% の消費税は請求書 0 円・仕入 5 円(差 -5 円)。",
            SupplierInvoice.Reason(June30, invoice.Compare([a, b]), hasPurchases: true));
    }

    [Fact]
    public void 照合する仕入が無ければ不一致()
    {
        var invoice = Register([L(10m, 800m, 80m)]);

        Assert.Equal(SupplierInvoiceStatus.Unmatched, invoice.Status);
        Assert.Equal("2030-06-30 締めまでに照合する仕入が無い。10% の税抜額は請求書 800 円・仕入 0 円(差 800 円)、10% の消費税は請求書 80 円・仕入 0 円(差 80 円)。",
            SupplierInvoice.Reason(June30, invoice.Compare([]), hasPurchases: false));
    }

    // 額が0の請求書でも、照合する仕入が無ければ差額は無いが不一致(2026-12-16 の対照実験で、上のテストでは差額で不一致になり見えなかった)
    [Fact]
    public void 額が0の請求書も_照合する仕入が無ければ不一致()
    {
        var invoice = Register([L(10m, 0m, 0m)]);

        Assert.Equal(SupplierInvoiceStatus.Unmatched, invoice.Status);
        Assert.Empty(invoice.Compare([]));
        Assert.Equal("2030-06-30 締めまでに照合する仕入が無い。", SupplierInvoice.Reason(June30, [], hasPurchases: false));
    }

    // ── 締め日と入力 ──
    // 仕入先の締め日に合う日付だけ、日本時間の今日まで(2026-12-16 本人の決定。販売の請求書と同じ)
    [Fact]
    public void 締め日は仕入先の締め日に合う日付で今日まで()
    {
        var twentieth = new Supplier("S020", "20日締め", 20);
        Assert.True(twentieth.IsClosingDate(new DateOnly(2030, 6, 20)));
        Assert.False(twentieth.IsClosingDate(new DateOnly(2030, 6, 30)));
        Assert.True(Maker.IsClosingDate(new DateOnly(2030, 2, 28))); // 月末締めの2月は28日
        Assert.False(Maker.IsClosingDate(new DateOnly(2030, 6, 29)));

        var notClosing = Assert.Throws<InvalidInputException>(() => SupplierInvoice.Register(Maker, "A-001", new(2030, 6, 29), [L(10m, 0m, 0m)], [], Today));
        Assert.Contains("2030-06-29", notClosing.Message);
        var future = Assert.Throws<InvalidInputException>(() => SupplierInvoice.Register(Maker, "A-001", new(2030, 7, 31), [L(10m, 0m, 0m)], [], Today));
        Assert.Contains("2030-07-31", future.Message);
        Assert.Equal(June30, SupplierInvoice.Register(Maker, "A-001", June30, [L(10m, 0m, 0m)], [], June30).ClosingDate); // 当日は締められる
    }

    [Theory]
    [InlineData("", "仕入先の請求書番号を入れる")]
    [InlineData("   ", "仕入先の請求書番号を入れる")]
    [InlineData("123456789012345678901234567890123456789012345678901", "50文字まで")]
    public void 仕入先の請求書番号は必須で50文字まで(string number, string reason)
    {
        var error = Assert.Throws<InvalidInputException>(() => SupplierInvoice.Register(Maker, number, June30, [L(10m, 0m, 0m)], [], Today));
        Assert.Contains(reason, error.Message);
    }

    [Fact]
    public void 税率の行は1行以上で_同じ税率は1行だけ()
    {
        var empty = Assert.Throws<InvalidInputException>(() => Register([]));
        Assert.Contains("1行以上", empty.Message);
        var twice = Assert.Throws<InvalidInputException>(() => Register([L(10m, 100m, 10m), L(10m, 200m, 20m)]));
        Assert.Contains("10%", twice.Message);
    }

    // 額の列は numeric(15,0)。各額と請求額(合計)は15桁まで。超えれば入力の誤り(業務ルール集「1.」。PR #46 の AIレビューの Important)
    [Theory]
    // 行の額だけが16桁で、合計は15桁に収まる組(請求額の検査では止まらない。2026-12-16 の対照実験で、合計も16桁の組では行の検査を外しても通った)
    [InlineData(999_999_999_999_999, 0, false)]
    [InlineData(1_000_000_000_000_000, -1, true)]
    [InlineData(-1_000_000_000_000_000, 1, true)]
    [InlineData(-1, 1_000_000_000_000_000, true)]
    public void 税抜額と消費税は15桁まで(long taxable, long tax, bool rejected)
    {
        var register = () => Register([L(10m, taxable, tax)]);

        if (rejected) Assert.Contains("15桁", Assert.Throws<InvalidInputException>(register).Message);
        else Assert.Equal(SupplierInvoiceStatus.Unmatched, register().Status);
    }

    [Fact]
    public void 各行が15桁でも_請求額が15桁を超えれば止める()
    {
        var error = Assert.Throws<InvalidInputException>(() => Register([L(10m, 999_999_999_999_999m, 0m), L(8m, 1m, 0m)]));

        Assert.Contains("請求額", error.Message);
        Assert.Contains("15桁", error.Message);
    }

    // ── 赤伝 ──
    // 赤伝は元の仕入日で数える(2026-12-16 本人の決定)。7/1 に取り消した 6/29 の仕入は、6/30 締めで元と打ち消し合う
    [Fact]
    public void 赤伝は元の仕入日で数え_未照合の元の仕入と同じ請求書で打ち消し合う()
    {
        var (a, b) = TwoPurchases(Order());
        var reversal = b.Cancel(Today);
        Assert.Equal((Today, new DateOnly(2030, 6, 29)), (reversal.RecordedOn, reversal.CountedOn));
        Assert.Equal(new DateOnly(2030, 6, 28), a.CountedOn);

        var invoice = Register([L(10m, 800m, 80m), L(8m, 33m, 3m)], a, b, reversal); // 8%: 33 + 34 − 34 = 33 → 2.64 → 3

        Assert.Equal(SupplierInvoiceStatus.Matched, invoice.Status);
        Assert.Same(invoice, reversal.SupplierInvoice);
    }

    // 元が照合済なら、赤伝は次の締めの請求書に入る(照合済の請求書は変えない。2026-12-16 本人の決定)
    [Fact]
    public void 元が照合済なら赤伝は次の締めの請求書で照合する()
    {
        var (a, b) = TwoPurchases(Order());
        var june = Register([L(10m, 800m, 80m), L(8m, 67m, 5m)], a, b);
        var reversal = b.Cancel(Today);

        var july = SupplierInvoice.Register(Maker, "A-002", new(2030, 7, 31), [L(8m, -34m, -3m)], [reversal], new DateOnly(2030, 8, 1)); // −2.72 → −3

        Assert.Equal((SupplierInvoiceStatus.Matched, SupplierInvoiceStatus.Matched), (june.Status, july.Status));
        Assert.Same(july, reversal.SupplierInvoice);
        Assert.Equal([a, b], june.PurchaseRecords);
    }

    // ── 照合し直しと取消 ──
    // 不一致は、仕入を直した後に照合し直せる(その時の未照合の仕入でもう一度比べる)。照合済は照合し直せず、取り消せない
    [Fact]
    public void 不一致は仕入を直した後に照合し直すと照合済になり_照合済は照合し直しも取消もできない()
    {
        var (a, b) = TwoPurchases(Order());
        var invoice = Register([L(10m, 800m, 80m), L(8m, 33m, 3m)], a, b); // 仕入先はお茶1個分の請求。自社は2個
        Assert.Equal(SupplierInvoiceStatus.Unmatched, invoice.Status);

        invoice.Rematch([a, b]);
        Assert.Equal(SupplierInvoiceStatus.Unmatched, invoice.Status); // 直していなければ不一致のまま
        Assert.Null(a.SupplierInvoice);

        var reversal = b.Cancel(Today);
        invoice.Rematch([a, b, reversal]);

        Assert.Equal(SupplierInvoiceStatus.Matched, invoice.Status);
        Assert.Equal([a, b, reversal], invoice.PurchaseRecords);
        Assert.Throws<BusinessRuleException>(() => invoice.Rematch([]));
        Assert.Throws<BusinessRuleException>(() => invoice.Cancel());
        Assert.Equal(SupplierInvoiceStatus.Matched, invoice.Status);
    }

    // 取消は不一致だけ(訂正の請求書が来たら取り消して登録し直す。2026-12-16 本人の決定)
    [Fact]
    public void 不一致は取り消せ_取り消した請求書は照合し直しも取消もできない()
    {
        var (a, b) = TwoPurchases(Order());
        var invoice = Register([L(10m, 800m, 80m), L(8m, 67m, 6m)], a, b);

        invoice.Cancel();

        Assert.Equal(SupplierInvoiceStatus.Cancelled, invoice.Status);
        Assert.Throws<BusinessRuleException>(() => invoice.Rematch([a, b]));
        Assert.Throws<BusinessRuleException>(() => invoice.Cancel());
        Assert.Null(a.SupplierInvoice);
    }

    // ── 照合する仕入を集める条件(ユースケースの検索)を誤っても、入れない ──
    [Fact]
    public void ほかの仕入先_締め日より後_照合済の仕入は入れず_どの仕入にも請求書を付けない()
    {
        var order = Order();
        var (a, b) = TwoPurchases(order);
        var others = Purchase(Order(Other), new(2030, 6, 28), 1m, 0m);
        var later = Purchase(order, Today, 0m, 1m);
        var matched = Register([L(10m, 800m, 80m), L(8m, 67m, 5m)], a, b);

        var otherSupplier = Assert.Throws<BusinessRuleException>(() => Register([L(10m, 80m, 8m)], others));
        Assert.Contains("S002", otherSupplier.Message);
        var afterClosing = Assert.Throws<BusinessRuleException>(() => Register([L(8m, 33m, 3m)], later));
        Assert.Contains("2030-07-01", afterClosing.Message);
        var twice = Assert.Throws<BusinessRuleException>(() => SupplierInvoice.Register(Maker, "A-002", June30, [L(10m, 800m, 80m), L(8m, 67m, 5m)], [a, b], Today));
        Assert.Contains("照合済", twice.Message);
        Assert.Same(matched, a.SupplierInvoice);
        Assert.Null(others.SupplierInvoice);
        Assert.Null(later.SupplierInvoice);
    }
}
