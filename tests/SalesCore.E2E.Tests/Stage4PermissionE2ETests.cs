using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using SalesCore.Application;
using Xunit.Abstractions;
using static SalesCore.E2E.Tests.E2EScreens;

namespace SalesCore.E2E.Tests;

/// <summary>
/// 段階4で足した操作の、画面での権限の実効性(Day76 の完了条件。2026-12-22 本人の決定: 全18操作×4役割、結果まで)。形は段階3と同じ(<see cref="ScreenPermissions"/>)。
/// <para>
/// 期待は業務ルール集「役割」の表から、ここに書き写す(製品の <see cref="Permissions"/> から作ると、表の誤りを見逃す)。
/// 操作ごとに別の仕入先・発注・倉庫を使う(前の操作の結果に頼らない)。棚卸は倉庫ごとに1つしか実施中にできず、
/// 棚卸日(今日)以前の検収を止めるので、棚卸の操作はそれぞれ別の倉庫にする。
/// 買掛金の月次締めは段階3の「月次締め」と同じ口(<see cref="Stage3PermissionE2ETests"/>)。
/// </para>
/// </summary>
[Collection(WebCollection.Name)]
public sealed class Stage4PermissionE2ETests(WebAppFixture app, ITestOutputHelper output)
{
    private static readonly DateOnly Day = new(2026, 10, 20);

    /// <summary>役割ごとにできること(業務ルール集「役割」の表の、段階4の7行)。</summary>
    private sealed record Expected(bool ManageSupplier, bool Stocktake, bool ManageOrder, bool ReceiveGoods, bool CancelPurchase, bool MatchInvoice, bool Pay);

    private static readonly Dictionary<string, Expected> ByRole = new()
    {
        [Roles.Sales] = new(ManageSupplier: false, Stocktake: false, ManageOrder: false, ReceiveGoods: false, CancelPurchase: false, MatchInvoice: false, Pay: false),
        [Roles.Accounting] = new(ManageSupplier: false, Stocktake: false, ManageOrder: false, ReceiveGoods: false, CancelPurchase: false, MatchInvoice: true, Pay: true),
        [Roles.Purchasing] = new(ManageSupplier: false, Stocktake: true, ManageOrder: true, ReceiveGoods: true, CancelPurchase: true, MatchInvoice: false, Pay: false),
        [Roles.Admin] = new(ManageSupplier: true, Stocktake: true, ManageOrder: true, ReceiveGoods: true, CancelPurchase: true, MatchInvoice: true, Pay: true),
    };

    [Theory]
    [InlineData(Roles.Sales)]
    [InlineData(Roles.Accounting)]
    [InlineData(Roles.Purchasing)]
    [InlineData(Roles.Admin)]
    public async Task 段階4の操作は_役割の表のとおりに画面に出て_押せば結果が変わり_できない役割では変わらない(string role)
    {
        var data = await E2EData.SeedAsync(app);
        await using var provider = await ScreenPermissions.AdminServicesAsync(app, data);
        await using var scope = provider.CreateAsyncScope();
        await ScreenPermissions.AssertOpenAsync(scope.ServiceProvider, Day);
        var (operations, views) = await new Setup(data, scope.ServiceProvider).OperationsAsync(ByRole[role]);

        await using var context = await app.Browser.NewContextAsync(new() { BaseURL = app.BaseUrl });
        var page = await context.NewPageAsync();
        var failures = new RequestFailures();
        failures.Watch(page);
        try
        {
            await LogInAsync(page, data.UserOf(role));
            List<string> mismatches =
            [
                .. await ScreenPermissions.CheckOperationsAsync(page, role, operations, output),
                .. await ScreenPermissions.CheckViewsAsync(page, role, views),
            ];

            Assert.Empty(mismatches);
            Assert.Equal(21, operations.Count); // 18の操作と、一覧の登録の入口3つ
            failures.AssertNone();
        }
        catch
        {
            await SaveScreenshotsAsync($"stage4-permission-{role}", page);
            throw;
        }
        finally
        {
            output.WriteLine(app.WebLog);
        }
    }

    // 用意は管理者のユースケースで行う(画面は通さない)
    private sealed class Setup(E2EData data, IServiceProvider services)
    {
        private readonly MasterUseCases _masters = services.GetRequiredService<MasterUseCases>();
        private readonly InventoryUseCases _inventory = services.GetRequiredService<InventoryUseCases>();
        private readonly PurchaseOrderUseCases _purchasing = services.GetRequiredService<PurchaseOrderUseCases>();
        private readonly SupplierInvoiceUseCases _invoices = services.GetRequiredService<SupplierInvoiceUseCases>();
        private readonly PaymentUseCases _payments = services.GetRequiredService<PaymentUseCases>();
        private readonly string _run = data.Warehouse[1..];

        public async Task<(IReadOnlyList<ScreenOperation> Operations, IReadOnlyList<(string Url, string Ready, string? Error)> Views)> OperationsAsync(Expected expected)
        {
            // 仕入先と仕入単価
            var supplier = await SupplierAsync("A");
            await _masters.RegisterSupplierPriceAsync(new RegisterSupplierPrice(supplier, data.Bolt, 80m, new DateOnly(2025, 1, 1), null));
            var price = (await _masters.RegisterSupplierPriceAsync(new RegisterSupplierPrice(supplier, data.Tea, 30m, Day, null))).Registered;
            var newSupplier = $"N{_run}";
            var priceRow = $"tbody tr:has-text('{supplier}'):has-text('{data.Tea}')";

            // 棚卸(1つずつ別の倉庫。お茶を1つ数えてあり、ボルトは帳簿に無い)
            var toStart = await WarehouseAsync("A");
            var toCount = await StocktakeAsync("B");
            var toAdd = await StocktakeAsync("C");
            var toConfirm = await StocktakeAsync("D");
            var toStop = await StocktakeAsync("E");

            // 発注・入荷・検収
            var toCancel = await OrderAsync(supplier);
            var toReceive = await OrderAsync(supplier);
            var toInspect = await OrderAsync(supplier);
            await ReceiveAsync(toInspect);
            var toReverse = await OrderAsync(supplier);
            await InspectAsync(await ReceiveAsync(toReverse));

            // 仕入先の請求書と支払(仕入先ごとに 100円 ＋ 税10円)
            var forInvoice = await SupplierAsync("B");
            var toRematch = await InvoiceAsync(await SupplierAsync("C"), "Unmatched");
            await PurchaseAsync(toRematch.SupplierCode); // 登録の後に仕入が立ち、照合し直すと一致する
            var toDrop = await InvoiceAsync(await SupplierAsync("D"), "Unmatched");
            var toPay = await MatchedAsync("E");
            var paid = await _payments.RegisterAsync(new RegisterPayment((await MatchedAsync("F")).SupplierCode, Day, 110m));

            IReadOnlyList<ScreenOperation> operations =
            [
                new("仕入先の登録", expected.ManageSupplier, "/masters/suppliers", "#supplier-code", Ready: $"tbody tr:has-text('{supplier}')",
                    Press: async page =>
                    {
                        await page.FillAsync("#supplier-code", newSupplier);
                        await page.FillAsync("#supplier-name", "E2E 新しい仕入先");
                        await RegisterAsync(page);
                    },
                    Done: "p[role=status]",
                    Changed: async () => (await _masters.ListSuppliersAsync()).Any(s => s.Code == newSupplier)),
                new("仕入単価の登録", expected.ManageSupplier, "/masters/supplier-prices", "#unit-cost", Ready: priceRow,
                    Press: async page =>
                    {
                        await SelectAsync(page, "#price-supplier", supplier);
                        await SelectAsync(page, "#price-product", data.Bolt);
                        await page.FillAsync("#unit-cost", "99");
                        await page.FillAsync("#valid-from", "2026-10-21");
                        await RegisterAsync(page);
                    },
                    Done: "p[role=status]",
                    Changed: async () => (await _masters.ListSupplierPricesAsync()).Any(p => p.SupplierCode == supplier && p.ProductCode == data.Bolt && p.UnitCost == 99m)),
                new("仕入単価の無効化", expected.ManageSupplier, "/masters/supplier-prices", $"{priceRow} button.invalidate", Ready: priceRow,
                    Press: async page =>
                    {
                        await page.ClickAsync($"{priceRow} button.invalidate");
                        await page.ClickAsync($"{priceRow} button.confirm-invalidate");
                    },
                    Done: "p[role=status]",
                    Changed: async () => !(await _masters.ListSupplierPricesAsync()).Single(p => p.Id == price.Id).IsActive),

                new("棚卸の開始", expected.Stocktake, "/inventory/stocktakes", "#warehouse", Ready: $"tbody tr:has-text('{toCount.WarehouseCode}')",
                    Press: async page =>
                    {
                        await SelectAsync(page, "#warehouse", toStart);
                        await page.GetByRole(AriaRole.Button, new() { Name = "始める" }).ClickAsync();
                    },
                    Done: "dd.status",
                    Changed: async () => (await _inventory.ListStocktakesAsync()).Any(s => s.WarehouseCode == toStart)),
                new("棚卸で数える", expected.Stocktake, $"/inventory/stocktakes/{toCount.Id}", "button.count", Ready: "dd.status",
                    Press: async page =>
                    {
                        await page.FillAsync($"#counted-{data.Tea}", "7");
                        await page.ClickAsync("button.count");
                    },
                    Done: "p[role=status]",
                    Changed: async () => (await _inventory.GetStocktakeAsync(toCount.Id)).Lines.Single().CountedQuantity == 7m),
                new("棚卸に帳簿に無い商品を足す", expected.Stocktake, $"/inventory/stocktakes/{toAdd.Id}", "#add-product", Ready: "dd.status",
                    Press: async page =>
                    {
                        await SelectAsync(page, "#add-product", data.Bolt);
                        await page.FillAsync("#add-quantity", "3");
                        await page.PressAsync("#add-quantity", "Tab"); // 欄を出るまで、ボタンは押せない
                        await page.GetByRole(AriaRole.Button, new() { Name = "足す" }).ClickAsync();
                    },
                    Done: "p[role=status]",
                    Changed: async () => (await _inventory.GetStocktakeAsync(toAdd.Id)).Lines.Any(l => l.ProductCode == data.Bolt)),
                new("棚卸の確定", expected.Stocktake, $"/inventory/stocktakes/{toConfirm.Id}", "button.confirm", Ready: "dd.status",
                    Press: page => page.ClickAsync("button.confirm"), Done: "p[role=status]",
                    Changed: async () => (await _inventory.GetStocktakeAsync(toConfirm.Id)).Status == "確定"),
                new("棚卸の中止", expected.Stocktake, $"/inventory/stocktakes/{toStop.Id}", "button.cancel-stocktake", Ready: "dd.status",
                    Press: page => page.ClickAsync("button.cancel-stocktake"), Done: "p[role=status]",
                    Changed: async () => (await _inventory.GetStocktakeAsync(toStop.Id)).Status == "中止"),

                new("発注の一覧の登録の入口", expected.ManageOrder, "/purchase-orders", "a.new-purchase-order", Ready: $"tbody tr:has-text('{supplier}')"),
                new("発注の登録", expected.ManageOrder, "/purchase-orders/new", "#supplier",
                    Press: async page =>
                    {
                        await SelectAsync(page, "#supplier", supplier);
                        await SelectAsync(page, "#warehouse", data.Warehouse);
                        await page.FillAsync("#ordered-on", "2026-10-20");
                        await SelectAsync(page, "#product-0", data.Bolt);
                        await Assertions.Expect(page.Locator("#unit-cost-0")).Not.ToHaveValueAsync("");
                        await page.FillAsync("#quantity-0", "7");
                        await RegisterAsync(page);
                    },
                    Done: "dd.status",
                    Changed: async () => (await _purchasing.ListAsync()).Any(o => o.SupplierCode == supplier && o.Amount == 560m)),
                new("発注の取消", expected.ManageOrder, $"/purchase-orders/{toCancel.Id}", "button.cancel", Ready: "dd.status",
                    Press: page => page.ClickAsync("button.cancel"), Done: "p[role=status]",
                    Changed: async () => (await _purchasing.GetAsync(toCancel.Id)).Status == "Cancelled"),
                new("入荷", expected.ReceiveGoods, $"/purchase-orders/{toReceive.Id}", "button.receive", Ready: "dd.status",
                    Press: async page =>
                    {
                        await page.FillAsync("#receive-0", "1");
                        await page.FillAsync("#received-on", "2026-10-20");
                        await page.ClickAsync("button.receive");
                    },
                    Done: "p[role=status]",
                    Changed: async () => (await _purchasing.ListReceiptsAsync(toReceive.Id)).Count == 1),
                new("検収", expected.ReceiveGoods, $"/purchase-orders/{toInspect.Id}", "button.inspect", Ready: "dd.status",
                    Press: async page =>
                    {
                        await page.FillAsync("#accept-0-0", "1");
                        await page.FillAsync("#inspected-on-0", "2026-10-20");
                        await page.ClickAsync("button.inspect");
                    },
                    Done: "p[role=status]",
                    Changed: async () => (await _purchasing.ListReceiptsAsync(toInspect.Id)).Single().Status == "Inspected"),
                new("仕入の取消", expected.CancelPurchase, $"/purchase-orders/{toReverse.Id}", "button.cancel-purchase", Ready: "dd.status",
                    Press: page => page.ClickAsync("button.cancel-purchase"), Done: "p[role=status]",
                    Changed: async () => (await _purchasing.ListPurchaseRecordsAsync(toReverse.Id)).Any(r => r.IsCancelled)),

                new("仕入先の請求書の一覧の登録の入口", expected.MatchInvoice, "/supplier-invoices", "a.new-supplier-invoice", Ready: $"tbody tr:has-text('{toDrop.SupplierCode}')"),
                new("仕入先の請求書の登録", expected.MatchInvoice, "/supplier-invoices/new", "#supplier-invoice-number",
                    Press: async page =>
                    {
                        await SelectAsync(page, "#supplier", forInvoice);
                        await page.FillAsync("#supplier-invoice-number", "NEW-1");
                        await page.FillAsync("#closing-date", "2026-10-31");
                        await page.FillAsync("#taxable-0", "100");
                        await page.FillAsync("#tax-0", "10");
                        await page.GetByRole(AriaRole.Button, new() { Name = "登録して照合する" }).ClickAsync();
                    },
                    Done: "dd.status",
                    Changed: async () => (await _invoices.ListAsync()).Any(i => i.SupplierCode == forInvoice)),
                new("仕入先の請求書の照合し直し", expected.MatchInvoice, $"/supplier-invoices/{toRematch.Id}", "button.rematch", Ready: "dd.status",
                    Press: page => page.ClickAsync("button.rematch"), Done: "p[role=status]",
                    Changed: async () => (await _invoices.GetAsync(toRematch.Id)).Status == "Matched"),
                new("仕入先の請求書の取消", expected.MatchInvoice, $"/supplier-invoices/{toDrop.Id}", "button.cancel", Ready: "dd.status",
                    Press: page => page.ClickAsync("button.cancel"), Done: "p[role=status]",
                    Changed: async () => (await _invoices.GetAsync(toDrop.Id)).Status == "Cancelled"),

                new("支払の一覧の登録の入口", expected.Pay, "/payments", "a.new-payment", Ready: $"table.payments tr:has-text('{paid.SupplierCode}')"),
                new("支払の登録", expected.Pay, "/payments/new", "#amount",
                    Press: async page =>
                    {
                        await SelectAsync(page, "#supplier", toPay.SupplierCode);
                        await page.FillAsync("#paid-on", "2026-10-21");
                        await page.FillAsync("#amount", "50");
                        await RegisterAsync(page);
                    },
                    Done: "dd.status",
                    Changed: async () => (await _payments.ListAsync()).Any(p => p.SupplierCode == toPay.SupplierCode && p.Amount == 50m)),
                new("支払の取消", expected.Pay, $"/payments/{paid.Id}", "button.cancel", Ready: "dd.status",
                    Press: async page =>
                    {
                        await page.ClickAsync("button.cancel");
                        await page.ClickAsync("button.confirm-cancel");
                    },
                    Done: "a.reverses",
                    Changed: async () => (await _payments.GetAsync(paid.Id)).IsCancelled),
            ];

            // 参照の URL(詳細の画面は、上の操作でも全員が開く。口が無くても dd.status を待つ)
            IReadOnlyList<(string, string, string?)> views =
            [
                ("/masters/suppliers", $"tbody tr:has-text('{supplier}')", null),
                ("/masters/supplier-prices", priceRow, null),
                ("/inventory/stocks", $"tbody tr:has-text('{data.Warehouse}')", null),
                ($"/inventory/stocks/{Uri.EscapeDataString(data.Warehouse)}/{Uri.EscapeDataString(data.Bolt)}", "tbody tr", null),
                ("/inventory/stocktakes", $"tbody tr:has-text('{toCount.WarehouseCode}')", null),
                ("/purchase-orders", $"tbody tr:has-text('{supplier}')", null),
                ("/supplier-invoices", $"tbody tr:has-text('{toDrop.SupplierCode}')", null),
                ("/payments", $"table.payments tr:has-text('{paid.SupplierCode}')", null),
                ($"/payable-balances/{Uri.EscapeDataString(supplier)}", "table.history", null),
                .. operations.Where(o => o.Ready == "dd.status").Select(o => (o.Url, "dd.status", (string?)null)),
            ];
            return (operations, views);
        }

        private static Task RegisterAsync(IPage page) => page.GetByRole(AriaRole.Button, new() { Name = "登録", Exact = true }).ClickAsync();

        private async Task<string> SupplierAsync(string mark) =>
            (await _masters.RegisterSupplierAsync(new RegisterSupplier($"S{_run}{mark}", $"E2E 仕入先{mark}", 31))).Code;

        private async Task<string> WarehouseAsync(string mark) =>
            (await _masters.RegisterWarehouseAsync(new RegisterWarehouse($"T{_run}{mark}", $"E2E 棚卸の倉庫{mark}"))).Code;

        private async Task<StocktakeView> StocktakeAsync(string mark)
        {
            var stocktake = await _inventory.StartStocktakeAsync(await WarehouseAsync(mark));
            return await _inventory.CountAsync(stocktake.Id, new CountStocktakeLine(data.Tea, 1m));
        }

        // ボルト1箱を 100円で
        private Task<PurchaseOrderView> OrderAsync(string supplier) =>
            _purchasing.CreateAsync(new CreatePurchaseOrder(supplier, data.Warehouse, Day, [new CreatePurchaseOrderLine(data.Bolt, 1m, 100m)]));

        private Task<GoodsReceiptView> ReceiveAsync(PurchaseOrderView order) =>
            _purchasing.ReceiveAsync(order.Id, new ReceiveGoods(Day, [new ReceiveGoodsLine(order.Lines[0].Id, 1m)]));

        private Task<GoodsReceiptView> InspectAsync(GoodsReceiptView receipt) =>
            _purchasing.InspectAsync(receipt.Id, new InspectGoods(Day, [new InspectGoodsLine(receipt.Lines[0].Id, 1m)]));

        // 仕入を立てる(発注 → 入荷 → 検収)
        private async Task PurchaseAsync(string supplier) => await InspectAsync(await ReceiveAsync(await OrderAsync(supplier)));

        // 10月締めの請求書(100円 ＋ 税10円)。仕入があれば照合済、無ければ不一致
        private async Task<SupplierInvoiceView> InvoiceAsync(string supplier, string status)
        {
            var invoice = await _invoices.RegisterAsync(new RegisterSupplierInvoice(supplier, "INV-1", new DateOnly(2026, 10, 31), [new SupplierInvoiceTaxLineInput(10m, 100m, 10m)]));
            Assert.Equal(status, invoice.Status);
            return invoice;
        }

        private async Task<SupplierInvoiceView> MatchedAsync(string mark)
        {
            var supplier = await SupplierAsync(mark);
            await PurchaseAsync(supplier);
            return await InvoiceAsync(supplier, "Matched");
        }
    }
}
