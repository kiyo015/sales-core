using System.Net;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using SalesCore.Application;
using SalesCore.Domain;

namespace SalesCore.Integration.Tests;

/// <summary>
/// 支払の API(Day73 の完了条件: 経理が支払を登録・取消でき、照合済みでない請求書には充てられない。画面は <c>PaymentPageTests</c>)。
/// 規則の定義元は業務ルール集「5. 購買」の「支払」(2026-12-17 本人の決定: 照合済で未払の請求書に締め日の古い順で自動に充てる、
/// 照合済の未払の合計を超える支払は拒む、負の請求書は先に全額差し引く、支払日は今日まで、取消は赤黒、支払期限を持つ)。
/// Domain は <c>PaymentTests</c>。手計算の数: 6/30 締め 952円(ボルト 800 + 80、お茶 67 + 5)。
/// 6/29 の仕入(お茶 34円)を 7/1 に取り消すと、7/31 締めは赤伝だけで 8% −34 円・−2.72 → −3 円の −37円。
/// 仕入先 S001 は月末締め翌月末払いなので、支払期限は 6/30 締めが 7/31、7/31 締めが 8/31。
/// </summary>
public sealed class PaymentApiTests(DatabaseFixture fixture) : ApiTest(fixture)
{
    private static readonly DateOnly Today = new(2030, 8, 10);

    private static DateOnly D(int month, int day) => new(2030, month, day);

    private HttpClient Accounting()
    {
        User = TestUser.With(Roles.Accounting);
        return Api();
    }

    // 6/28 にボルト10・お茶1、6/29 にお茶1 を仕入れ、6/30 締め 952円の請求書が照合済になる(今日は 7/1)
    private async Task<(HttpClient Purchasing, SupplierInvoiceView June, PurchaseRecordView B)> JuneAsync()
    {
        Now = new DateTimeOffset(2030, 7, 1, 0, 30, 0, TimeSpan.FromHours(9));
        var scenario = new TestScenario(Db);
        await scenario.SeedMastersAsync(withStock: false);
        Db.Add(new Supplier("S001", "部品メーカー", 31));
        Db.Add(new Supplier("S002", "別の仕入先", 31));
        await scenario.EndRequestAsync();
        User = TestUser.With(Roles.Purchasing);
        var purchasing = Api();
        var order = await Send<PurchaseOrderView>(purchasing, "/purchase-orders",
            new CreatePurchaseOrder("S001", "W01", D(6, 1), [new("P001", 10m, 80m), new("P002", 3m, 33.33m)]), HttpStatusCode.Created);
        async Task<PurchaseRecordView> Purchase(DateOnly on, params ReceiveGoodsLine[] lines)
        {
            var receipt = await Send<GoodsReceiptView>(purchasing, $"/purchase-orders/{order.Id}/receipts", new ReceiveGoods(on, lines), HttpStatusCode.Created);
            var inspected = await Send<GoodsReceiptView>(purchasing, $"/goods-receipts/{receipt.Id}/inspect",
                new InspectGoods(on, receipt.Lines.Select(l => new InspectGoodsLine(l.Id, l.Quantity)).ToList()));
            return await Get<PurchaseRecordView>(purchasing, $"/purchase-records/{inspected.PurchaseRecordId}");
        }
        await Purchase(D(6, 28), new(order.Lines[0].Id, 10m), new(order.Lines[1].Id, 1m));
        var b = await Purchase(D(6, 29), new ReceiveGoodsLine(order.Lines[1].Id, 1m));
        var june = await Send<SupplierInvoiceView>(Accounting(), "/supplier-invoices",
            new RegisterSupplierInvoice("S001", "INV-0630", D(6, 30), [new(10m, 800m, 80m), new(8m, 67m, 5m)]), HttpStatusCode.Created);
        Assert.Equal(("Matched", 952m), (june.Status, june.TotalAmount));
        return (purchasing, june, b);
    }

    // 7/1 に B を取り消し、今日(8/10)に 7/31 締めの請求書を登録する(額を誤れば不一致)
    private async Task<SupplierInvoiceView> JulyAsync(HttpClient purchasing, PurchaseRecordView b, decimal tax = -3m)
    {
        await Send<PurchaseRecordView>(purchasing, $"/purchase-records/{b.Id}/cancel", expected: HttpStatusCode.Created);
        Now = new DateTimeOffset(2030, 8, 10, 9, 0, 0, TimeSpan.FromHours(9));
        return await Send<SupplierInvoiceView>(Accounting(), "/supplier-invoices",
            new RegisterSupplierInvoice("S001", $"INV-0731{tax}", D(7, 31), [new(8m, -34m, tax)]), HttpStatusCode.Created);
    }

    private static Task<PaymentView> PayAsync(HttpClient api, decimal amount, DateOnly? paidOn = null) =>
        Send<PaymentView>(api, "/payments", new RegisterPayment("S001", paidOn ?? Today, amount), HttpStatusCode.Created);

    private static async Task<(decimal? June, decimal? July)> UnpaidAsync(HttpClient api, long june, long july) =>
        ((await Get<SupplierInvoiceView>(api, $"/supplier-invoices/{june}")).UnpaidAmount, (await Get<SupplierInvoiceView>(api, $"/supplier-invoices/{july}")).UnpaidAmount);

    // 完了条件(API)。不一致の請求書には充てず、照合済の未払の合計を超える支払は拒む(2026-12-17 本人の決定。前払は持たない)
    [Fact]
    public async Task 照合済の請求書にだけ充て_照合済の未払の合計を超える支払は拒む()
    {
        var (purchasing, june, b) = await JuneAsync();
        var unmatched = await JulyAsync(purchasing, b, tax: -2m); // 仕入先の消費税が1円違う
        Assert.Equal("Unmatched", unmatched.Status);
        Assert.Equal<(DateOnly, decimal?)>((D(7, 31), 952m), (june.DueDate, june.UnpaidAmount)); // 月末締め翌月末払い
        var accounting = Accounting();

        var over = await AssertProblem(accounting, "/payments", HttpStatusCode.Conflict, new RegisterPayment("S001", Today, 953m));
        Assert.Contains("952", over.Detail);

        var payment = await PayAsync(accounting, 952m);

        Assert.Matches(@"^PY-\d{6}$", payment.Number);
        Assert.Equal(("S001", Today, 952m, false), (payment.SupplierCode, payment.PaidOn, payment.Amount, payment.IsCancelled));
        Assert.Equal([new PaymentAllocationView(june.Id, june.Number, "INV-0630", D(6, 30), 952m)], payment.Allocations);
        Assert.Equal<(decimal?, decimal?)>((0m, null), await UnpaidAsync(accounting, june.Id, unmatched.Id)); // 不一致の請求書には充てず、未払も出さない(PR #47 の Minor 4)

        // 照合済の未払が残っていない仕入先には払えない(不一致の請求書しか無い)
        await AssertProblem(accounting, "/payments", HttpStatusCode.Conflict, new RegisterPayment("S001", Today, 1m));
        await AssertProblem(accounting, "/payments", HttpStatusCode.Conflict, new RegisterPayment("S002", Today, 1m));
        Assert.Equal(1, await Db.Payments.CountAsync());
    }

    // 負の請求書は先に全額差し引く。取消は赤黒で、打ち消しの支払(取り消した日・負の額)を立て、請求書は未払に戻る
    [Fact]
    public async Task 負の請求書を先に差し引き_取り消すと打ち消しの支払を立てて請求書は未払に戻る()
    {
        var (purchasing, june, b) = await JuneAsync();
        var july = await JulyAsync(purchasing, b);
        Assert.Equal(("Matched", -37m, D(8, 31)), (july.Status, july.TotalAmount, july.DueDate));
        var accounting = Accounting();
        // 登録の画面に出す充てる順も、締め日の新しい負の請求書が先(対照実験 U5 で足した。画面のテストには負の請求書が無かった)
        var user = TestUser.With(Roles.Accounting);
        Assert.Equal([(july.Id, -37m), (june.Id, 952m)],
            (await new PaymentUseCases(Sessions(user), user, TimeProvider.System).ListUnpaidInvoicesAsync("S001")).Select(i => (i.Id, i.Unpaid)));

        var payment = await PayAsync(accounting, 500m, paidOn: D(8, 1));

        Assert.Equal(
            [new PaymentAllocationView(july.Id, july.Number, july.SupplierInvoiceNumber, D(7, 31), -37m), new PaymentAllocationView(june.Id, june.Number, "INV-0630", D(6, 30), 537m)],
            payment.Allocations);
        Assert.Equal<(decimal?, decimal?)>((415m, 0m), await UnpaidAsync(accounting, june.Id, july.Id));
        User = TestUser.With(Roles.Purchasing);
        Assert.Equivalent(payment, await Get<PaymentView>(Api(), $"/payments/{payment.Id}"), strict: true); // 参照は全員

        var reversal = await Send<PaymentView>(accounting, $"/payments/{payment.Id}/cancel", expected: HttpStatusCode.Created);

        Assert.Equal((Today, -500m, payment.Number), (reversal.PaidOn, reversal.Amount, reversal.Reverses?.Number));
        Assert.Equal([37m, -537m], reversal.Allocations.Select(a => a.Amount));
        Assert.Equal<(decimal?, decimal?)>((952m, -37m), await UnpaidAsync(accounting, june.Id, july.Id));
        var original = await Get<PaymentView>(accounting, $"/payments/{payment.Id}");
        Assert.Equal((true, reversal.Number), (original.IsCancelled, original.ReversedBy?.Number));
        Assert.Equal(
            [(reversal.Number, -500m, false, payment.Number), (payment.Number, 500m, true, (string?)null)],
            (await Get<List<PaymentSummary>>(accounting, "/payments")).Select(p => (p.Number, p.Amount, p.IsCancelled, p.ReversesNumber)));
        await AssertProblem(accounting, $"/payments/{payment.Id}/cancel", HttpStatusCode.Conflict); // 1回だけ
        await AssertProblem(accounting, $"/payments/{reversal.Id}/cancel", HttpStatusCode.Conflict); // 打ち消しは取り消せない

        var again = await PayAsync(accounting, 915m); // 952 − 37
        Assert.Equal([-37m, 952m], again.Allocations.Select(a => a.Amount));
        Assert.Equal<(decimal?, decimal?)>((0m, 0m), await UnpaidAsync(accounting, june.Id, july.Id));
    }

    // 省いた入力は既定値にせず、理由を返す。何も保存しない
    [Fact]
    public async Task 省いた入力と_明日の支払日_誤った額は理由を返して保存しない()
    {
        await JuneAsync();
        Now = new DateTimeOffset(2030, 8, 10, 9, 0, 0, TimeSpan.FromHours(9));
        var accounting = Accounting();
        async Task<string> Rejected(object body) => (await AssertProblem(accounting, "/payments", HttpStatusCode.BadRequest, body)).Detail!;

        Assert.Contains("仕入先を選ぶ", await Rejected(new RegisterPayment("", Today, 1m)));
        Assert.Contains("支払日を入れる", await Rejected(new { SupplierCode = "S001", Amount = 1m }));
        Assert.Contains("支払額を入れる", await Rejected(new { SupplierCode = "S001", PaidOn = Today }));
        Assert.Contains("円単位", await Rejected(new RegisterPayment("S001", Today, 0.5m)));
        Assert.Contains("1円以上", await Rejected(new RegisterPayment("S001", Today, 0m)));
        Assert.Contains("1円以上", await Rejected(new RegisterPayment("S001", Today, -1m)));
        Assert.Contains("円まで", await Rejected(new RegisterPayment("S001", Today, 1_000_000_000_000_000m))); // DB の桁あふれの 500 にしない
        Assert.Contains("2030-08-11", await Rejected(new RegisterPayment("S001", Today.AddDays(1), 1m)));
        Assert.Contains("NO-SUCH", await Rejected(new RegisterPayment("NO-SUCH", Today, 1m)));

        Assert.False(await Db.Payments.AnyAsync());
        await AssertProblem(accounting, "/payments/999999999/cancel", HttpStatusCode.NotFound);
        Assert.Equal(HttpStatusCode.NotFound, (await accounting.GetAsync("/payments/999999999")).StatusCode);
    }

    // ── DB の検査制約 ──
    // 支払った額は DB でも止める(照合済だけ・請求額と同じ符号・請求額以下)。支払額は0でない
    [Theory]
    [InlineData("Matched", 953)] // 請求額 952円を1円超える
    [InlineData("Matched", -1)] // 請求額と符号が違う
    [InlineData("Unmatched", 1)] // 照合済でない請求書に払った額
    public async Task 支払った額は_DBに直接書いても照合済の請求額を超えず_符号も同じ(string status, decimal paid)
    {
        var (_, june, _) = await JuneAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() => Db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE supplier_invoices SET paid_amount = {paid}, status = {status} WHERE id = {june.Id}"));

        Assert.Equal((PostgresErrorCodes.CheckViolation, "ck_supplier_invoices_paid"), (error.SqlState, error.ConstraintName));
    }

    [Fact]
    public async Task 支払額は_DBに直接書いても0にできない()
    {
        await JuneAsync();
        var payment = await PayAsync(Accounting(), 1m, paidOn: D(7, 1));

        var error = await Assert.ThrowsAsync<PostgresException>(() => Db.Database.ExecuteSqlInterpolatedAsync($"UPDATE payments SET amount = 0 WHERE id = {payment.Id}"));

        Assert.Equal((PostgresErrorCodes.CheckViolation, "ck_payments_amount"), (error.SqlState, error.ConstraintName));
    }

    // ── 同時の操作 ──
    // 同じ請求書に2人が同時に支払うと、請求書の版数で後の方が止まる(止めないと、未払を超えて払う)
    [Fact]
    public async Task 同じ請求書に同時に支払うと_後の方が請求書の版数で止まる()
    {
        var (_, june, _) = await JuneAsync();
        await using var stale = CreateAnotherSession();
        var supplier = await stale.Suppliers.SingleAsync(s => s.Code == "S001");
        var staleInvoices = await stale.SupplierInvoices.Include(i => i.Supplier).Where(i => i.Id == june.Id).ToListAsync();
        var late = Payment.Register(supplier, D(7, 1), Money.Of(952m), staleInvoices, D(7, 1));

        await PayAsync(Accounting(), 952m, paidOn: D(7, 1));
        stale.Add(late);

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => stale.SaveChangesAsync());
    }

    // 同じ支払を2人が同時に取り消すと、後の方が止まる(打ち消しは元の支払を1つだけ指す。入金と同じ)
    [Fact]
    public async Task 同じ支払を同時に取り消すと_後の方が止まる()
    {
        var (_, june, _) = await JuneAsync();
        var payment = await PayAsync(Accounting(), 952m, paidOn: D(7, 1));
        await using var stale = CreateAnotherSession();
        var stalePayment = await stale.Payments.Include(p => p.Supplier).Include(p => p.Allocations).ThenInclude(a => a.SupplierInvoice)
            .SingleAsync(p => p.Id == payment.Id);
        stale.Add(stalePayment.Cancel(D(7, 1)));

        await Send<PaymentView>(Accounting(), $"/payments/{payment.Id}/cancel", expected: HttpStatusCode.Created);

        var error = await Assert.ThrowsAnyAsync<DbUpdateException>(() => stale.SaveChangesAsync());
        Assert.Equal(409, OperationError.From(error)!.Status);
        Assert.Equal<decimal?>(952m, (await Get<SupplierInvoiceView>(Accounting(), $"/supplier-invoices/{june.Id}")).UnpaidAmount);
    }
}
