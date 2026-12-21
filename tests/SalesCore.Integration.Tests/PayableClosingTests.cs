using System.Net;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using SalesCore.Application;
using SalesCore.Domain;
using SalesCore.Infrastructure.Persistence.Migrations;

namespace SalesCore.Integration.Tests;

/// <summary>
/// 買掛金の残高と月次締め(Day74 の完了条件: 仕入先ごとの買掛金の残高が出て、履歴からの再計算と一致する)。
/// 規則の定義元は業務ルール集「5. 購買」の「買掛金と月次締め」(2026-12-18 本人の決定: 売掛金と同じ月次締めで一緒に確定する、
/// 仕入は仕入日の月に税抜で・消費税は照合済の請求書の締め日の月に・支払は支払日の月に入れる、その月の締め日の請求書を照合していない
/// 仕入先があれば締めない(未照合の合計が0円以下なら止めない)、締めた月の日付の検収・支払・仕入先の請求書の登録と照合し直しを止める)。
/// 手計算の数(PaymentApiTests と同じ): 6/28 にボルト10(800円)・お茶1(33円)、6/29 にお茶1(累計 66.66 → 67 で 34円)。
/// 6/30 締め 952円 = 800 + 80 + 67 + 5。6/29 の仕入を 7/1 に取り消すと赤伝 −34円、7/31 締めは 8% −34 円・−3 円の −37円。
/// </summary>
public sealed class PayableClosingTests(DatabaseFixture fixture) : ApiTest(fixture)
{
    private static DateOnly D(int month, int day) => new(2030, month, day);

    private HttpClient Accounting()
    {
        User = TestUser.With(Roles.Accounting);
        return Api();
    }

    private HttpClient Purchasing()
    {
        User = TestUser.With(Roles.Purchasing);
        return Api();
    }

    private static (string Code, string Name, decimal Opening, decimal Purchases, decimal Tax, decimal Paid, decimal Closing) Row(PayableBalanceView b) =>
        (b.SupplierCode, b.SupplierName, b.Opening, b.Purchases, b.Tax, b.Paid, b.Closing);

    private static (int Year, int Month, decimal Opening, decimal Purchases, decimal Tax, decimal Paid, decimal Closing) Row(MonthlyPayableView b) =>
        (b.Year, b.Month, b.Opening, b.Purchases, b.Tax, b.Paid, b.Closing);

    // 仕入先 S001(月末締め翌月末払い)と S002、6/1 の発注(ボルト10 を 80円、お茶5 を 33.33円)。今日は日本時間の 7/1 0:30
    private async Task<PurchaseOrderView> OrderAsync()
    {
        Now = new DateTimeOffset(2030, 7, 1, 0, 30, 0, TimeSpan.FromHours(9));
        var scenario = new TestScenario(Db);
        await scenario.SeedMastersAsync(withStock: false);
        Db.Add(new Supplier("S001", "部品メーカー", 31));
        Db.Add(new Supplier("S002", "別の仕入先", 31));
        await scenario.EndRequestAsync();
        return await Send<PurchaseOrderView>(Purchasing(), "/purchase-orders",
            new CreatePurchaseOrder("S001", "W01", D(6, 1), [new("P001", 10m, 80m), new("P002", 5m, 33.33m)]), HttpStatusCode.Created);
    }

    private async Task<GoodsReceiptView> ReceiveAsync(PurchaseOrderView order, DateOnly on, params ReceiveGoodsLine[] lines) =>
        await Send<GoodsReceiptView>(Purchasing(), $"/purchase-orders/{order.Id}/receipts", new ReceiveGoods(on, lines), HttpStatusCode.Created);

    private async Task<PurchaseRecordView> PurchaseAsync(PurchaseOrderView order, DateOnly on, params ReceiveGoodsLine[] lines)
    {
        var receipt = await ReceiveAsync(order, on, lines);
        var inspected = await Send<GoodsReceiptView>(Purchasing(), $"/goods-receipts/{receipt.Id}/inspect",
            new InspectGoods(on, receipt.Lines.Select(l => new InspectGoodsLine(l.Id, l.Quantity)).ToList()));
        return await Get<PurchaseRecordView>(Api(), $"/purchase-records/{inspected.PurchaseRecordId}");
    }

    // 6/28 にボルト10・お茶1、6/29 にお茶1(B)
    private async Task<PurchaseRecordView> JunePurchasesAsync(PurchaseOrderView order)
    {
        await PurchaseAsync(order, D(6, 28), new(order.Lines[0].Id, 10m), new(order.Lines[1].Id, 1m));
        return await PurchaseAsync(order, D(6, 29), new ReceiveGoodsLine(order.Lines[1].Id, 1m));
    }

    private Task<SupplierInvoiceView> InvoiceAsync(string supplier, string number, DateOnly closingDate, params SupplierInvoiceTaxLineInput[] lines) =>
        Send<SupplierInvoiceView>(Accounting(), "/supplier-invoices", new RegisterSupplierInvoice(supplier, number, closingDate, lines), HttpStatusCode.Created);

    private Task<SupplierInvoiceView> JuneInvoiceAsync(decimal tax8 = 5m) => InvoiceAsync("S001", $"INV-0630-{tax8}", D(6, 30), new(10m, 800m, 80m), new(8m, 67m, tax8));

    private Task<PaymentView> PayAsync(DateOnly paidOn, decimal amount) =>
        Send<PaymentView>(Accounting(), "/payments", new RegisterPayment("S001", paidOn, amount), HttpStatusCode.Created);

    private Task<MonthlyClosingView> CloseAsync(int month) =>
        Send<MonthlyClosingView>(Accounting(), "/monthly-closings", new CloseMonth(2030, month), HttpStatusCode.Created);

    // 完了条件。6月〜8月を締め、手で計算した残高になり、履歴(仕入・照合済の請求書の税・支払)から計算し直した値と一致する:
    //   6月: 0 ＋ 仕入 867(833 + 34) ＋ 税85(80 + 5) − 0 ＝ 952(6/30 締めの請求額と同じ)
    //   7月: 952 ＋ 赤伝 −34(7/1) ＋ 税 −3(7/31 締め) − 7/31 の500 ＝ 415
    //   8月: 415 − 8/10 の415 ＝ 0(払い終わる)
    [Fact]
    public async Task 六月から八月の買掛金の残高が手で計算した値になり_履歴から再計算した値と一致する()
    {
        var order = await OrderAsync();
        var b = await JunePurchasesAsync(order);
        await JuneInvoiceAsync();
        var june = await CloseAsync(6);

        await Send<PurchaseRecordView>(Purchasing(), $"/purchase-records/{b.Id}/cancel", expected: HttpStatusCode.Created);
        Now = new DateTimeOffset(2030, 8, 10, 9, 0, 0, TimeSpan.FromHours(9));
        await InvoiceAsync("S001", "INV-0731", D(7, 31), new SupplierInvoiceTaxLineInput(8m, -34m, -3m));
        await PayAsync(D(7, 31), 500m);
        var july = await CloseAsync(7);

        await PayAsync(D(8, 10), 415m);
        Now = new DateTimeOffset(2030, 9, 1, 0, 30, 0, TimeSpan.FromHours(9));
        var august = await CloseAsync(8);

        Assert.Equal(("S001", "部品メーカー", 0m, 867m, 85m, 0m, 952m), Row(Assert.Single(june.Payables)));
        Assert.Equal(("S001", "部品メーカー", 952m, -34m, -3m, 500m, 415m), Row(Assert.Single(july.Payables)));
        Assert.Equal(("S001", "部品メーカー", 415m, 0m, 0m, 415m, 0m), Row(Assert.Single(august.Payables)));
        Assert.Empty(june.Balances); // 売上・入金が無ければ売掛金の行は無い(仕入だけでも締められる)

        // 一覧・月の詳細・仕入先の推移(参照は全員。営業でも見られる)
        User = TestUser.With(Roles.Sales);
        var api = Api();
        Assert.Equal([new MonthlyClosingSummary(2030, 8, 0m, 0m), new MonthlyClosingSummary(2030, 7, 0m, 415m), new MonthlyClosingSummary(2030, 6, 0m, 952m)],
            await Get<List<MonthlyClosingSummary>>(api, "/monthly-closings"));
        Assert.Equal([("S001", "部品メーカー", 952m, -34m, -3m, 500m, 415m)], (await Get<MonthlyClosingView>(api, "/monthly-closings/2030/7")).Payables.Select(Row));
        var history = await Get<PayableHistoryView>(api, "/payable-balances/S001");
        Assert.Equal(("S001", "部品メーカー"), (history.SupplierCode, history.SupplierName));
        Assert.Equal([(2030, 6, 0m, 867m, 85m, 0m, 952m), (2030, 7, 952m, -34m, -3m, 500m, 415m), (2030, 8, 415m, 0m, 0m, 415m, 0m)], history.Months.Select(Row));

        // 履歴から再計算: すべての仕入(税抜) ＋ 照合済の請求書の税 − すべての支払 ＝ 最後の月の期末
        var purchases = (await Db.PurchaseRecords.AsNoTracking().Include(r => r.Lines).ToListAsync()).Aggregate(Money.Zero, (t, r) => t + r.Amount);
        var tax = (await Db.SupplierInvoices.AsNoTracking().Include(i => i.TaxLines).Where(i => i.Status == SupplierInvoiceStatus.Matched).ToListAsync())
            .SelectMany(i => i.TaxLines).Aggregate(Money.Zero, (t, l) => t + l.TaxAmount);
        var paid = (await Db.Payments.AsNoTracking().ToListAsync()).Aggregate(Money.Zero, (t, p) => t + p.Amount);
        Assert.Equal((833m, 82m, 915m), (purchases.Yen, tax.Yen, paid.Yen));
        Assert.Equal((purchases + tax - paid).Yen, august.Payables[0].Closing);
    }

    // その月の締め日(6/30)の請求書を照合していない仕入先があれば締めない。不一致の請求書は照合済でないので止める(2026-12-18 本人の決定)
    [Fact]
    public async Task その月の締め日の請求書を照合していない仕入先があれば締めない()
    {
        var order = await OrderAsync();
        await JunePurchasesAsync(order);

        var none = await AssertProblem(Accounting(), "/monthly-closings", HttpStatusCode.Conflict, new CloseMonth(2030, 6));
        await JuneInvoiceAsync(tax8: 6m); // 仕入ごとに丸めた 6円の請求書は不一致
        var mismatched = await AssertProblem(Accounting(), "/monthly-closings", HttpStatusCode.Conflict, new CloseMonth(2030, 6));

        Assert.Contains("S001(2030-06-30 締め)", none.Detail);
        Assert.Contains("S001(2030-06-30 締め)", mismatched.Detail);
        Assert.Empty(await Db.MonthlyClosings.AsNoTracking().ToListAsync());
    }

    // 締め日以後の照合済の請求書があれば止めない(仕入先が6月の請求書を送らず、7/31 締めに6月の仕入も入った)。税は 7/31 締めの7月に入る
    [Fact]
    public async Task 締め日以後の請求書で照合していれば締め_税はその請求書の締め日の月に入る()
    {
        var order = await OrderAsync();
        await JunePurchasesAsync(order);
        Now = new DateTimeOffset(2030, 8, 10, 9, 0, 0, TimeSpan.FromHours(9));
        await InvoiceAsync("S001", "INV-0731", D(7, 31), new(10m, 800m, 80m), new(8m, 67m, 5m));

        var june = await CloseAsync(6);
        var july = await CloseAsync(7);

        Assert.Equal(("S001", "部品メーカー", 0m, 867m, 0m, 0m, 867m), Row(Assert.Single(june.Payables)));
        Assert.Equal(("S001", "部品メーカー", 867m, 0m, 85m, 0m, 952m), Row(Assert.Single(july.Payables)));
    }

    // 未照合の仕入の合計が0円以下(赤伝だけ)なら、照合待ちとして止めない(2026-12-18 本人の決定。売掛金と同じ)。
    // 7/1 の赤伝は元の仕入日(6/29)で照合に数えるが、残高には赤伝の日付(7月)で入る
    [Fact]
    public async Task 未照合の仕入が赤伝だけなら締めを止めない()
    {
        var order = await OrderAsync();
        var b = await JunePurchasesAsync(order);
        await JuneInvoiceAsync();
        await Send<PurchaseRecordView>(Purchasing(), $"/purchase-records/{b.Id}/cancel", expected: HttpStatusCode.Created);
        Now = new DateTimeOffset(2030, 8, 10, 9, 0, 0, TimeSpan.FromHours(9));

        await CloseAsync(6);
        var july = await CloseAsync(7);

        Assert.Equal(("S001", "部品メーカー", 952m, -34m, 0m, 0m, 918m), Row(Assert.Single(july.Payables)));
    }

    // 20日締めの仕入先(S003)の 6/25 の仕入は、6/20 締めの後なので6月は止めず、7/20 締めを照合するまで7月を止める。
    // 7月の締めは6月の未照合の仕入も読む。推移は仕入先ごと(S001 には行が無い)
    [Fact]
    public async Task 二十日締めの仕入先の締め日の後の仕入は_次の月の締め日の請求書を照合するまで止める()
    {
        await OrderAsync();
        Db.Add(new Supplier("S003", "二十日締めの仕入先", 20));
        await new TestScenario(Db).EndRequestAsync();
        var order = await Send<PurchaseOrderView>(Purchasing(), "/purchase-orders",
            new CreatePurchaseOrder("S003", "W01", D(6, 1), [new("P001", 10m, 80m)]), HttpStatusCode.Created);
        await PurchaseAsync(order, D(6, 25), new ReceiveGoodsLine(order.Lines[0].Id, 10m));
        var june = await CloseAsync(6);
        Now = new DateTimeOffset(2030, 8, 1, 0, 30, 0, TimeSpan.FromHours(9));

        var blocked = await AssertProblem(Accounting(), "/monthly-closings", HttpStatusCode.Conflict, new CloseMonth(2030, 7));
        await InvoiceAsync("S003", "C-0720", D(7, 20), new SupplierInvoiceTaxLineInput(10m, 800m, 80m));
        var july = await CloseAsync(7);

        Assert.Equal(("S003", "二十日締めの仕入先", 0m, 800m, 0m, 0m, 800m), Row(Assert.Single(june.Payables)));
        Assert.Contains("S003(2030-07-20 締め)", blocked.Detail);
        Assert.Equal(("S003", "二十日締めの仕入先", 800m, 0m, 80m, 0m, 880m), Row(Assert.Single(july.Payables)));
        Assert.Empty((await Get<PayableHistoryView>(Api(), "/payable-balances/S001")).Months);
        Assert.Equal(2, (await Get<PayableHistoryView>(Api(), "/payable-balances/S003")).Months.Count);
    }

    // 締めた月の末日以前の日付の検収・支払・仕入先の請求書の登録と照合し直しを止める(2026-12-18 本人の決定)。
    // 入荷は数量だけで金額が無いので止めない。翌月1日の検収は通す
    [Fact]
    public async Task 締めた月の日付の検収と支払と請求書の登録と照合し直しを止め_入荷は止めない()
    {
        var order = await OrderAsync();
        await JunePurchasesAsync(order);
        await JuneInvoiceAsync();
        var s002 = await InvoiceAsync("S002", "B-0630", D(6, 30), new SupplierInvoiceTaxLineInput(10m, 100m, 10m)); // 仕入が無いので不一致
        var pending = await ReceiveAsync(order, D(6, 30), new ReceiveGoodsLine(order.Lines[1].Id, 1m));
        await CloseAsync(6);

        var inspect = await AssertProblem(Purchasing(), $"/goods-receipts/{pending.Id}/inspect", HttpStatusCode.Conflict,
            new InspectGoods(D(6, 30), [new InspectGoodsLine(pending.Lines[0].Id, 1m)]));
        var pay = await AssertProblem(Accounting(), "/payments", HttpStatusCode.Conflict, new RegisterPayment("S001", D(6, 30), 100m));
        var register = await AssertProblem(Accounting(), "/supplier-invoices", HttpStatusCode.Conflict,
            new RegisterSupplierInvoice("S002", "B-0630-2", D(6, 30), [new(10m, 100m, 10m)]));
        var rematch = await AssertProblem(Accounting(), $"/supplier-invoices/{s002.Id}/rematch", HttpStatusCode.Conflict);
        var late = await ReceiveAsync(order, D(6, 30), new ReceiveGoodsLine(order.Lines[1].Id, 1m));

        Assert.Contains("検収日 2030-06-30 は、月次締めした2030年6月以前の日付", inspect.Detail);
        Assert.Contains("支払日 2030-06-30 は、月次締めした2030年6月以前の日付", pay.Detail);
        Assert.Contains("締め日 2030-06-30 は、月次締めした2030年6月以前の日付", register.Detail);
        Assert.Contains("締め日 2030-06-30 は、月次締めした2030年6月以前の日付", rematch.Detail);
        Assert.Equal(D(6, 30), late.ReceivedOn);
        var inspected = await Send<GoodsReceiptView>(Purchasing(), $"/goods-receipts/{pending.Id}/inspect",
            new InspectGoods(D(7, 1), [new InspectGoodsLine(pending.Lines[0].Id, 1m)]));
        Assert.Equal(D(7, 1), inspected.InspectedOn);
    }

    // 確かめた後に月次締めが先に済んだ時と、ユースケースを通らない書き込みは、DB のトリガーが止める(売掛金と同じ)
    [Theory]
    [InlineData("仕入")]
    [InlineData("支払")]
    [InlineData("仕入先の請求書")]
    public async Task 締めた月の日付の仕入と支払と仕入先の請求書はDBが止める(string what)
    {
        var order = await OrderAsync();
        await JunePurchasesAsync(order);
        var juneInvoice = await JuneInvoiceAsync();
        var pending = await ReceiveAsync(order, D(6, 30), new ReceiveGoodsLine(order.Lines[1].Id, 1m));
        await CloseAsync(6);
        var today = D(7, 1);
        var supplier = await Db.Suppliers.SingleAsync(s => s.Code == "S001");
        switch (what)
        {
            case "仕入":
                var receipt = await Db.GoodsReceipts.Include(r => r.Lines).ThenInclude(l => l.OrderLine).ThenInclude(l => l.Product)
                    .Include(r => r.PurchaseOrder.Lines).Include(r => r.PurchaseOrder.Supplier).SingleAsync(r => r.Id == pending.Id);
                Db.Add(receipt.Inspect(D(6, 30), [new(receipt.Lines[0], 1m)], new Dictionary<Product, TaxRate> { [receipt.Lines[0].OrderLine.Product] = TaxRate.Of(8m) }, today)!);
                break;
            case "支払":
                var invoice = await Db.SupplierInvoices.Include(i => i.Supplier).SingleAsync(i => i.Id == juneInvoice.Id);
                Db.Add(Payment.Register(supplier, D(6, 30), Money.Of(100m), [invoice], today));
                break;
            default:
                Db.Add(SupplierInvoice.Register(supplier, "INV-0630-X", D(6, 30), [new(TaxRate.Of(10m), Money.Of(100m), Money.Of(10m))], [], today));
                break;
        }

        var error = await Assert.ThrowsAsync<DbUpdateException>(() => Db.SaveChangesAsync());

        Assert.Equal(new OperationError(409, "月次締めした月の日付になった。読み直してからやり直す。"), OperationError.From(error));
    }

    // 照合し直しは請求書の行の UPDATE なので、INSERT のトリガーは見ない。状態が照合済に変わる UPDATE は、締め日が締めた月なら DB が止める
    // (2026-12-21 本人の決定)。S002 の 6/30 締めの請求書は照合する仕入が無く不一致のまま、6月の締めを止めない(S002 に未照合の仕入が無い)。
    // 締めた月の請求書に充てる支払(払った額の UPDATE)は止めない(完了条件のテストの 7/31 の支払)
    [Fact]
    public async Task 締めた月の日付の請求書が照合済に変わるUPDATEはDBが止める()
    {
        var order = await OrderAsync();
        await JunePurchasesAsync(order);
        await JuneInvoiceAsync();
        var other = await InvoiceAsync("S002", "INV-S002-0630", D(6, 30), new SupplierInvoiceTaxLineInput(10m, 100m, 10m));
        Assert.Equal("Unmatched", other.Status);
        await CloseAsync(6);

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            Db.Database.ExecuteSqlAsync($"UPDATE supplier_invoices SET status = 'Matched' WHERE id = {other.Id}"));

        Assert.Equal("ck_closed_month", error.ConstraintName);
        Assert.Contains("supplier_invoices.closing_date 2030-06-30 は、月次締めした 2030-06 以前の日付", error.MessageText);
    }

    // 止めるのは照合済に変わる UPDATE だけ。締めた月の不一致の請求書の取消(状態が取消に変わる UPDATE)は、買掛金に入らないので止めない
    [Fact]
    public async Task 締めた月の日付の不一致の請求書は取り消せる()
    {
        var order = await OrderAsync();
        await JunePurchasesAsync(order);
        await JuneInvoiceAsync();
        var other = await InvoiceAsync("S002", "INV-S002-0630", D(6, 30), new SupplierInvoiceTaxLineInput(10m, 100m, 10m));
        await CloseAsync(6);

        var cancelled = await Send<SupplierInvoiceView>(Accounting(), $"/supplier-invoices/{other.Id}/cancel");

        Assert.Equal("Cancelled", cancelled.Status);
    }

    // マイグレーション AddPayableBalances は、売掛金だけを確定した月次締めの月に仕入・支払・照合済の請求書があれば止める
    // (2026-12-18 本人の決定。その月の買掛金の残高が無いまま、次の月の期首が0になるため)。ここでは締めた後に同じ SQL を流して確かめる
    [Fact]
    public async Task 締めた月に仕入があれば_買掛金を足すマイグレーションの確かめが止める()
    {
        var order = await OrderAsync();
        await JunePurchasesAsync(order);
        await JuneInvoiceAsync();
        await PayAsync(D(6, 30), 100m);
        await CloseAsync(6);

        var error = await Assert.ThrowsAsync<PostgresException>(() => Db.Database.ExecuteSqlRawAsync(AddPayableBalances.RejectPurchasingInClosedMonths));

        Assert.Contains("月次締めした 2030-06 以前の日付の購買の取引がある(仕入 2件、支払 1件、照合済の仕入先の請求書 1件)", error.MessageText);
    }

    // 締めた月より後の仕入だけなら、確かめは通る(6月は入金だけで締め、仕入は7月)
    [Fact]
    public async Task 締めた月の後の仕入だけなら_買掛金を足すマイグレーションの確かめは通る()
    {
        var order = await OrderAsync();
        await Send<ReceiptView>(Accounting(), "/receipts", new RegisterReceipt("C001", D(6, 5), 100m), HttpStatusCode.Created);
        await CloseAsync(6);
        Now = new DateTimeOffset(2030, 7, 10, 9, 0, 0, TimeSpan.FromHours(9));
        await PurchaseAsync(order, D(7, 1), new ReceiveGoodsLine(order.Lines[0].Id, 1m));

        await Db.Database.ExecuteSqlRawAsync(AddPayableBalances.RejectPurchasingInClosedMonths);
    }

    [Fact]
    public async Task 無い仕入先の推移は404()
    {
        await OrderAsync();

        var response = await Api().GetAsync("/payable-balances/NO-SUCH");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // 期末 ＝ 期首 ＋ 仕入 ＋ 消費税 − 支払 は DB の検査制約でも止める。トランザクションが失敗の状態になるので最後に
    [Fact]
    public async Task 期末が期首と仕入と消費税と支払に合わない買掛金の残高はDBが止める()
    {
        await OrderAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() => Db.Database.ExecuteSqlRawAsync("""
            WITH closing AS (INSERT INTO monthly_closings (month, row_version) VALUES ('2030-06-01', 0) RETURNING id)
            INSERT INTO payable_balances (monthly_closing_id, supplier_id, opening, purchases, tax, paid, closing, row_version)
            SELECT closing.id, suppliers.id, 0, 1000, 100, 0, 1000, 0 FROM closing, suppliers WHERE suppliers.code = 'S001'
            """));

        Assert.Equal("ck_payable_balances_closing", error.ConstraintName);
    }
}
