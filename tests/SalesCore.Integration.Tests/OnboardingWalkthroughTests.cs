using SalesCore.Application;
using SalesCore.Domain;

namespace SalesCore.Integration.Tests;

/// <summary>
/// 初日の手順(docs/onboarding.md の「7. 発注から支払、見積から入金までを手で試す」)を、書いてある順・役割・日付のまま通す。
/// 段階3で書いた手順は、段階4で出荷に在庫が要るようになった日(2026-12-09)から、出荷の指示で止まっていた。文書だけなので誰も気付かなかった
/// (2026-12-24)。ここが落ちたら、手順の方も直す。画面の口が出ることは画面のテストが見る。
/// </summary>
public class OnboardingWalkthroughTests(DatabaseFixture fixture) : DatabaseTest(fixture)
{
    // 手で試す日は 2030-07-24(日本時間)。締め日はその日以前で最も近い 7/20 を選ぶ
    private static readonly DateOnly Closing = new(2030, 7, 20);
    private readonly FixedClock _clock = new(new DateTimeOffset(2030, 7, 24, 10, 0, 0, TimeSpan.FromHours(9)));

    [Fact]
    public async Task 初日の手順は_書いてある順で最後まで通る()
    {
        var (admin, sales, purchasing, accounting) = (TestUser.With(Roles.Admin), TestUser.With(Roles.Sales), TestUser.With(Roles.Purchasing), TestUser.With(Roles.Accounting));
        SalesOrderUseCases Orders() => new(Sessions(sales), sales, _clock, ApprovalThreshold.Default);
        PurchaseOrderUseCases Purchases() => new(Sessions(purchasing), purchasing, _clock);
        InventoryUseCases Inventory() => new(Sessions(purchasing), _clock, purchasing);
        SupplierInvoiceUseCases SupplierInvoices() => new(Sessions(accounting), accounting, _clock);

        // 1. 管理者: マスタ
        var masters = new MasterUseCases(Sessions(admin), admin);
        await masters.RegisterWarehouseAsync(new("OB-W", "練習の倉庫"));
        await masters.RegisterProductAsync(new("OB-P", "練習の商品", "個", "STD", 200m));
        await masters.RegisterCustomerAsync(new("OB-C", "練習の得意先", Closing.Day));
        await masters.RegisterCustomerPriceAsync(new("OB-C", "OB-P", 150m, Closing, null));
        await masters.RegisterSupplierAsync(new("OB-S", "練習の仕入先", Closing.Day));
        await masters.RegisterSupplierPriceAsync(new("OB-S", "OB-P", 80m, Closing, null));

        // 2. 営業: 見積 → 受注(得意先別単価が入り、受注日は今日)
        var quotations = new QuotationUseCases(Sessions(sales), sales, _clock, ApprovalThreshold.Default);
        var quotation = await quotations.CreateAsync(new("OB-C", _clock.Today(), _clock.Today().AddDays(30), [new("OB-P", 1m)]));
        await quotations.SubmitAsync(quotation.Id);
        var quoted = await quotations.OrderAsync(quotation.Id);
        Assert.Equal((150m, _clock.Today()), (quoted.Amount, quoted.OrderedOn));

        // 3. 営業: 受注して出荷を指示すると、在庫が無いので止まる
        var order = await Orders().CreateAsync(new("OB-C", Closing, [new("OB-P", 10m)]));
        await Orders().ApproveAsync(order.Id);
        var instruct = new InstructShipment("OB-W", [new(order.Lines[0].Id, 10m)]);
        var shortage = await Assert.ThrowsAsync<BusinessRuleException>(() => Orders().InstructShipmentAsync(order.Id, instruct));
        Assert.Contains("倉庫 OB-W の在庫が足りない: OB-P は指示 10、使える数 0", shortage.Message);

        // 4. 購買: 発注 → 入荷 → 検収で在庫が入る
        var unitCost = await Purchases().UnitCostForAsync("OB-S", "OB-P", Closing);
        var purchase = await Purchases().CreateAsync(new("OB-S", "OB-W", Closing, [new("OB-P", 12m, unitCost)]));
        var goods = await Purchases().ReceiveAsync(purchase.Id, new(Closing, [new(purchase.Lines[0].Id, 12m)]));
        await Purchases().InspectAsync(goods.Id, new(Closing, [new(goods.Lines[0].Id, 12m)]));
        Assert.Equal(960m, (await Purchases().ListPurchaseRecordsAsync(purchase.Id)).Single().Amount);

        // 5. 営業: もう一度指示すると通り、確定で在庫が減る
        var shipment = await Orders().InstructShipmentAsync(order.Id, instruct);
        await Orders().ConfirmShipmentAsync(shipment.Id, new(Closing));
        Assert.Equal(2m, (await Inventory().ListStocksAsync("OB-W")).Single().OnHandQuantity);

        // 6. 経理: 締め請求 → 一部の入金
        var invoice = await new InvoiceUseCases(Sessions(accounting), _clock, accounting).CloseAsync(new("OB-C", Closing));
        await new ReceiptUseCases(Sessions(accounting), accounting, _clock).RegisterAsync(new("OB-C", _clock.Today(), 1000m));
        var afterReceipt = await new InvoiceUseCases(Sessions(accounting), _clock, accounting).GetAsync(invoice.Id);
        Assert.Equal((1650m, 650m), (afterReceipt.TotalAmount, afterReceipt.Outstanding));

        // 7. 経理: 1円違う請求書は不一致。取り消し、別の番号で正しい額を登録すると照合済
        var wrong = await SupplierInvoices().RegisterAsync(new("OB-S", "OB-1", Closing, [new(10m, 960m, 97m)]));
        Assert.Contains("差 1 円", wrong.Reason);
        await SupplierInvoices().CancelAsync(wrong.Id);
        var matched = await SupplierInvoices().RegisterAsync(new("OB-S", "OB-2", Closing, [new(10m, 960m, 96m)]));
        Assert.Equal(1056m, matched.UnpaidAmount);

        // 8. 経理: 一部を支払うと未払が減り、取り消すと戻る
        var payments = new PaymentUseCases(Sessions(accounting), accounting, _clock);
        var payment = await payments.RegisterAsync(new("OB-S", _clock.Today(), 56m));
        Assert.Equal(1000m, (await SupplierInvoices().GetAsync(matched.Id)).UnpaidAmount);
        await payments.CancelAsync(payment.Id);
        Assert.Equal(1056m, (await SupplierInvoices().GetAsync(matched.Id)).UnpaidAmount);

        // 9. 購買: 棚卸。数えた数が在庫になり、その倉庫では今日までの日付で出荷も検収もできなくなる
        var stocktake = await Inventory().StartStocktakeAsync("OB-W");
        await Inventory().CountAsync(stocktake.Id, new("OB-P", 1m));
        await Inventory().ConfirmStocktakeAsync(stocktake.Id);
        Assert.Equal(1m, (await Inventory().ListStocksAsync("OB-W")).Single().OnHandQuantity);
        await Orders().ApproveAsync(quoted.Id);
        var last = await Orders().InstructShipmentAsync(quoted.Id, new("OB-W", [new(quoted.Lines[0].Id, 1m)]));
        var tooEarly = await Assert.ThrowsAsync<BusinessRuleException>(() => Orders().ConfirmShipmentAsync(last.Id, new(_clock.Today())));
        Assert.Contains("出荷日 2030-07-24 は、倉庫 OB-W の最後の棚卸日(2030-07-24)より後", tooEarly.Message);
        var late = await Purchases().CreateAsync(new("OB-S", "OB-W", _clock.Today(), [new("OB-P", 1m, unitCost)]));
        var lateGoods = await Purchases().ReceiveAsync(late.Id, new(_clock.Today(), [new(late.Lines[0].Id, 1m)])); // 入荷は止まらない
        var uninspected = await Assert.ThrowsAsync<BusinessRuleException>(() =>
            Purchases().InspectAsync(lateGoods.Id, new(_clock.Today(), [new(lateGoods.Lines[0].Id, 1m)])));
        Assert.Contains("検収日 2030-07-24 は、倉庫 OB-W の最後の棚卸日(2030-07-24)より後", uninspected.Message);
    }
}
