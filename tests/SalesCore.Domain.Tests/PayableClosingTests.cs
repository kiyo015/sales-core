namespace SalesCore.Domain.Tests;

/// <summary>
/// 月次締めの買掛金(業務ルール集「5. 購買」の「買掛金と月次締め」。2026-12-18 本人の決定)。
/// ユースケースはその月の取引を選んで渡すが、Domain も月で選ぶ(渡し方を誤っても残高を誤らない)。ここでは、ほかの月の取引も渡して確かめる。
/// 手計算の数は PaymentTests と同じ: 6/30 締め 952円(ボルト 800 + 80、お茶 67 + 5)、7/31 締め 440円(ボルト5 400 + 40)。
/// </summary>
public class PayableClosingTests
{
    private static readonly DateOnly Today = new(2030, 8, 10);
    private static readonly DateOnly June30 = new(2030, 6, 30);
    private static readonly Supplier Maker = new("S001", "部品メーカー", 31);
    private static readonly Supplier Other = new("S002", "別の仕入先", 31);
    private static readonly Warehouse Main = new("W01", "本社倉庫");
    private static readonly Product Bolt = new("P001", "ボルト", "箱", new TaxCategory("STD", "標準"), 100m);
    private static readonly Product Tea = new("P002", "お茶", "本", new TaxCategory("RED", "軽減"), 50m);
    private static readonly Dictionary<Product, TaxRate> TaxRates = new() { [Bolt] = TaxRate.Of(10m), [Tea] = TaxRate.Of(8m) };

    private static SupplierInvoiceTaxLine L(decimal rate, decimal taxable, decimal tax) => new(TaxRate.Of(rate), Money.Of(taxable), Money.Of(tax));

    private static PurchaseOrder Order(Supplier supplier) =>
        new(supplier, Main, new(2030, 6, 1), [new PurchaseOrderLine(Bolt, 20m, 80m), new PurchaseOrderLine(Tea, 3m, 33.33m)], Today);

    private static PurchaseRecord Purchase(PurchaseOrder order, DateOnly on, params (int Line, decimal Quantity)[] lines)
    {
        var receipt = order.Receive(on, lines.Select(l => new PurchaseLineQuantity(order.Lines[l.Line], l.Quantity)).ToList(), Today);
        return receipt.Inspect(on, receipt.Lines.Select(l => new AcceptedQuantity(l, l.Quantity)), TaxRates, Today)!;
    }

    private static MonthlyClosing Close(int month, MonthlyClosing? previous, IEnumerable<PurchaseRecord> purchases,
        IEnumerable<SupplierInvoice> invoices, IEnumerable<Payment> payments) =>
        MonthlyClosing.Close(2030, month, Today, previous, new DateOnly(2030, 6, 1), [], [], [], purchases, invoices, payments);

    private static (string Code, decimal Opening, decimal Purchases, decimal Tax, decimal Paid, decimal Closing) Row(PayableBalance b) =>
        (b.Supplier.Code, b.Opening.Yen, b.Purchases.Yen, b.Tax.Yen, b.Paid.Yen, b.Closing.Yen);

    // 6月: 0 ＋ 867 ＋ 税85 − 6/30 の100 ＝ 852。7月: 852 ＋ 400 ＋ 税40 − 7/31 の500 ＝ 792。
    // 7月の締めに6月の仕入・支払と、別の仕入先の不一致の請求書(仕入が無い)も渡す。どれも7月には入らない
    [Fact]
    public void 仕入と支払はその月の日付の分だけ入り_消費税は照合済の請求書だけ入る()
    {
        var order = Order(Maker);
        var a = Purchase(order, new(2030, 6, 28), (0, 10m), (1, 1m));
        var b = Purchase(order, new(2030, 6, 29), (1, 1m));
        var june = SupplierInvoice.Register(Maker, "A-0630", June30, [L(10m, 800m, 80m), L(8m, 67m, 5m)], [a, b], Today);
        var juneCash = Payment.Register(Maker, June30, Money.Of(100m), [june], Today);
        var c = Purchase(order, new(2030, 7, 10), (0, 5m));
        var july = SupplierInvoice.Register(Maker, "A-0731", new(2030, 7, 31), [L(10m, 400m, 40m)], [c], Today);
        var unmatched = SupplierInvoice.Register(Other, "B-0731", new(2030, 7, 31), [L(10m, 100m, 10m)], [], Today);
        var julyCash = Payment.Register(Maker, new(2030, 7, 31), Money.Of(500m), [june, july], Today);
        Assert.Equal(SupplierInvoiceStatus.Unmatched, unmatched.Status);

        var juneClosing = Close(6, null, [a, b], [june], [juneCash]);
        var julyClosing = Close(7, juneClosing, [a, b, c], [june, july, unmatched], [juneCash, julyCash]);

        Assert.Equal([("S001", 0m, 867m, 85m, 100m, 852m)], juneClosing.Payables.Select(Row));
        Assert.Equal([("S001", 852m, 400m, 40m, 500m, 792m)], julyClosing.Payables.Select(Row));
    }

    // 6/10 の仕入を 6/15 に取り消すと、仕入は 800 − 800 ＝ 0。期首も月の額も全部0なので行を作らない(売掛金と同じ)。
    // 未照合の合計も0円なので照合待ちで止めない
    [Fact]
    public void 期首も月の額も全部0の仕入先は行を作らない()
    {
        var purchase = Purchase(Order(Maker), new(2030, 6, 10), (0, 10m));
        var reversal = purchase.Cancel(new(2030, 6, 15));

        var closing = Close(6, null, [purchase, reversal], [], []);

        Assert.Empty(closing.Payables);
    }

    // 6/30 締めで照合した後に、6/29 の仕入を入れた(請求の締めの後・月次締めの前は入れてよい)。次の請求書に入るので止めない
    [Fact]
    public void その月の締め日の照合済の請求書があれば_後から入れた締め日以前の仕入は止めない()
    {
        var order = Order(Maker);
        var a = Purchase(order, new(2030, 6, 28), (0, 10m), (1, 1m));
        var b = Purchase(order, new(2030, 6, 29), (1, 1m));
        var june = SupplierInvoice.Register(Maker, "A-0630", June30, [L(10m, 800m, 80m), L(8m, 67m, 5m)], [a, b], Today);
        var late = Purchase(order, new(2030, 6, 29), (1, 1m));

        var closing = Close(6, null, [a, b, late], [june], []);

        Assert.Equal([("S001", 0m, 900m, 85m, 0m, 985m)], closing.Payables.Select(Row));
    }

    // ほかの仕入先の 6/30 締めの照合済の請求書では、S001 の照合待ちを通さない
    [Fact]
    public void ほかの仕入先の照合済の請求書では_照合していない仕入先を通さない()
    {
        var unmatched = Purchase(Order(Maker), new(2030, 6, 28), (0, 10m));
        var others = Purchase(Order(Other), new(2030, 6, 28), (0, 10m));
        var otherInvoice = SupplierInvoice.Register(Other, "B-0630", June30, [L(10m, 800m, 80m)], [others], Today);

        var error = Assert.Throws<BusinessRuleException>(() => Close(6, null, [unmatched, others], [otherInvoice], []));

        Assert.Contains("仕入先の請求書を照合していない仕入先がある: S001(2030-06-30 締め)。", error.Message);
    }
}
