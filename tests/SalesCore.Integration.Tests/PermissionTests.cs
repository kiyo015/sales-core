using System.Reflection;
using SalesCore.Application;
using SalesCore.Domain;

namespace SalesCore.Integration.Tests;

/// <summary>
/// 役割ごとにできる操作(業務ルール集「8.」の「役割」の表)を、ユースケースの入口で強制していることを確かめる。
/// 期待は表(business-rules.md)をそのまま読んで作る。表を変えればテストの期待も変わり、コードとずれれば落ちる。
/// 役割の組み合わせ × ユースケースの全組み合わせを流し、食い違いをまとめて報告する。
/// </summary>
public class PermissionTests(DatabaseFixture fixture) : DatabaseTest(fixture)
{
    private const long NoSuchId = 999_999_999;
    private static readonly DateOnly Day = new(2026, 10, 27);

    // 表の行 → その操作にあたるユースケース。権限の検査を通れば、存在しない id や入力の誤りで別の例外になる(それで「通った」と分かる)
    // 承認待ちの受注を呼ぶたびに作るので、インスタンスのプロパティにしている
    private Dictionary<string, (string Name, Func<UseCaseSet, Task> Call)[]> UseCasesByRow => new()
    {
        ["受注・出荷・請求書の参照"] =
        [
            ("SalesOrderUseCases.ListAsync", u => u.Orders.ListAsync()),
            ("SalesOrderUseCases.GetAsync", u => u.Orders.GetAsync(NoSuchId)),
            ("SalesOrderUseCases.GetShipmentAsync", u => u.Orders.GetShipmentAsync(NoSuchId)),
            ("SalesOrderUseCases.ListShipmentsAsync", u => u.Orders.ListShipmentsAsync(NoSuchId)),
            ("InvoiceUseCases.GetAsync", u => u.Invoices.GetAsync(NoSuchId)),
            ("InvoiceUseCases.ListAsync", u => u.Invoices.ListAsync()),
        ],
        ["受注の登録・取消"] =
        [
            ("SalesOrderUseCases.CreateAsync", u => u.Orders.CreateAsync(new CreateSalesOrder("NO-SUCH", Day, []))),
            ("SalesOrderUseCases.CancelAsync", u => u.Orders.CancelAsync(NoSuchId)),
            ("SalesOrderUseCases.UnitPriceForAsync", u => u.Orders.UnitPriceForAsync("NO-SUCH", "NO-SUCH", Day)), // 受注の画面の単価の初期値
        ],
        ["受注の承認（税抜合計100万円未満）"] =
        [
            ("SalesOrderUseCases.ApproveAsync", u => u.Orders.ApproveAsync(NoSuchId)),
        ],
        // 承認待ち(登録の時に基準額以上)の受注を承認する。管理者が承認すると承認済になり、次の利用者で確かめられないので、毎回作る
        ["受注の承認（税抜合計100万円以上）"] =
        [
            ("SalesOrderUseCases.ApproveAsync", async u => await u.Orders.ApproveAsync(await NewPendingOrderAsync())),
        ],
        ["出荷の指示・確定・取消"] =
        [
            ("SalesOrderUseCases.InstructShipmentAsync", u => u.Orders.InstructShipmentAsync(NoSuchId, new InstructShipment("NO-SUCH", []))),
            ("SalesOrderUseCases.ConfirmShipmentAsync", u => u.Orders.ConfirmShipmentAsync(NoSuchId, new ConfirmShipment(Day))),
            ("SalesOrderUseCases.CancelShipmentAsync", u => u.Orders.CancelShipmentAsync(NoSuchId)),
        ],
        ["締め請求"] =
        [
            ("InvoiceUseCases.CloseAsync", u => u.Invoices.CloseAsync(new CloseInvoice("NO-SUCH", Day))),
            ("InvoiceUseCases.ListBillingCustomersAsync", u => u.Invoices.ListBillingCustomersAsync()),
        ],
        // 売上の参照のユースケースはまだ無い(マスタの分だけ確かめる)
        ["マスタ（得意先・商品・倉庫・得意先別単価）・売上の参照"] =
        [
            ("MasterUseCases.ListCustomersAsync", u => u.Masters.ListCustomersAsync()),
            ("MasterUseCases.ListProductsAsync", u => u.Masters.ListProductsAsync()),
            ("MasterUseCases.ListWarehousesAsync", u => u.Masters.ListWarehousesAsync()),
            ("MasterUseCases.ListTaxCategoriesAsync", u => u.Masters.ListTaxCategoriesAsync()),
            ("MasterUseCases.ListCustomerPricesAsync", u => u.Masters.ListCustomerPricesAsync()),
        ],
        // 検査を通れば、入力の誤り(空のコード)で止まる(何も登録しない)。変更はまだ作っていない
        ["マスタ（得意先・商品・倉庫）の登録・変更"] =
        [
            ("MasterUseCases.RegisterCustomerAsync", u => u.Masters.RegisterCustomerAsync(new RegisterCustomer("", "", 31))),
            ("MasterUseCases.RegisterProductAsync", u => u.Masters.RegisterProductAsync(new RegisterProduct("", "", "", "NO-SUCH", 0m))),
            ("MasterUseCases.RegisterWarehouseAsync", u => u.Masters.RegisterWarehouseAsync(new RegisterWarehouse("", ""))),
        ],
        // 見積は 2026-11-18、入金は 2026-11-24 に作った。売掛金の残高の参照はまだ無い(Day58〜59)
        ["見積・入金・売掛金の残高の参照"] =
        [
            ("QuotationUseCases.GetAsync", u => u.Quotations.GetAsync(NoSuchId)),
            ("QuotationUseCases.ListAsync", u => u.Quotations.ListAsync()),
            ("ReceiptUseCases.GetAsync", u => u.Receipts.GetAsync(NoSuchId)),
            ("ReceiptUseCases.ListAsync", u => u.Receipts.ListAsync()),
            // 売掛金の残高は 2026-11-27 に作った。検査を通れば、締めていない月・無い請求先で止まる
            ("MonthlyClosingUseCases.ListAsync", u => u.Months.ListAsync()),
            ("MonthlyClosingUseCases.GetAsync", u => u.Months.GetAsync(0, 1)),
            ("MonthlyClosingUseCases.GetHistoryAsync", u => u.Months.GetHistoryAsync("NO-SUCH")),
        ],
        // 2026-11-24 に作った(役割は 2026-11-13 本人の決定。締め請求と同じ)。検査を通れば、入力の誤り・無い id で止まる。
        // 請求先の選択肢と未回収の請求書は、登録の画面だけが使う問い合わせなので、登録と同じ行で確かめる
        ["入金の登録・取消"] =
        [
            ("ReceiptUseCases.RegisterAsync", u => u.Receipts.RegisterAsync(new RegisterReceipt("NO-SUCH", Day, 1m))),
            ("ReceiptUseCases.CancelAsync", u => u.Receipts.CancelAsync(NoSuchId)),
            ("ReceiptUseCases.ListBillingCustomersAsync", u => u.Receipts.ListBillingCustomersAsync()),
            ("ReceiptUseCases.ListOutstandingInvoicesAsync", u => u.Receipts.ListOutstandingInvoicesAsync("NO-SUCH")),
        ],
        // 2026-11-18 に作った(役割は 2026-11-13・11-17 本人の決定)。検査を通れば、入力の誤り・無い id で止まる
        ["見積の登録・変更・提出・失注・受注化"] =
        [
            ("QuotationUseCases.CreateAsync", u => u.Quotations.CreateAsync(new CreateQuotation("NO-SUCH", Day, Day, []))),
            ("QuotationUseCases.UnitPriceForAsync", u => u.Quotations.UnitPriceForAsync("NO-SUCH", "NO-SUCH", Day)),
            ("QuotationUseCases.ChangeLineAsync", u => u.Quotations.ChangeLineAsync(NoSuchId, NoSuchId, new ChangeQuotationLine(1m, 1m))),
            ("QuotationUseCases.SubmitAsync", u => u.Quotations.SubmitAsync(NoSuchId)),
            ("QuotationUseCases.MarkLostAsync", u => u.Quotations.MarkLostAsync(NoSuchId)),
            ("QuotationUseCases.OrderAsync", u => u.Quotations.OrderAsync(NoSuchId)),
        ],
        // 2026-11-16 に作った(役割は本人の決定)。検査を通れば、入力の誤り・無い id で止まる
        ["得意先別単価の登録・無効化"] =
        [
            ("MasterUseCases.RegisterCustomerPriceAsync", u => u.Masters.RegisterCustomerPriceAsync(new RegisterCustomerPrice("", "", 0m, Day, null))),
            ("MasterUseCases.InvalidateCustomerPriceAsync", u => u.Masters.InvalidateCustomerPriceAsync(NoSuchId)),
        ],
        // 段階4。2026-12-07 に仕入先と仕入単価、2026-12-08 に在庫と棚卸、2026-12-11 に発注、2026-12-14 に入荷と仕入を作った。2026-12-16 に仕入先の請求書、2026-12-17 に支払を作った。買掛金の残高の参照はまだ無い
        ["仕入先・仕入単価・在庫・棚卸・発注・入荷・仕入・仕入先の請求書・支払・買掛金の残高の参照"] =
        [
            ("MasterUseCases.ListSuppliersAsync", u => u.Masters.ListSuppliersAsync()),
            ("MasterUseCases.ListSupplierPricesAsync", u => u.Masters.ListSupplierPricesAsync()),
            ("InventoryUseCases.ListStocksAsync", u => u.Inventory.ListStocksAsync()),
            ("InventoryUseCases.GetStocktakeAsync", u => u.Inventory.GetStocktakeAsync(NoSuchId)),
            ("InventoryUseCases.ListMovementsAsync", u => u.Inventory.ListMovementsAsync("NO-SUCH", "NO-SUCH")),
            ("InventoryUseCases.ListStocktakesAsync", u => u.Inventory.ListStocktakesAsync()),
            ("PurchaseOrderUseCases.ListAsync", u => u.PurchaseOrders.ListAsync()),
            ("PurchaseOrderUseCases.GetAsync", u => u.PurchaseOrders.GetAsync(NoSuchId)),
            ("PurchaseOrderUseCases.ListReceiptsAsync", u => u.PurchaseOrders.ListReceiptsAsync(NoSuchId)),
            ("PurchaseOrderUseCases.GetReceiptAsync", u => u.PurchaseOrders.GetReceiptAsync(NoSuchId)),
            ("PurchaseOrderUseCases.GetPurchaseRecordAsync", u => u.PurchaseOrders.GetPurchaseRecordAsync(NoSuchId)),
            ("PurchaseOrderUseCases.ListPurchaseRecordsAsync", u => u.PurchaseOrders.ListPurchaseRecordsAsync(NoSuchId)), // 発注の詳細の画面(2026-12-15)
            ("SupplierInvoiceUseCases.ListAsync", u => u.SupplierInvoices.ListAsync()), // 2026-12-16
            ("SupplierInvoiceUseCases.GetAsync", u => u.SupplierInvoices.GetAsync(NoSuchId)),
            ("PaymentUseCases.ListAsync", u => u.Payments.ListAsync()), // 2026-12-17
            ("PaymentUseCases.GetAsync", u => u.Payments.GetAsync(NoSuchId)),
            ("MonthlyClosingUseCases.GetPayableHistoryAsync", u => u.Months.GetPayableHistoryAsync("NO-SUCH")), // 買掛金の残高の推移(2026-12-18)
        ],
        // 2026-12-17 に作った(役割は 2026-12-03 本人の決定。照合と支払は経理)。検査を通れば、入力の誤り(空の仕入先)・無い id で止まる(何も変えない)
        ["支払の登録・取消"] =
        [
            ("PaymentUseCases.RegisterAsync", u => u.Payments.RegisterAsync(new RegisterPayment("", Day, 1m))),
            ("PaymentUseCases.CancelAsync", u => u.Payments.CancelAsync(NoSuchId)),
            ("PaymentUseCases.ListSuppliersAsync", u => u.Payments.ListSuppliersAsync()), // 登録の画面の仕入先
            ("PaymentUseCases.ListUnpaidInvoicesAsync", u => u.Payments.ListUnpaidInvoicesAsync("NO-SUCH")), // 登録の画面の充てる順
        ],
        // 2026-12-16 に作った(役割は 2026-12-03 本人の決定。照合と支払は経理)。照合し直しと不一致の取消も同じ行。
        // 検査を通れば、入力の誤り(空の仕入先)・無い id で止まる(何も変えない)
        ["仕入先の請求書の登録・照合"] =
        [
            ("SupplierInvoiceUseCases.RegisterAsync", u => u.SupplierInvoices.RegisterAsync(new RegisterSupplierInvoice("", "", Day, []))),
            ("SupplierInvoiceUseCases.RematchAsync", u => u.SupplierInvoices.RematchAsync(NoSuchId)),
            ("SupplierInvoiceUseCases.CancelAsync", u => u.SupplierInvoices.CancelAsync(NoSuchId)),
            ("SupplierInvoiceUseCases.ListSuppliersAsync", u => u.SupplierInvoices.ListSuppliersAsync()), // 登録の画面の仕入先と締め日
        ],
        // 2026-12-14 に作った(役割は 2026-12-03 本人の決定)。検査を通れば、無い id で止まる(何も変えない)
        ["入荷・検収"] =
        [
            ("PurchaseOrderUseCases.ReceiveAsync", u => u.PurchaseOrders.ReceiveAsync(NoSuchId, new ReceiveGoods(Day, []))),
            ("PurchaseOrderUseCases.InspectAsync", u => u.PurchaseOrders.InspectAsync(NoSuchId, new InspectGoods(Day, []))),
        ],
        // 2026-12-14 に作った(役割は同じ日の本人の決定。入荷・検収と同じ)
        ["仕入の取消"] =
        [
            ("PurchaseOrderUseCases.CancelPurchaseRecordAsync", u => u.PurchaseOrders.CancelPurchaseRecordAsync(NoSuchId)),
        ],
        // 2026-12-11 に作った(役割は 2026-12-03 本人の決定)。検査を通れば、入力の誤り(空の仕入先)・無い id で止まる(何も変えない)
        ["発注の登録・取消"] =
        [
            ("PurchaseOrderUseCases.CreateAsync", u => u.PurchaseOrders.CreateAsync(new CreatePurchaseOrder("", "", Day, []))),
            ("PurchaseOrderUseCases.CancelAsync", u => u.PurchaseOrders.CancelAsync(NoSuchId)),
            ("PurchaseOrderUseCases.UnitCostForAsync", u => u.PurchaseOrders.UnitCostForAsync("NO-SUCH", "NO-SUCH", Day)), // 発注の画面の単価の初期値(2026-12-15)
        ],
        // 検査を通れば、入力の誤り(空のコード)・無い id で止まる(何も登録しない)。仕入先の変更・無効化はまだ無い(ほかのマスタと同じ)
        ["仕入先・仕入単価の登録・変更"] =
        [
            ("MasterUseCases.RegisterSupplierAsync", u => u.Masters.RegisterSupplierAsync(new RegisterSupplier("", "", 31))),
            ("MasterUseCases.RegisterSupplierPriceAsync", u => u.Masters.RegisterSupplierPriceAsync(new RegisterSupplierPrice("", "", 0m, Day, null))),
            ("MasterUseCases.InvalidateSupplierPriceAsync", u => u.Masters.InvalidateSupplierPriceAsync(NoSuchId)),
        ],
        // 2026-12-08 に作った(役割は 2026-12-04 本人の決定)。検査を通れば、入力の誤り(空の倉庫)・無い id で止まる(何も変えない)
        ["棚卸"] =
        [
            ("InventoryUseCases.StartStocktakeAsync", u => u.Inventory.StartStocktakeAsync("")),
            ("InventoryUseCases.CountAsync", u => u.Inventory.CountAsync(NoSuchId, new CountStocktakeLine("NO-SUCH", 1m))),
            ("InventoryUseCases.ConfirmStocktakeAsync", u => u.Inventory.ConfirmStocktakeAsync(NoSuchId)),
            ("InventoryUseCases.CancelStocktakeAsync", u => u.Inventory.CancelStocktakeAsync(NoSuchId)),
        ],
        // 2026-11-26 に作った(役割は 2026-11-13 本人の決定。締め請求と同じ)。検査を通れば、締められない年月(0年)で止まる。
        // 次に締める月は、締めの画面だけが使う問い合わせなので、締めと同じ行で確かめる(2026-11-27)
        ["月次締め"] =
        [
            ("MonthlyClosingUseCases.CloseAsync", u => u.Months.CloseAsync(0, 1)),
            ("MonthlyClosingUseCases.NextAsync", u => u.Months.NextAsync()),
        ],
    };

    private sealed record UseCaseSet(SalesOrderUseCases Orders, InvoiceUseCases Invoices, MasterUseCases Masters, QuotationUseCases Quotations, ReceiptUseCases Receipts, MonthlyClosingUseCases Months, InventoryUseCases Inventory, PurchaseOrderUseCases PurchaseOrders, SupplierInvoiceUseCases SupplierInvoices, PaymentUseCases Payments);

    // 表にあるが、まだユースケースが無い行(作った日に UseCasesByRow へ移す)
    private static readonly string[] RowsWithoutUseCases =
    [
        "監査ログの参照",
        "返品", // 返品の API・画面はまだ無い
        "利用者の管理",
        // 段階4の行(2026-12-04 に足した。作る日に UseCasesByRow へ移す。仕入先・仕入単価の2行は 2026-12-07、棚卸は 2026-12-08、発注は 2026-12-11、
        // 入荷・検収は 2026-12-14、仕入先の請求書の登録・照合は 2026-12-16、支払の登録・取消は 2026-12-17 に移した。仕入の取消は 2026-12-14 に本人に聞いて足し、同じ日に作った)
        // 段階5の行(2026-12-28 に足した。役割は同じ日の本人の決定。作る日に UseCasesByRow へ移す)
        "発行した帳票・発行の履歴の参照",
        "請求書の発行・再発行",
        "納品書の発行・再発行",
        "発注書の発行・再発行",
        "自社の情報の登録・変更",
        "仕訳の出力・銀行の明細の参照",
        "仕訳の出力",
        "銀行の入金データの取り込み・消込",
    ];

    // 役割は表の見出しから作る(コードに役割を足し忘れると、その役割の利用者で食い違う)
    private static readonly TestUser[] Users =
    [
        .. RoleTable.Roles().Select(role => TestUser.With(role)),
        TestUser.With(Roles.Sales, Roles.Accounting), // 1人に複数の役割(できる操作は合計)
        TestUser.With(Roles.Sales, Roles.Purchasing), // 営業と購買を兼ねる(2026-12-04)
        TestUser.With(), // ログインしているが役割が無い
        TestUser.Anonymous,
    ];

    // 表の見出しの役割と、コードの役割(起動の時に作る AspNetRoles)が同じ(2026-12-04。購買を足した日)
    [Fact]
    public void 表の見出しの役割は_コードの役割と同じ()
    {
        Assert.Equal(RoleTable.Roles(), Roles.All);
    }

    [Fact]
    public async Task 役割と操作の全組み合わせが_業務ルール集の表のとおりに許され_拒まれる()
    {
        var table = RoleTable.Read();
        var mismatches = new List<string>();
        var checkedCount = 0;

        foreach (var (row, useCases) in UseCasesByRow)
        {
            Assert.True(table.ContainsKey(row), $"業務ルール集の表に「{row}」の行が無い");
            foreach (var user in Users)
            {
                var expected = !user.IsAuthenticated ? Outcome.Unauthenticated
                    : table[row].Any(user.IsInRole) ? Outcome.Allowed
                    : Outcome.Forbidden;
                foreach (var (name, call) in useCases)
                {
                    var actual = await OutcomeOf(() => call(new UseCaseSet(
                        new SalesOrderUseCases(Sessions(user), user, TimeProvider.System, ApprovalThreshold.Default),
                        new InvoiceUseCases(Sessions(user), TimeProvider.System, user),
                        new MasterUseCases(Sessions(user), user),
                        new QuotationUseCases(Sessions(user), user, TimeProvider.System, ApprovalThreshold.Default),
                        new ReceiptUseCases(Sessions(user), user, TimeProvider.System),
                        new MonthlyClosingUseCases(Sessions(user), TimeProvider.System, user),
                        new InventoryUseCases(Sessions(user), TimeProvider.System, user),
                        new PurchaseOrderUseCases(Sessions(user), user, TimeProvider.System),
                        new SupplierInvoiceUseCases(Sessions(user), user, TimeProvider.System),
                        new PaymentUseCases(Sessions(user), user, TimeProvider.System))));
                    checkedCount++;
                    if (actual != expected) mismatches.Add($"{user} × {name}(「{row}」): 期待 {expected}、実際 {actual}");
                }
            }
        }

        Assert.Empty(mismatches);
        Assert.Equal(UseCasesByRow.Values.Sum(v => v.Length) * Users.Length, checkedCount);
    }

    // 表に行を足したのにテストに対応が無い、または対応を書いたのに表に行が無い、を止める
    [Fact]
    public void 表の行は_すべてユースケースへの対応か_まだ無い行の一覧のどちらかにある()
    {
        var rows = RoleTable.Read().Keys.Order().ToList();

        Assert.Equal(rows, UseCasesByRow.Keys.Concat(RowsWithoutUseCases).Order().ToList());
    }

    // 権限の検査を掛けない公開メソッド(ログインそのものと、起動時の処理)。画面から呼ぶものはここに書かない
    private static readonly string[] MethodsWithoutPermission =
    [
        "AccountUseCases.SignInAsync", // ログインする前に呼ぶ
        "AccountUseCases.SignOutAsync",
        "AccountUseCases.EnsureRolesAsync", // 起動時(Web/Program.cs)。ほかから呼んでいないことはアーキテクチャテストの UserCreationTests
        "AccountUseCases.EnsureUserAsync",
    ];

    // ユースケースの公開メソッドを足したのに、ここで確かめていない(=どの行に当たるか決めていない)、を止める。
    // 新しいユースケースのクラスも拾うため、名前が UseCases で終わる公開クラスをすべて集める(PR #11 の AIレビューの Important)
    [Fact]
    public void ユースケースの公開メソッドは_すべて表のどれかの行に対応している()
    {
        var publicMethods = typeof(SalesOrderUseCases).Assembly.GetExportedTypes()
            .Where(type => type.Name.EndsWith("UseCases", StringComparison.Ordinal))
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Select(m => $"{type.Name}.{m.Name}"))
            .Order()
            .ToList();

        // 承認は金額で2つの行に当たるので、名前を重ねない
        Assert.Equal(publicMethods, UseCasesByRow.Values.SelectMany(v => v).Select(u => u.Name).Distinct().Concat(MethodsWithoutPermission).Order().ToList());
    }

    // 表に無い操作は管理者だけ(業務ルール集「役割」)。今は全操作が表にあるので、無い操作を作って確かめる(PR #11 の AIレビューの Minor)
    [Fact]
    public void 表に無い操作は_管理者だけができる()
    {
        const Operation unlisted = (Operation)int.MaxValue;

        foreach (var user in Users.Where(u => u.IsAuthenticated))
        {
            var allowed = Record.Exception(() => Permissions.Require(user, unlisted)) is null;
            Assert.True(allowed == user.IsInRole(Roles.Admin), $"{user}: 許された={allowed}");
        }
        Assert.Throws<UnauthenticatedException>(() => Permissions.Require(TestUser.Anonymous, unlisted));
    }

    private TestScenario? _scenario;
    private TestScenario.MasterData? _masters;

    // ボルト(105円)1万箱 = 税抜 1,050,000円。基準額(既定の100万円)以上なので承認待ちで始まる
    private async Task<long> NewPendingOrderAsync()
    {
        _scenario ??= new TestScenario(Db);
        _masters ??= await _scenario.SeedMastersAsync();
        var order = _scenario.AddOrder(_masters.HeadOffice, Day, (_masters.StandardProduct, 10_000m, TaxRate.Of(10m)));
        await Db.SaveChangesAsync();
        return order.Id;
    }

    private enum Outcome { Allowed, Forbidden, Unauthenticated }

    private static async Task<Outcome> OutcomeOf(Func<Task> call)
    {
        try
        {
            await call();
            return Outcome.Allowed;
        }
        catch (UnauthenticatedException)
        {
            return Outcome.Unauthenticated;
        }
        catch (ForbiddenException)
        {
            return Outcome.Forbidden;
        }
        catch (Exception)
        {
            return Outcome.Allowed; // 権限の検査は通り、その先(無い・入力の誤り)で止まった
        }
    }
}
