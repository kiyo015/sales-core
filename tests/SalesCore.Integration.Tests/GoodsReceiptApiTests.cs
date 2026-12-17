using System.Net;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using SalesCore.Application;
using SalesCore.Domain;

namespace SalesCore.Integration.Tests;

/// <summary>
/// 入荷・検収と仕入の API(Day70 の完了条件: 分割入荷と検収で、仕入の額と在庫の数が手で計算した表と一致する)。
/// 規則の定義元は業務ルール集「5. 購買」(2026-12-14 本人の決定: 仕入日は検収日、不合格と取り消した仕入の数は発注の残りに戻す、
/// 消費税は仕入先の請求書で丸める(仕入は税抜・明細に税率)、取消は購買と管理者・赤伝は取り消した日、棚卸中は検収だけ止める、
/// 入荷日と検収日は入力し今日まで)。Domain の決まりは <c>GoodsReceiptTests</c>。
/// 今日は日本時間の 2030-07-01 0:30(UTC ではまだ 6/30)。日付を UTC で決める誤りが見えるように。
/// 倉庫 W01 の在庫はボルト(P001・標準 10%) 2、お茶(P002・軽減 8%) 0。棚卸日は 2000-01-01。
/// </summary>
public sealed class GoodsReceiptApiTests(DatabaseFixture fixture) : ApiTest(fixture)
{
    private static readonly DateOnly Today = new(2030, 7, 1);

    private static DateOnly D(int month, int day) => new(2030, month, day);

    private async Task<HttpClient> SeedAsync()
    {
        Now = new DateTimeOffset(2030, 7, 1, 0, 30, 0, TimeSpan.FromHours(9));
        User = TestUser.With(Roles.Purchasing);
        var scenario = new TestScenario(Db);
        var m = await scenario.SeedMastersAsync(withStock: false);
        await scenario.AddStockAsync(m.Warehouse, (m.StandardProduct, 2m));
        Db.Add(new Supplier("S001", "部品メーカー", 31));
        await scenario.EndRequestAsync();
        return Api();
    }

    // ボルト10(単価80)とお茶6(単価33.33)の発注(6/28)
    private static Task<PurchaseOrderView> OrderAsync(HttpClient api) =>
        Send<PurchaseOrderView>(api, "/purchase-orders",
            new CreatePurchaseOrder("S001", "W01", D(6, 28), [new("P001", 10m, 80m), new("P002", 6m, 33.33m)]), HttpStatusCode.Created);

    // 発注の明細の順に今回の入荷数。0 の明細は今回は入れない
    private static Task<GoodsReceiptView> ReceiveAsync(HttpClient api, PurchaseOrderView order, DateOnly receivedOn, params decimal[] quantities) =>
        Send<GoodsReceiptView>(api, $"/purchase-orders/{order.Id}/receipts",
            new ReceiveGoods(receivedOn, order.Lines.Select((l, i) => new ReceiveGoodsLine(l.Id, quantities[i])).Where(l => l.Quantity > 0m).ToList()),
            HttpStatusCode.Created);

    // 入荷の明細の順に合格の数
    private static InspectGoods Inspection(GoodsReceiptView receipt, DateOnly inspectedOn, params decimal[] accepted) =>
        new(inspectedOn, receipt.Lines.Select((l, i) => new InspectGoodsLine(l.Id, accepted[i])).ToList());

    private static Task<GoodsReceiptView> InspectAsync(HttpClient api, GoodsReceiptView receipt, DateOnly inspectedOn, params decimal[] accepted) =>
        Send<GoodsReceiptView>(api, $"/goods-receipts/{receipt.Id}/inspect", Inspection(receipt, inspectedOn, accepted));

    private async Task<List<(string Product, decimal OnHand)>> StocksAsync() =>
        (await Db.Stocks.AsNoTracking().Include(s => s.Product).OrderBy(s => s.Product.Code).ToListAsync())
            .Select(s => (s.Product.Code, s.OnHandQuantity)).ToList();

    // 履歴から計算し直した在庫(商品ごとの入出庫の合計)
    private async Task<List<(string Product, decimal OnHand)>> StocksFromHistoryAsync() =>
        (await Db.StockMovements.AsNoTracking().GroupBy(m => m.Product.Code).Select(g => new { g.Key, Sum = g.Sum(m => m.Quantity) }).ToListAsync())
            .OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => (s.Key, s.Sum)).ToList();

    // 完了条件。分割入荷2回・検収2回(不合格あり)。手で計算した表:
    // | 検収 | 検収日 | ボルト(80円) | お茶(33.33円) | 仕入の額 |
    // | 1回目 | 6/30 | 入荷6・合格6 → 480 | 入荷6・合格5 → 166.65 → 167 | 647 |
    // | 2回目 | 7/1 | 入荷4・合格3 → 240 | 入荷1・合格1 → 33.33 → 33 | 273 |
    // 在庫: ボルト 2 + 6 + 3 = 11、お茶 0 + 5 + 1 = 6。発注の入荷の累計: ボルト 9(残り1)、お茶 6(残り0)
    [Fact]
    public async Task 分割入荷と検収で_仕入の額と在庫の数が手で計算した表と一致する()
    {
        var api = await SeedAsync();
        var order = await OrderAsync(api);

        var first = await ReceiveAsync(api, order, D(6, 29), 6m, 6m);
        Assert.Matches(@"^GR-\d{6}$", first.Number);
        Assert.Equal(("Received", D(6, 29), (DateOnly?)null, (long?)null), (first.Status, first.ReceivedOn, first.InspectedOn, first.PurchaseRecordId));
        Assert.Equal([("P001", 2m)], await StocksAsync()); // 入荷だけでは在庫も仕入も動かない(仕入日は検収日)
        Assert.False(await Db.PurchaseRecords.AnyAsync());

        var inspected1 = await InspectAsync(api, first, D(6, 30), 6m, 5m);
        var second = await ReceiveAsync(api, order, Today, 4m, 1m); // お茶は不合格の1が残りに戻ったので、再納品の1を入荷できる
        var inspected2 = await InspectAsync(api, second, Today, 3m, 1m);

        var record1 = await Get<PurchaseRecordView>(api, $"/purchase-records/{inspected1.PurchaseRecordId}");
        var record2 = await Get<PurchaseRecordView>(api, $"/purchase-records/{inspected2.PurchaseRecordId}");
        Assert.Matches(@"^PU-\d{6}$", record1.Number);
        Assert.Equal((first.Id, "S001", "W01", D(6, 30), false, (long?)null, 647m),
            (record1.GoodsReceiptId, record1.SupplierCode, record1.WarehouseCode, record1.RecordedOn, record1.IsCancelled, record1.ReversesId, record1.Amount));
        Assert.Equal([new PurchaseRecordLineView("P001", 6m, 80m, 10m, 480m), new PurchaseRecordLineView("P002", 5m, 33.33m, 8m, 167m)], record1.Lines);
        Assert.Equal((Today, 273m), (record2.RecordedOn, record2.Amount));
        Assert.Equal([new PurchaseRecordLineView("P001", 3m, 80m, 10m, 240m), new PurchaseRecordLineView("P002", 1m, 33.33m, 8m, 33m)], record2.Lines);

        Assert.Equal([("P001", 11m), ("P002", 6m)], await StocksAsync());
        Assert.Equal(await StocksAsync(), await StocksFromHistoryAsync());
        var purchases = await Db.StockMovements.AsNoTracking().Where(m => m.PurchaseRecordLine != null).OrderBy(m => m.Id)
            .Select(m => new { m.Product.Code, m.Quantity, m.Reason, m.MovedOn }).ToListAsync();
        Assert.Equal(
            [("P001", 6m, D(6, 30)), ("P002", 5m, D(6, 30)), ("P001", 3m, Today), ("P002", 1m, Today)],
            purchases.Select(p => (p.Code, p.Quantity, p.MovedOn)));
        Assert.All(purchases, p => Assert.Equal(StockMovementReason.Purchase, p.Reason));
        var inventory = new InventoryUseCases(Sessions(User!), Clock, User!);
        Assert.Equal([("棚卸の調整", 2m), ("仕入", 8m), ("仕入", 11m)], (await inventory.ListMovementsAsync("W01", "P001")).Select(m => (m.Reason, m.Balance)));

        var read = await Get<PurchaseOrderView>(api, $"/purchase-orders/{order.Id}");
        Assert.Equal(("PartiallyReceived", 9m, 1m, 6m, 0m),
            (read.Status, read.Lines[0].ReceivedQuantity, read.Lines[0].RemainingQuantity, read.Lines[1].ReceivedQuantity, read.Lines[1].RemainingQuantity));
        Assert.Equal( // 入荷数/合格の数
            [("Inspected", (DateOnly?)D(6, 30), "6/6,6/5"), ("Inspected", Today, "4/3,1/1")],
            (await Get<List<GoodsReceiptView>>(api, $"/purchase-orders/{order.Id}/receipts"))
                .Select(r => (r.Status, r.InspectedOn, string.Join(",", r.Lines.Select(l => $"{l.Quantity:0.###}/{l.AcceptedQuantity:0.###}")))));
    }

    // 取消は赤黒。赤伝は取り消した日(日本時間の今日)で、入庫を打ち消す出庫を作り、取り消した数を発注の残りに戻す(2026-12-14 本人の決定)
    [Fact]
    public async Task 仕入の取消は今日の赤伝で入庫を打ち消し_発注の残りに戻し_2度は取り消せない()
    {
        var api = await SeedAsync();
        var order = await OrderAsync(api);
        var receipt = await ReceiveAsync(api, order, D(6, 29), 10m, 6m);
        var inspected = await InspectAsync(api, receipt, D(6, 30), 10m, 5m);

        var reversal = await Send<PurchaseRecordView>(api, $"/purchase-records/{inspected.PurchaseRecordId}/cancel", expected: HttpStatusCode.Created);

        Assert.Matches(@"^PU-\d{6}$", reversal.Number);
        Assert.Equal((receipt.Id, Today, false, inspected.PurchaseRecordId, -800m - 167m),
            (reversal.GoodsReceiptId, reversal.RecordedOn, reversal.IsCancelled, reversal.ReversesId, reversal.Amount));
        Assert.Equal([new PurchaseRecordLineView("P001", -10m, 80m, 10m, -800m), new PurchaseRecordLineView("P002", -5m, 33.33m, 8m, -167m)], reversal.Lines);
        Assert.True((await Get<PurchaseRecordView>(api, $"/purchase-records/{inspected.PurchaseRecordId}")).IsCancelled);
        Assert.Equal([("P001", 2m), ("P002", 0m)], await StocksAsync());
        Assert.Equal(await StocksAsync(), await StocksFromHistoryAsync());
        Assert.Equal(2, await Db.StockMovements.CountAsync(m => m.Reason == StockMovementReason.PurchaseCancellation && m.MovedOn == Today));
        var inventory = new InventoryUseCases(Sessions(User!), Clock, User!);
        Assert.Equal(["棚卸の調整", "仕入", "仕入の取消"], (await inventory.ListMovementsAsync("W01", "P001")).Select(m => m.Reason));
        var read = await Get<PurchaseOrderView>(api, $"/purchase-orders/{order.Id}");
        Assert.Equal(("Ordered", 0m, 0m), (read.Status, read.Lines[0].ReceivedQuantity, read.Lines[1].ReceivedQuantity)); // 全部戻れば発注済

        // 入荷の仕入は元の仕入(赤伝ではない。読み直しで2件にならない)
        Assert.Equal(inspected.PurchaseRecordId, (await Get<GoodsReceiptView>(api, $"/goods-receipts/{receipt.Id}")).PurchaseRecordId);
        await AssertProblem(api, $"/purchase-records/{inspected.PurchaseRecordId}/cancel", HttpStatusCode.Conflict);
        await AssertProblem(api, $"/purchase-records/{reversal.Id}/cancel", HttpStatusCode.Conflict);
        Assert.Equal(2, await Db.PurchaseRecords.CountAsync());
    }

    // 税率は検収日の税率を写す(入荷日でも今日でもない)。標準の税率を 7/1 から 12% に改定した時、6/30 の検収は 10%
    [Fact]
    public async Task 仕入の税率は検収日の税率で_改定の前日と当日で変わる()
    {
        var api = await SeedAsync();
        await Db.Database.ExecuteSqlAsync(
            $"UPDATE tax_rates SET valid_to = {D(6, 30)} WHERE valid_to IS NULL AND tax_category_id = (SELECT id FROM tax_categories WHERE code = 'STD')");
        Db.Add(new TaxRatePeriod(await Db.TaxCategories.SingleAsync(t => t.Code == "STD"), TaxRate.Of(12m), Today));
        await Db.SaveChangesAsync();
        var order = await OrderAsync(api);

        var before = await InspectAsync(api, await ReceiveAsync(api, order, D(6, 29), 2m, 0m), D(6, 30), 2m);
        var on = await InspectAsync(api, await ReceiveAsync(api, order, D(6, 29), 1m, 0m), Today, 1m);

        Assert.Equal(10m, (await Get<PurchaseRecordView>(api, $"/purchase-records/{before.PurchaseRecordId}")).Lines.Single().TaxRate);
        Assert.Equal(12m, (await Get<PurchaseRecordView>(api, $"/purchase-records/{on.PurchaseRecordId}")).Lines.Single().TaxRate);
    }

    // 分割入荷の仕入の額は累計差分(業務ルール集「1.」)。仕入の累計は発注の明細に保存し、次の検収と取消で使う。
    // お茶(33.33円)を1個ずつ2回検収 → 33・34(66.66 → 67 から 33 を引く)。2回目を取り消すと累計 2 → 1 で 33 − 67 = −34
    [Fact]
    public async Task 分割入荷の仕入の額は保存した累計からの差分で_取消も累計差分()
    {
        var api = await SeedAsync();
        var order = await OrderAsync(api);

        var first = await InspectAsync(api, await ReceiveAsync(api, order, D(6, 29), 0m, 1m), D(6, 30), 1m);
        var second = await InspectAsync(api, await ReceiveAsync(api, order, D(6, 29), 0m, 1m), D(6, 30), 1m);
        var reversal = await Send<PurchaseRecordView>(api, $"/purchase-records/{second.PurchaseRecordId}/cancel", expected: HttpStatusCode.Created);

        Assert.Equal(
            [33m, 34m, -34m],
            [
                (await Get<PurchaseRecordView>(api, $"/purchase-records/{first.PurchaseRecordId}")).Amount,
                (await Get<PurchaseRecordView>(api, $"/purchase-records/{second.PurchaseRecordId}")).Amount,
                reversal.Amount,
            ]);
        Assert.Equal(1m, await Db.Set<PurchaseOrderLine>().AsNoTracking().Where(l => l.Product.Code == "P002").Select(l => l.PurchasedQuantity).SingleAsync());
    }

    [Fact]
    public async Task 取消で実在庫が足りなければ_409で何も変えない()
    {
        var api = await SeedAsync();
        var order = await OrderAsync(api);
        var receipt = await ReceiveAsync(api, order, Today, 0m, 6m);
        var inspected = await InspectAsync(api, receipt, Today, 6m);
        var tea = await Db.Stocks.Include(s => s.Product).Include(s => s.Warehouse).SingleAsync(s => s.Product.Code == "P002");
        Db.Add(tea.Move(-1m, StockMovementReason.StocktakeAdjustment, Today)); // お茶を1つ減らした(棚卸の調整の代わり)
        await Db.SaveChangesAsync();

        var problem = await AssertProblem(api, $"/purchase-records/{inspected.PurchaseRecordId}/cancel", HttpStatusCode.Conflict);

        Assert.Contains("実在庫が負になる", problem.Detail);
        Assert.Equal([("P001", 2m), ("P002", 5m)], await StocksAsync());
        Assert.False((await Get<PurchaseRecordView>(api, $"/purchase-records/{inspected.PurchaseRecordId}")).IsCancelled);
        Assert.Equal(1, await Db.PurchaseRecords.CountAsync());
    }

    // 全部不合格なら仕入は立たず、在庫も動かない。全部戻った発注は取り消せる
    [Fact]
    public async Task 全部不合格の検収は仕入を立てず_発注は発注済に戻って取り消せる()
    {
        var api = await SeedAsync();
        var order = await OrderAsync(api);
        var receipt = await ReceiveAsync(api, order, Today, 10m, 6m);

        var inspected = await InspectAsync(api, receipt, Today, 0m, 0m);

        Assert.Equal(("Inspected", (long?)null), (inspected.Status, inspected.PurchaseRecordId));
        Assert.False(await Db.PurchaseRecords.AnyAsync());
        Assert.Equal([("P001", 2m)], await StocksAsync());
        Assert.Equal("Cancelled", (await Send<PurchaseOrderView>(api, $"/purchase-orders/{order.Id}/cancel")).Status);
    }

    // 棚卸中は検収だけ止める(2026-12-14 本人の決定。入荷は在庫を動かさない)。棚卸日以前の検収日と、棚卸日の当日の取消も止まる
    [Fact]
    public async Task 実施中の棚卸がある倉庫では検収だけ止まり_棚卸日以前の検収日と取消も止まる()
    {
        var api = await SeedAsync();
        var order = await OrderAsync(api);
        var done = await InspectAsync(api, await ReceiveAsync(api, order, D(6, 29), 1m, 0m), D(6, 29), 1m);
        var inventory = new InventoryUseCases(Sessions(User!), Clock, User!);
        var stocktake = await inventory.StartStocktakeAsync("W01");

        var receipt = await ReceiveAsync(api, order, D(6, 30), 9m, 0m); // 入荷は棚卸中でも受け付ける
        var inProgress = await AssertProblem(api, $"/goods-receipts/{receipt.Id}/inspect", HttpStatusCode.Conflict, Inspection(receipt, D(6, 30), 9m));
        await inventory.CountAsync(stocktake.Id, new CountStocktakeLine("P001", 3m));
        await inventory.ConfirmStocktakeAsync(stocktake.Id); // 棚卸日 7/1(日本時間の今日)
        var countedOn = await AssertProblem(api, $"/goods-receipts/{receipt.Id}/inspect", HttpStatusCode.Conflict, Inspection(receipt, Today, 9m));
        var cancel = await AssertProblem(api, $"/purchase-records/{done.PurchaseRecordId}/cancel", HttpStatusCode.Conflict);

        Assert.Equal("倉庫 W01 は棚卸の実施中。棚卸を確定か中止してから。", inProgress.Detail);
        Assert.Contains("検収日 2030-07-01", countedOn.Detail);
        Assert.Contains("最後の棚卸日(2030-07-01)", cancel.Detail);
        Assert.Equal("Received", (await Get<GoodsReceiptView>(api, $"/goods-receipts/{receipt.Id}")).Status);
        Assert.Equal(1, await Db.PurchaseRecords.CountAsync());
    }

    // 省いた入力を既定値(0001-01-01・0)にしない。入荷日・検収日は日本時間の今日まで(2026-12-14 本人の決定)
    [Fact]
    public async Task 入荷日_検収日_合格の数を省くと400で_明日の日付も400で拒む()
    {
        var api = await SeedAsync();
        var order = await OrderAsync(api);
        var receipt = await ReceiveAsync(api, order, Today, 10m, 0m);
        var lines = order.Lines.Take(1).Select(l => new { PurchaseOrderLineId = l.Id, Quantity = 1m }).ToArray();

        var noReceivedOn = await AssertProblem(api, $"/purchase-orders/{order.Id}/receipts", HttpStatusCode.BadRequest, new { Lines = lines });
        var tomorrow = await AssertProblem(api, $"/purchase-orders/{order.Id}/receipts", HttpStatusCode.BadRequest,
            new ReceiveGoods(Today.AddDays(1), [new(order.Lines[0].Id, 1m)]));
        var noInspectedOn = await AssertProblem(api, $"/goods-receipts/{receipt.Id}/inspect", HttpStatusCode.BadRequest,
            new { Lines = new[] { new { GoodsReceiptLineId = receipt.Lines[0].Id, AcceptedQuantity = 10m } } });
        var noAccepted = await AssertProblem(api, $"/goods-receipts/{receipt.Id}/inspect", HttpStatusCode.BadRequest,
            new { InspectedOn = Today, Lines = new[] { new { GoodsReceiptLineId = receipt.Lines[0].Id } } });
        var inspectTomorrow = await AssertProblem(api, $"/goods-receipts/{receipt.Id}/inspect", HttpStatusCode.BadRequest,
            Inspection(receipt, Today.AddDays(1), 10m));

        Assert.Equal("入荷日を入れる。", noReceivedOn.Detail);
        Assert.Contains("2030-07-02", tomorrow.Detail);
        Assert.Equal("検収日を入れる。", noInspectedOn.Detail);
        Assert.Contains("合格の数を入れる", noAccepted.Detail);
        Assert.Contains("2030-07-02", inspectTomorrow.Detail);
        Assert.Equal(1, await Db.Set<GoodsReceipt>().CountAsync());
        Assert.Equal("Received", (await Get<GoodsReceiptView>(api, $"/goods-receipts/{receipt.Id}")).Status);
    }

    // 入荷の超過は 409 で、どの商品かを出す(明細の商品を読み込む。PR #43 の AIレビュー)
    [Fact]
    public async Task 発注の残りを超える入荷は409で商品と残りを出し_ほかの発注の明細と無いものは400か404()
    {
        var api = await SeedAsync();
        var order = await OrderAsync(api);
        var other = await OrderAsync(api);
        await ReceiveAsync(api, order, Today, 7m, 0m);

        var over = await AssertProblem(api, $"/purchase-orders/{order.Id}/receipts", HttpStatusCode.Conflict,
            new ReceiveGoods(Today, [new(order.Lines[0].Id, 3.001m)]));
        var otherLine = await AssertProblem(api, $"/purchase-orders/{order.Id}/receipts", HttpStatusCode.BadRequest,
            new ReceiveGoods(Today, [new(other.Lines[0].Id, 1m)]));

        Assert.Contains("P001 は発注の数量を超えて入荷できない(入荷 3.001、残り 3)", over.Detail);
        Assert.Contains($"{other.Lines[0].Id}", otherLine.Detail);
        await AssertProblem(api, "/purchase-orders/999999999/receipts", HttpStatusCode.NotFound, new ReceiveGoods(Today, [new(1, 1m)]));
        Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync("/purchase-orders/999999999/receipts")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync("/goods-receipts/999999999")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync("/purchase-records/999999999")).StatusCode);
        await AssertProblem(api, "/goods-receipts/999999999/inspect", HttpStatusCode.NotFound, new InspectGoods(Today, []));
        await AssertProblem(api, "/purchase-records/999999999/cancel", HttpStatusCode.NotFound);
    }

    // ── 同時の操作 ──
    // 状態の変わらない入荷どうし(一部入荷の発注に、別の明細を同時に入荷)。発注の行は変わらず、明細の版数もぶつからないが、
    // 明細の変更で発注の版数を上げる(TouchRoots)ので後の方が止まる。止めないと、両方が「一部入荷」のまま全部入荷する
    [Fact]
    public async Task 同じ発注への同時の入荷は_別の明細でも後の方が版数で止まる()
    {
        var api = await SeedAsync();
        var order = await OrderAsync(api);
        await ReceiveAsync(api, order, Today, 1m, 0m);
        await using var stale = CreateAnotherSession();
        var staleOrder = await stale.PurchaseOrders.Include(o => o.Lines).ThenInclude(l => l.Product).SingleAsync(o => o.Id == order.Id);

        await ReceiveAsync(api, order, Today, 9m, 0m); // ボルトの残り
        stale.Add(staleOrder.Receive(Today, [new(staleOrder.Lines[1], 6m)], Today)); // お茶の残り。古い発注では状態は一部入荷のまま

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => stale.SaveChangesAsync());
    }

    // 同時の取消は2つの守りが重なる: 元の仕入の版数と、赤伝は元の仕入を1つだけ指す一意インデックス(先に効くのは一意インデックス。入金の取消と同じ)
    [Fact]
    public async Task 同じ入荷の同時の検収と_同じ仕入の同時の取消は_後の方が止まる()
    {
        var api = await SeedAsync();
        var order = await OrderAsync(api);
        var receipt = await ReceiveAsync(api, order, Today, 10m, 0m);
        await using var stale = CreateAnotherSession();
        var staleReceipt = await stale.Set<GoodsReceipt>().Include(r => r.Lines).ThenInclude(l => l.OrderLine).ThenInclude(l => l.Product)
            .Include(r => r.PurchaseOrder).ThenInclude(o => o.Lines).Include(r => r.PurchaseOrder.Supplier)
            .SingleAsync(r => r.Id == receipt.Id);

        var inspected = await InspectAsync(api, receipt, Today, 10m);
        staleReceipt.Inspect(Today, [new(staleReceipt.Lines[0], 4m)], new Dictionary<Product, TaxRate> { [staleReceipt.Lines[0].OrderLine.Product] = TaxRate.Of(10m) }, Today);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => stale.SaveChangesAsync());

        await using var stale2 = CreateAnotherSession();
        var staleRecord = await stale2.PurchaseRecords.Include(r => r.Lines).ThenInclude(l => l.GoodsReceiptLine).ThenInclude(l => l.OrderLine)
            .Include(r => r.GoodsReceipt.PurchaseOrder.Lines).Include(r => r.Supplier).SingleAsync(r => r.Id == inspected.PurchaseRecordId);
        await Send<PurchaseRecordView>(api, $"/purchase-records/{inspected.PurchaseRecordId}/cancel", expected: HttpStatusCode.Created);
        stale2.Add(staleRecord.Cancel(Today));
        var error = await Assert.ThrowsAnyAsync<DbUpdateException>(() => stale2.SaveChangesAsync());
        Assert.Equal("IX_purchase_records_reverses_id", Assert.IsType<PostgresException>(error.InnerException).ConstraintName);
    }

    // 棚卸中でも、明日の検収日は日付の誤り(400)を先に返す(出荷の確定と同じ順。PR #44 の AIレビューの Minor 5)
    [Fact]
    public async Task 棚卸中に明日の検収日を送ると_棚卸の409より先に日付の400を返す()
    {
        var api = await SeedAsync();
        var receipt = await ReceiveAsync(api, await OrderAsync(api), Today, 10m, 0m);
        await new InventoryUseCases(Sessions(User!), Clock, User!).StartStocktakeAsync("W01");

        var problem = await AssertProblem(api, $"/goods-receipts/{receipt.Id}/inspect", HttpStatusCode.BadRequest, Inspection(receipt, Today.AddDays(1), 10m));

        Assert.Equal("検収日 2030-07-02 は、今日(2030-07-01)より先にできない。", problem.Detail);
    }

    // 税率は合格の数がある商品だけ引く。全部不合格の商品に検収日の税率が無くても検収できる(PR #44 の AIレビューの Minor 4)
    [Fact]
    public async Task 全部不合格の商品には_検収日の税率が無くても検収できる()
    {
        var api = await SeedAsync();
        Db.Add(new Product("P009", "税率の無い商品", "個", new TaxCategory("NONE", "税率の無い区分"), 10m));
        await Db.SaveChangesAsync();
        var order = await Send<PurchaseOrderView>(api, "/purchase-orders",
            new CreatePurchaseOrder("S001", "W01", D(6, 28), [new("P001", 10m, 80m), new("P009", 1m, 10m)]), HttpStatusCode.Created);
        var receipt = await ReceiveAsync(api, order, Today, 10m, 1m);

        var inspected = await InspectAsync(api, receipt, Today, 10m, 0m);

        Assert.Equal("Inspected", inspected.Status);
        var record = await Get<PurchaseRecordView>(api, $"/purchase-records/{inspected.PurchaseRecordId}");
        Assert.Equal(["P001"], record.Lines.Select(l => l.ProductCode));
    }

    // 検収済の入荷に誤った検収日を送っても、日付の 400 より先に「検収済」の 409(状態を先に確かめる。PR #45 の AIレビューの Minor 4)
    [Fact]
    public async Task 検収済の入荷に明日や入荷日の前日の検収日を送ると_日付の400より先に検収済の409を返す()
    {
        var api = await SeedAsync();
        var receipt = await ReceiveAsync(api, await OrderAsync(api), Today, 10m, 0m);
        await InspectAsync(api, receipt, Today, 10m);

        var tomorrow = await AssertProblem(api, $"/goods-receipts/{receipt.Id}/inspect", HttpStatusCode.Conflict, Inspection(receipt, Today.AddDays(1), 10m));
        var beforeReceived = await AssertProblem(api, $"/goods-receipts/{receipt.Id}/inspect", HttpStatusCode.Conflict, Inspection(receipt, D(6, 30), 10m));

        Assert.Contains("検収済", tomorrow.Detail);
        Assert.Contains("検収済", beforeReceived.Detail);
    }

    // 1つの入荷に元の仕入(赤伝でないもの)は1つ。Domain を通らない書き込みは部分一意インデックスが止める。赤伝は同じ入荷でも作れる
    // (PR #45 の AIレビューの Minor 1。入荷の仕入を引く問い合わせが、黙ってどちらか1件を返さないように)
    [Fact]
    public async Task 同じ入荷に元の仕入をもう1つ作る書き込みは_部分一意インデックスが止め_赤伝は止めない()
    {
        var api = await SeedAsync();
        var id = (await InspectAsync(api, await ReceiveAsync(api, await OrderAsync(api), Today, 10m, 0m), Today, 10m)).PurchaseRecordId;
        await Send<PurchaseRecordView>(api, $"/purchase-records/{id}/cancel", expected: HttpStatusCode.Created);

        var error = await Assert.ThrowsAsync<PostgresException>(() => Db.Database.ExecuteSqlAsync(
            $"INSERT INTO purchase_records (goods_receipt_id, supplier_id, recorded_on, is_cancelled, row_version) SELECT goods_receipt_id, supplier_id, recorded_on, false, 0 FROM purchase_records WHERE id = {id}"));

        Assert.Equal(("23505", "IX_purchase_records_goods_receipt_id"), (error.SqlState, error.ConstraintName));
    }

    // 仕入明細の数は0でなく、金額は0か数と同じ符号(黒伝は正、赤伝は負)。Domain を通らない書き込みは検査制約が止める
    // (PR #44 の AIレビューの Minor 3。コメントが前のテストに付いていたのを、PR #46 の AIレビューの Minor で戻した)
    [Theory]
    [InlineData("数を0")]
    [InlineData("金額を負")]
    [InlineData("数を負")]
    public async Task 仕入明細の数を0に_または金額の符号を数と逆にする書き込みは_検査制約が止める(string change)
    {
        var api = await SeedAsync();
        var id = (await InspectAsync(api, await ReceiveAsync(api, await OrderAsync(api), Today, 10m, 0m), Today, 10m)).PurchaseRecordId;

        var error = await Assert.ThrowsAsync<PostgresException>(() => change switch
        {
            "数を0" => Db.Database.ExecuteSqlAsync($"UPDATE purchase_record_lines SET quantity = 0 WHERE purchase_record_id = {id}"),
            "金額を負" => Db.Database.ExecuteSqlAsync($"UPDATE purchase_record_lines SET amount = -1 WHERE purchase_record_id = {id}"),
            _ => Db.Database.ExecuteSqlAsync($"UPDATE purchase_record_lines SET quantity = -quantity WHERE purchase_record_id = {id}"),
        });

        Assert.Equal(("23514", "ck_purchase_record_lines_sign"), (error.SqlState, error.ConstraintName));
    }

    // 合格の数は 0 以上・入荷数以下。Domain を通らない書き込みは検査制約が止める
    [Theory]
    [InlineData(10.001)]
    [InlineData(-1)]
    public async Task 合格の数を入荷数より多く_または負にする書き込みは_検査制約が止める(decimal accepted)
    {
        var api = await SeedAsync();
        var receipt = await ReceiveAsync(api, await OrderAsync(api), Today, 10m, 0m);
        var lineId = receipt.Lines[0].Id;

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            Db.Database.ExecuteSqlAsync($"UPDATE goods_receipt_lines SET accepted_quantity = {accepted} WHERE id = {lineId}"));

        Assert.Equal(("23514", "ck_goods_receipt_lines_quantity"), (error.SqlState, error.ConstraintName));
    }
}
