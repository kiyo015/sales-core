using System.Net;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using SalesCore.Application;
using SalesCore.Domain;

namespace SalesCore.Integration.Tests;

/// <summary>
/// 仕入先の請求書の照合の API(Day72 の完了条件: 一致する請求書だけが照合済みになり、一致しない時は差額が理由として出る)。
/// 規則の定義元は業務ルール集「5. 購買」(2026-12-16 本人の決定: 締め日以前の未照合の仕入を全部入れる、税率ごとの税抜額と消費税が
/// 1円も違わなければ一致、不一致は残して差額を出し照合し直し・取消ができる、照合した後の仕入の取消は止めず赤伝は次の照合へ、
/// 締め日は仕入先の締め日で今日まで・1枚、仕入先の請求書番号は仕入先ごとに一意、赤伝は元の仕入日で数える)。Domain は <c>SupplierInvoiceTests</c>。
/// 今日は日本時間の 2030-07-01 0:30。仕入先 S001 は月末締め。手計算の数:
/// | 仕入 | 仕入日 | ボルト(80円・10%) | お茶(33.33円・8%) |
/// | A | 6/28 | 10 → 800 | 1 → 33 |
/// | B | 6/29 | ― | 1 → 累計 66.66 → 67、67 − 33 = 34 |
/// 6/30 締め: 10% は税抜 800・消費税 80、8% は税抜 67・消費税 5.36 → 5(仕入ごとに丸めると 2.64 → 3 と 2.72 → 3 で 6)。請求額 952
/// </summary>
public sealed class SupplierInvoiceApiTests(DatabaseFixture fixture) : ApiTest(fixture)
{
    private static readonly DateOnly Today = new(2030, 7, 1);
    private static readonly DateOnly June30 = new(2030, 6, 30);

    private static DateOnly D(int month, int day) => new(2030, month, day);

    private async Task<(HttpClient Purchasing, HttpClient Accounting)> SeedAsync()
    {
        Now = new DateTimeOffset(2030, 7, 1, 0, 30, 0, TimeSpan.FromHours(9));
        var scenario = new TestScenario(Db);
        await scenario.SeedMastersAsync(withStock: false);
        Db.Add(new Supplier("S001", "部品メーカー", 31));
        Db.Add(new Supplier("S020", "20日締め", 20));
        await scenario.EndRequestAsync();
        User = TestUser.With(Roles.Purchasing);
        var purchasing = Api();
        User = TestUser.With(Roles.Accounting);
        return (purchasing, Api());
    }

    // 6/28 にボルト10・お茶1、6/29 にお茶1 を入荷して全数合格で検収した仕入 A・B
    private static async Task<(PurchaseRecordView A, PurchaseRecordView B)> PurchaseAsync(HttpClient purchasing)
    {
        var order = await Send<PurchaseOrderView>(purchasing, "/purchase-orders",
            new CreatePurchaseOrder("S001", "W01", D(6, 1), [new("P001", 10m, 80m), new("P002", 3m, 33.33m)]), HttpStatusCode.Created);
        async Task<PurchaseRecordView> Purchase(DateOnly on, params ReceiveGoodsLine[] lines)
        {
            var receipt = await Send<GoodsReceiptView>(purchasing, $"/purchase-orders/{order.Id}/receipts", new ReceiveGoods(on, lines), HttpStatusCode.Created);
            var inspected = await Send<GoodsReceiptView>(purchasing, $"/goods-receipts/{receipt.Id}/inspect",
                new InspectGoods(on, receipt.Lines.Select(l => new InspectGoodsLine(l.Id, l.Quantity)).ToList()));
            return await Get<PurchaseRecordView>(purchasing, $"/purchase-records/{inspected.PurchaseRecordId}");
        }
        var a = await Purchase(D(6, 28), new(order.Lines[0].Id, 10m), new(order.Lines[1].Id, 1m));
        var b = await Purchase(D(6, 29), new ReceiveGoodsLine(order.Lines[1].Id, 1m));
        return (a, b);
    }

    private static SupplierInvoiceTaxLineInput L(decimal rate, decimal taxable, decimal tax) => new(rate, taxable, tax);

    private static RegisterSupplierInvoice Invoice(string number, params SupplierInvoiceTaxLineInput[] lines) => new("S001", number, June30, lines);

    private static Task<SupplierInvoiceView> RegisterAsync(HttpClient api, RegisterSupplierInvoice request) =>
        Send<SupplierInvoiceView>(api, "/supplier-invoices", request, HttpStatusCode.Created);

    private async Task<List<(string Number, long? InvoiceId)>> MatchedAsync() =>
        (await Db.PurchaseRecords.AsNoTracking().OrderBy(r => r.Id).Select(r => new { Number = EF.Property<string>(r, "Number"), r.SupplierInvoiceId }).ToListAsync())
            .Select(r => (r.Number, r.SupplierInvoiceId)).ToList();

    // 完了条件。仕入ごとに消費税を丸めた請求書(8% が 6円)は1円違って不一致で残り、差額が理由に出る。
    // 訂正の請求書が来たら、不一致を取り消して登録し直す(5円)と照合済になり、仕入に請求書が付く
    [Fact]
    public async Task 税率ごとの額が1円も違わない請求書だけが照合済になり_違えば不一致で残って差額が理由に出る()
    {
        var (purchasing, accounting) = await SeedAsync();
        var (a, b) = await PurchaseAsync(purchasing);
        Assert.Equal((833m, 34m), (a.Amount, b.Amount));

        var unmatched = await RegisterAsync(accounting, Invoice("INV-0630", L(10m, 800m, 80m), L(8m, 67m, 6m)));

        Assert.Matches(@"^SI-\d{6}$", unmatched.Number);
        Assert.Equal(("S001", "INV-0630", June30, "Unmatched", 953m),
            (unmatched.SupplierCode, unmatched.SupplierInvoiceNumber, unmatched.ClosingDate, unmatched.Status, unmatched.TotalAmount));
        Assert.Equal([new SupplierInvoiceTaxLineView(10m, 800m, 80m), new SupplierInvoiceTaxLineView(8m, 67m, 6m)], unmatched.TaxLines);
        Assert.Equal([new SupplierInvoiceDifferenceView(8m, 67m, 67m, 6m, 5m)], unmatched.Differences);
        Assert.Equal("2030-06-30 締めの仕入と合わない: 8% の消費税は請求書 6 円・仕入 5 円(差 1 円)。", unmatched.Reason);
        Assert.Equal([a.Number, b.Number], unmatched.PurchaseNumbers); // 今照合したら入る仕入
        Assert.All(await MatchedAsync(), r => Assert.Null(r.InvoiceId)); // 不一致は仕入を押さえない

        var cancelled = await Send<SupplierInvoiceView>(accounting, $"/supplier-invoices/{unmatched.Id}/cancel");
        Assert.Equal(("Cancelled", (string?)null), (cancelled.Status, cancelled.Reason));
        Assert.Empty(cancelled.Differences);
        Assert.Empty(cancelled.PurchaseNumbers);

        var matched = await RegisterAsync(accounting, Invoice("INV-0630-2", L(10m, 800m, 80m), L(8m, 67m, 5m)));

        Assert.Equal(("Matched", 952m, (string?)null), (matched.Status, matched.TotalAmount, matched.Reason));
        Assert.Empty(matched.Differences);
        Assert.Equal([a.Number, b.Number], matched.PurchaseNumbers);
        Assert.Equal([(a.Number, (long?)matched.Id), (b.Number, matched.Id)], await MatchedAsync());
        Assert.Equivalent(matched, await Get<SupplierInvoiceView>(purchasing, $"/supplier-invoices/{matched.Id}"), strict: true); // 参照は全員
        Assert.Equal(
            [("INV-0630-2", "Matched", 952m), ("INV-0630", "Cancelled", 953m)],
            (await Get<List<SupplierInvoiceSummary>>(accounting, "/supplier-invoices")).Select(i => (i.SupplierInvoiceNumber, i.Status, i.TotalAmount)));

        // 同じ仕入先・同じ締め日は取り消したものを除き1枚。仕入先の請求書番号は取り消したものとも重ねない
        var sameClosing = await AssertProblem(accounting, "/supplier-invoices", HttpStatusCode.Conflict, Invoice("INV-0630-3", L(10m, 800m, 80m)));
        Assert.Contains("2030-06-30", sameClosing.Detail);
        var sameNumber = await AssertProblem(accounting, "/supplier-invoices", HttpStatusCode.Conflict,
            new RegisterSupplierInvoice("S001", "INV-0630", D(5, 31), [L(10m, 0m, 0m)]));
        Assert.Contains("INV-0630", sameNumber.Detail);
        Assert.Equal(2, await Db.SupplierInvoices.CountAsync());
    }

    // 自社の仕入が誤っていた時は、購買が仕入を取り消してから経理が照合し直す。赤伝(7/1)は元の仕入日(6/29)で数えるので、6/30 締めに入る
    [Fact]
    public async Task 不一致は仕入を取り消した後に照合し直すと照合済になり_赤伝は元の仕入日で数える()
    {
        var (purchasing, accounting) = await SeedAsync();
        var (a, b) = await PurchaseAsync(purchasing);
        var invoice = await RegisterAsync(accounting, Invoice("INV-0630", L(10m, 800m, 80m), L(8m, 33m, 3m))); // 仕入先はお茶1個分
        Assert.Equal([new SupplierInvoiceDifferenceView(8m, 33m, 67m, 3m, 5m)], invoice.Differences);

        var reversal = await Send<PurchaseRecordView>(purchasing, $"/purchase-records/{b.Id}/cancel", expected: HttpStatusCode.Created);
        Assert.Equal(Today, reversal.RecordedOn);
        var preview = await Get<SupplierInvoiceView>(accounting, $"/supplier-invoices/{invoice.Id}");
        Assert.Equal(("Unmatched", (string?)null), (preview.Status, preview.Reason)); // 照合し直せば一致する
        Assert.Empty(preview.Differences);

        var rematched = await Send<SupplierInvoiceView>(accounting, $"/supplier-invoices/{invoice.Id}/rematch");

        Assert.Equal("Matched", rematched.Status);
        Assert.Equal([a.Number, b.Number, reversal.Number], rematched.PurchaseNumbers);
        Assert.All(await MatchedAsync(), r => Assert.Equal(invoice.Id, r.InvoiceId));
        await AssertProblem(accounting, $"/supplier-invoices/{invoice.Id}/rematch", HttpStatusCode.Conflict);
        await AssertProblem(accounting, $"/supplier-invoices/{invoice.Id}/cancel", HttpStatusCode.Conflict);
    }

    // 照合した後の仕入の取消は止めない。赤伝は未照合なので、次の締めの請求書で照合する(2026-12-16 本人の決定)
    [Fact]
    public async Task 照合済の仕入も取り消せ_赤伝は次の締めの請求書で照合する()
    {
        var (purchasing, accounting) = await SeedAsync();
        var (a, b) = await PurchaseAsync(purchasing);
        var june = await RegisterAsync(accounting, Invoice("INV-0630", L(10m, 800m, 80m), L(8m, 67m, 5m)));

        var reversal = await Send<PurchaseRecordView>(purchasing, $"/purchase-records/{b.Id}/cancel", expected: HttpStatusCode.Created);
        Now = new DateTimeOffset(2030, 8, 1, 9, 0, 0, TimeSpan.FromHours(9));
        var july = await RegisterAsync(Api(), new RegisterSupplierInvoice("S001", "INV-0731", D(7, 31), [L(8m, -34m, -3m)])); // −2.72 → −3

        Assert.Equal(("Matched", -37m), (july.Status, july.TotalAmount));
        Assert.Equal([reversal.Number], july.PurchaseNumbers);
        var juneNow = await Get<SupplierInvoiceView>(accounting, $"/supplier-invoices/{june.Id}");
        Assert.Equal(("Matched", 952m), (juneNow.Status, juneNow.TotalAmount)); // 照合済の請求書は変えない
        Assert.Equal([a.Number, b.Number], juneNow.PurchaseNumbers);
    }

    // ほかの仕入先の仕入は集めない(2026-12-16 の対照実験で、ほかの仕入先の仕入が無いテストでは見えなかった)
    [Fact]
    public async Task ほかの仕入先の仕入は照合に集めず_仕入先の請求書は自分の仕入だけで照合済になる()
    {
        var (purchasing, accounting) = await SeedAsync();
        Db.Add(new Supplier("S002", "別の仕入先", 31));
        await new TestScenario(Db).EndRequestAsync();
        var other = await Send<PurchaseOrderView>(purchasing, "/purchase-orders",
            new CreatePurchaseOrder("S002", "W01", D(6, 1), [new("P001", 1m, 80m)]), HttpStatusCode.Created);
        var otherReceipt = await Send<GoodsReceiptView>(purchasing, $"/purchase-orders/{other.Id}/receipts", new ReceiveGoods(D(6, 27), [new(other.Lines[0].Id, 1m)]), HttpStatusCode.Created);
        await Send<GoodsReceiptView>(purchasing, $"/goods-receipts/{otherReceipt.Id}/inspect", new InspectGoods(D(6, 27), [new(otherReceipt.Lines[0].Id, 1m)]));
        var (a, b) = await PurchaseAsync(purchasing);

        var invoice = await RegisterAsync(accounting, Invoice("INV-0630", L(10m, 800m, 80m), L(8m, 67m, 5m)));

        Assert.Equal("Matched", invoice.Status);
        Assert.Equal([a.Number, b.Number], invoice.PurchaseNumbers);
        Assert.Null((await MatchedAsync())[0].InvoiceId); // S002 の仕入は未照合のまま
    }

    // 省いた入力は既定値にせず、理由を返す(Day69 の申し送り)。何も保存しない
    [Fact]
    public async Task 省いた入力と_締め日でない日付_明日_誤った額は理由を返して保存しない()
    {
        var (_, accounting) = await SeedAsync();
        async Task<string> Rejected(object body) =>
            (await AssertProblem(accounting, "/supplier-invoices", HttpStatusCode.BadRequest, body)).Detail!;

        Assert.Contains("締め日を入れる", await Rejected(new { SupplierCode = "S001", SupplierInvoiceNumber = "X", TaxLines = new[] { L(10m, 0m, 0m) } }));
        Assert.Contains("仕入先を選ぶ", await Rejected(new RegisterSupplierInvoice("", "X", June30, [L(10m, 0m, 0m)])));
        Assert.Contains("NO-SUCH", await Rejected(new RegisterSupplierInvoice("NO-SUCH", "X", June30, [L(10m, 0m, 0m)])));
        Assert.Contains("仕入先の請求書番号を入れる", await Rejected(new RegisterSupplierInvoice("S001", "", June30, [L(10m, 0m, 0m)])));
        Assert.Contains("1行以上", await Rejected(new RegisterSupplierInvoice("S001", "X", June30, null)));
        Assert.Contains("1行以上", await Rejected(new RegisterSupplierInvoice("S001", "X", June30, [])));
        Assert.Contains("税率を入れる", await Rejected(Invoice("X", new SupplierInvoiceTaxLineInput(null, 800m, 80m))));
        Assert.Contains("税抜額を入れる", await Rejected(Invoice("X", new SupplierInvoiceTaxLineInput(10m, null, 80m))));
        Assert.Contains("消費税を入れる", await Rejected(Invoice("X", new SupplierInvoiceTaxLineInput(10m, 800m, null))));
        Assert.Contains("円単位", await Rejected(Invoice("X", L(10m, 800.5m, 80m))));
        Assert.Contains("円単位", await Rejected(Invoice("X", L(10m, 800m, 80.5m))));
        Assert.Contains("15桁", await Rejected(Invoice("X", L(10m, 1_000_000_000_000_000m, -1m)))); // DB の桁あふれの 500 にしない(PR #46 の Important。合計は15桁に収まる)
        Assert.Contains("請求額", await Rejected(Invoice("X", L(10m, 999_999_999_999_999m, 0m), L(8m, 1m, 0m)))); // 合計だけが16桁
        Assert.Contains("税率", await Rejected(Invoice("X", L(10.001m, 800m, 80m))));
        Assert.Contains("10%", await Rejected(Invoice("X", L(10m, 800m, 80m), L(10m, 1m, 0m))));
        Assert.Contains("2030-06-29", await Rejected(new RegisterSupplierInvoice("S001", "X", D(6, 29), [L(10m, 0m, 0m)])));
        Assert.Contains("2030-06-30", await Rejected(new RegisterSupplierInvoice("S020", "X", June30, [L(10m, 0m, 0m)]))); // 20日締め
        Assert.Contains("2030-07-31", await Rejected(new RegisterSupplierInvoice("S001", "X", D(7, 31), [L(10m, 0m, 0m)]))); // 明日より後

        Assert.False(await Db.SupplierInvoices.AnyAsync());
        await AssertProblem(accounting, "/supplier-invoices/999999999/rematch", HttpStatusCode.NotFound);
        await AssertProblem(accounting, "/supplier-invoices/999999999/cancel", HttpStatusCode.NotFound);
        Assert.Equal(HttpStatusCode.NotFound, (await accounting.GetAsync("/supplier-invoices/999999999")).StatusCode);
    }

    // 入力の誤り(400)は、番号・締め日の重なり(409)より先に返す(PR #46 の AIレビューの Minor 2。検収済の入荷の 2026-12-16 の順と同じ考え方で、
    // 直せる誤りを先に知らせる。重なりは直しても登録できないので、入力を直した後で知らせれば足りる)
    [Fact]
    public async Task 入力の誤りは_番号や締め日の重なりより先に返す()
    {
        var (_, accounting) = await SeedAsync();
        await RegisterAsync(accounting, Invoice("INV-0630", L(10m, 0m, 0m)));

        var noLines = await AssertProblem(accounting, "/supplier-invoices", HttpStatusCode.BadRequest, Invoice("INV-0630", []));
        Assert.Contains("1行以上", noLines.Detail);
        var noNumber = await AssertProblem(accounting, "/supplier-invoices", HttpStatusCode.BadRequest, Invoice("", L(10m, 0m, 0m)));
        Assert.Contains("請求書番号を入れる", noNumber.Detail);
        var tooLong = await AssertProblem(accounting, "/supplier-invoices", HttpStatusCode.BadRequest, Invoice("INV-0630", L(10m, 1_000_000_000_000_000m, -1m)));
        Assert.Contains("15桁", tooLong.Detail);
        Assert.Equal(1, await Db.SupplierInvoices.CountAsync());
    }

    // ── 同時の操作 ──
    // 仕入より先に届いた 6/30 締めの請求書(照合する仕入が無く不一致)を照合し直す間に、7/31 締めの請求書が同じ仕入
    // (締め日以前の未照合)を先に照合した。仕入の版数で後の方が止まる(止めないと、1つの仕入が2枚の請求書で照合される)
    [Fact]
    public async Task 同じ仕入を2枚の請求書が同時に照合すると_後の方が仕入の版数で止まる()
    {
        var (purchasing, accounting) = await SeedAsync();
        var june = await RegisterAsync(accounting, Invoice("INV-0630", L(10m, 800m, 80m), L(8m, 67m, 5m)));
        Assert.Equal("Unmatched", june.Status);
        Assert.StartsWith("2030-06-30 締めまでに照合する仕入が無い。", june.Reason);
        await PurchaseAsync(purchasing);
        await using var stale = CreateAnotherSession();
        var staleInvoice = await stale.SupplierInvoices.Include(i => i.Supplier).Include(i => i.TaxLines).SingleAsync(i => i.Id == june.Id);
        var staleRecords = await stale.PurchaseRecords.Include(r => r.Supplier).Include(r => r.Lines).Include(r => r.Reverses).ToListAsync();

        Now = new DateTimeOffset(2030, 8, 1, 9, 0, 0, TimeSpan.FromHours(9));
        Assert.Equal("Matched", (await RegisterAsync(Api(), new RegisterSupplierInvoice("S001", "INV-0731", D(7, 31), [L(10m, 800m, 80m), L(8m, 67m, 5m)]))).Status);
        staleInvoice.Rematch(staleRecords);

        Assert.Equal(SupplierInvoiceStatus.Matched, staleInvoice.Status);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => stale.SaveChangesAsync());
    }

    // 確かめた後、保存までの間に、ほかの人が同じ締め日の請求書を先に登録した(部分一意インデックス。取り消したものは数えない)
    [Fact]
    public async Task 同じ仕入先_同じ締め日の請求書を同時に登録すると_後の方が一意インデックスで止まる()
    {
        var (_, accounting) = await SeedAsync();
        await using var stale = CreateAnotherSession();
        var supplier = await stale.Suppliers.SingleAsync(s => s.Code == "S001");
        var late = SupplierInvoice.Register(supplier, "INV-B", June30, [new(TaxRate.Of(10m), Money.Of(800m), Money.Of(80m))], [], Today);

        await RegisterAsync(accounting, Invoice("INV-A", L(10m, 800m, 80m)));
        stale.Add(late);

        var error = await Assert.ThrowsAnyAsync<DbUpdateException>(() => stale.SaveChangesAsync());
        Assert.Equal("IX_supplier_invoices_supplier_id_closing_date", Assert.IsType<PostgresException>(error.InnerException).ConstraintName);
        Assert.Equal(409, OperationError.From(error)!.Status);
    }
}
