namespace SalesCore.Domain.Tests;

/// <summary>
/// 支払(業務ルール集「5. 購買」。2026-12-17 本人の決定)。仕入先の照合済で未払の請求書に、締め日の古い順で自動に充てる(入金と同じ)。
/// 負の請求書(赤伝だけの締め)は締め日に関わらず先に全額差し引く。支払は照合済の未払の合計まで(前払は持たない)。
/// 支払日は今日まで。取消は赤黒(打ち消しの日付は取り消した日)。
/// 手計算の数: 6/30 締め 952円(ボルト 800 + 80、お茶 67 + 5)、7/31 締め 440円(ボルト5 400 + 40)。
/// 6/29 の仕入(お茶 34円)を 7/1 に取り消すと、7/31 締めは赤伝だけで 8% −34 円・−2.72 → −3 円の −37円。
/// </summary>
public class PaymentTests
{
    private static readonly DateOnly Today = new(2030, 8, 10);
    private static readonly DateOnly June30 = new(2030, 6, 30);
    private static readonly DateOnly July31 = new(2030, 7, 31);
    private static readonly Supplier Maker = new("S001", "部品メーカー", 31); // 月末締め翌月末払い
    private static readonly Supplier Other = new("S002", "別の仕入先", 31);
    private static readonly Warehouse Main = new("W01", "本社倉庫");
    private static readonly TaxCategory Standard = new("STD", "標準");
    private static readonly TaxCategory Reduced = new("RED", "軽減");
    private static readonly Product Bolt = new("P001", "ボルト", "箱", Standard, 100m);
    private static readonly Product Tea = new("P002", "お茶", "本", Reduced, 50m);
    private static readonly Dictionary<Product, TaxRate> TaxRates = new() { [Bolt] = TaxRate.Of(10m), [Tea] = TaxRate.Of(8m) };

    private static SupplierInvoiceTaxLine L(decimal rate, decimal taxable, decimal tax) => new(TaxRate.Of(rate), Money.Of(taxable), Money.Of(tax));

    // その日に入荷して全数合格で検収した仕入
    private static PurchaseRecord Purchase(PurchaseOrder order, DateOnly on, params (int Line, decimal Quantity)[] lines)
    {
        var receipt = order.Receive(on, lines.Select(l => new PurchaseLineQuantity(order.Lines[l.Line], l.Quantity)).ToList(), Today);
        return receipt.Inspect(on, receipt.Lines.Select(l => new AcceptedQuantity(l, l.Quantity)), TaxRates, Today)!;
    }

    // 6/30 締め 952円(6/28 ボルト10・お茶1、6/29 お茶1)と、照合した仕入 B(6/29 のお茶)
    private static (SupplierInvoice June, PurchaseRecord B) June(Supplier? supplier = null)
    {
        var s = supplier ?? Maker;
        var order = new PurchaseOrder(s, Main, new(2030, 6, 1), [new PurchaseOrderLine(Bolt, 10m, 80m), new PurchaseOrderLine(Tea, 3m, 33.33m)], Today);
        var a = Purchase(order, new(2030, 6, 28), (0, 10m), (1, 1m));
        var b = Purchase(order, new(2030, 6, 29), (1, 1m));
        var june = SupplierInvoice.Register(s, "A-0630", June30, [L(10m, 800m, 80m), L(8m, 67m, 5m)], [a, b], Today);
        Assert.Equal(SupplierInvoiceStatus.Matched, june.Status);
        return (june, b);
    }

    // 7/31 締め 440円(7/10 ボルト5)
    private static SupplierInvoice July()
    {
        var order = new PurchaseOrder(Maker, Main, new(2030, 7, 1), [new PurchaseOrderLine(Bolt, 5m, 80m)], Today);
        var c = Purchase(order, new(2030, 7, 10), (0, 5m));
        var july = SupplierInvoice.Register(Maker, "A-0731", July31, [L(10m, 400m, 40m)], [c], Today);
        Assert.Equal(SupplierInvoiceStatus.Matched, july.Status);
        return july;
    }

    // 7/31 締めが赤伝(7/1 に取り消した 6/29 のお茶)だけの −37円
    private static (SupplierInvoice June, SupplierInvoice Credit) JuneAndCredit()
    {
        var (june, b) = June();
        var reversal = b.Cancel(new(2030, 7, 1));
        var credit = SupplierInvoice.Register(Maker, "A-0731", July31, [L(8m, -34m, -3m)], [reversal], Today);
        Assert.Equal((SupplierInvoiceStatus.Matched, -37m), (credit.Status, credit.TotalAmount.Yen));
        return (june, credit);
    }

    private static Payment Pay(decimal amount, params SupplierInvoice[] invoices) => Payment.Register(Maker, Today, Money.Of(amount), invoices, Today);

    private static (SupplierInvoice, decimal)[] Allocations(Payment payment) => payment.Allocations.Select(a => (a.SupplierInvoice, a.Amount.Yen)).ToArray();

    // ── 充て方 ──
    // 締め日の古い順に充てる。一部だけ払うと、残りは未払(2026-12-17 本人の決定。入金と同じ)
    [Fact]
    public void 照合済の請求書に締め日の古い順で充て_一部だけ払うと残りは未払()
    {
        var (june, _) = June();
        var july = July();

        var payment = Pay(1000m, july, june); // 渡す順は問わない

        Assert.Equal([(june, 952m), (july, 48m)], Allocations(payment));
        Assert.Equal((0m, 392m), (june.Unpaid.Yen, july.Unpaid.Yen));
        Assert.Equal((952m, 48m), (june.PaidAmount.Yen, july.PaidAmount.Yen));
        Assert.Equal(("S001", Today, 1000m, false), (payment.Supplier.Code, payment.PaidOn, payment.Amount.Yen, payment.IsCancelled));

        var second = Pay(392m, june, july); // 払い終えた請求書は飛ばす

        Assert.Equal([(july, 392m)], Allocations(second));
        Assert.Equal(0m, july.Unpaid.Yen);
    }

    // 負の請求書は、締め日に関わらず先に全額差し引く(2026-12-17 本人の決定)。952 − 37 = 915円で両方が払い終わる
    [Fact]
    public void 負の請求書は締め日に関わらず先に全額差し引く()
    {
        var (june, credit) = JuneAndCredit();

        var payment = Pay(915m, june, credit);

        Assert.Equal([(credit, -37m), (june, 952m)], Allocations(payment));
        Assert.Equal((0m, 0m), (june.Unpaid.Yen, credit.Unpaid.Yen));
    }

    // 一部だけ払っても、負の請求書は全額を先に差し引く(500 + 37 = 537円を 6/30 締めに充てる)
    [Fact]
    public void 一部だけ払っても負の請求書は全額を先に差し引く()
    {
        var (june, credit) = JuneAndCredit();

        var payment = Pay(500m, june, credit);

        Assert.Equal([(credit, -37m), (june, 537m)], Allocations(payment));
        Assert.Equal((415m, 0m), (june.Unpaid.Yen, credit.Unpaid.Yen));
    }

    // ── 上限 ──
    // 支払は照合済で未払の額の合計まで。前払は持たない(2026-12-17 本人の決定)
    [Fact]
    public void 照合済で未払の合計を超える支払は拒み_どの請求書も変えない()
    {
        var (june, credit) = JuneAndCredit();

        var error = Assert.Throws<BusinessRuleException>(() => Pay(916m, june, credit));

        Assert.Contains("915", error.Message);
        Assert.Equal((952m, -37m), (june.Unpaid.Yen, credit.Unpaid.Yen));
    }

    // 負の請求書しか無い(未払の合計が0以下)なら、1円も払えない。清算の仕組みは作らず、次の請求書まで残す
    // (2026-12-17 本人の決定。PR #47 の AIレビュー。次の請求書が照合されると、負の請求書を先に差し引く)
    [Fact]
    public void 未払の合計が0以下なら払えない()
    {
        var (june, credit) = JuneAndCredit();
        Pay(915m, june, credit);
        var (_, credit2) = JuneAndCredit();

        Assert.Throws<BusinessRuleException>(() => Pay(1m, june));
        Assert.Throws<BusinessRuleException>(() => Pay(1m, credit2));
        Assert.Throws<BusinessRuleException>(() => Pay(1m));
    }

    // ── 照合済でない請求書 ──
    // 未払の請求書を集める条件(ユースケースの検索)を誤っても、不一致・取消の請求書には充てない
    [Fact]
    public void 照合済でない請求書には充てない()
    {
        var order = new PurchaseOrder(Maker, Main, new(2030, 6, 1), [new PurchaseOrderLine(Bolt, 10m, 80m)], Today);
        var a = Purchase(order, new(2030, 6, 28), (0, 10m));
        var unmatched = SupplierInvoice.Register(Maker, "A-0630", June30, [L(10m, 800m, 81m)], [a], Today);
        Assert.Equal(SupplierInvoiceStatus.Unmatched, unmatched.Status);
        var cancelled = SupplierInvoice.Register(Maker, "A-0531", new(2030, 5, 31), [L(10m, 800m, 80m)], [], Today);
        cancelled.Cancel();
        var july = July();

        Assert.Throws<BusinessRuleException>(() => Pay(1m, july, unmatched));
        Assert.Throws<BusinessRuleException>(() => Pay(1m, july, cancelled));
        Assert.Equal(440m, july.Unpaid.Yen);
    }

    // 同じ請求書が2度渡されたら、二重に充てずに止める(ユースケースの検索を誤った時の守り。PR #47 の AIレビューの Minor 1)
    [Fact]
    public void 同じ請求書が2度渡されたら充てない()
    {
        var (june, _) = June();

        Assert.Throws<BusinessRuleException>(() => Pay(1000m, june, june));
        Assert.Equal(952m, june.Unpaid.Yen);
    }

    [Fact]
    public void ほかの仕入先の請求書には充てない()
    {
        var (others, _) = June(Other);
        var july = July();

        Assert.Throws<BusinessRuleException>(() => Pay(1m, july, others));
    }

    // ── 入力 ──
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1_000_000_000_000_000)] // 16桁(列は numeric(15,0))
    public void 支払額は1円以上で15桁まで(decimal amount)
    {
        var (june, _) = June();

        Assert.Throws<InvalidInputException>(() => Pay(amount, june));
    }

    // 支払日は入力し今日まで(過去は可。2026-12-17 本人の決定。入金と同じ)
    [Fact]
    public void 支払日は今日まで()
    {
        var (june, _) = June();

        var error = Assert.Throws<InvalidInputException>(() => Payment.Register(Maker, Today.AddDays(1), Money.Of(1m), [june], Today));
        Assert.Contains("2030-08-11", error.Message);
        Assert.Equal(952m, june.Unpaid.Yen);

        Assert.Equal(new DateOnly(2030, 7, 1), Payment.Register(Maker, new(2030, 7, 1), Money.Of(1m), [june], Today).PaidOn);
    }

    // ── 取消 ──
    // 取消は赤黒。打ち消しの支払(取り消した日・負の額)と割当を立て、請求書は元の未払に戻る。取り消せるのは1回だけ
    [Fact]
    public void 取り消すと打ち消しの支払を立て_請求書は未払に戻る()
    {
        var (june, credit) = JuneAndCredit();
        var payment = Pay(500m, june, credit);
        var cancelledOn = new DateOnly(2030, 8, 20);

        var reversal = payment.Cancel(cancelledOn);

        Assert.Equal((cancelledOn, -500m, payment), (reversal.PaidOn, reversal.Amount.Yen, reversal.Reverses));
        Assert.Equal([(credit, 37m), (june, -537m)], Allocations(reversal));
        Assert.Equal((952m, -37m), (june.Unpaid.Yen, credit.Unpaid.Yen));
        Assert.True(payment.IsCancelled);
        Assert.Throws<BusinessRuleException>(() => payment.Cancel(cancelledOn));
        Assert.Throws<BusinessRuleException>(() => reversal.Cancel(cancelledOn));
    }

    // ── 支払期限 ──
    // 請求書を登録した時に、仕入先の支払条件と締め日から決める(2026-12-17 本人の決定。販売の請求書と同じ)
    [Fact]
    public void 支払期限は請求書の登録の時に仕入先の支払条件から決める()
    {
        var (june, _) = June();
        var twentieth = new Supplier("S020", "20日締め翌月10日払い", 20, 1, 10);
        var invoice = SupplierInvoice.Register(twentieth, "B-0620", new(2030, 6, 20), [L(10m, 0m, 0m)], [], Today);

        Assert.Equal((new DateOnly(2030, 7, 31), new DateOnly(2030, 7, 10)), (june.DueDate, invoice.DueDate));
        Assert.Equal((952m, 0m), (june.Unpaid.Yen, june.PaidAmount.Yen));
    }
}
