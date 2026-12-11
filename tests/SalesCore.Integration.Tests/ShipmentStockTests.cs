using System.Net;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SalesCore.Application;
using SalesCore.Domain;

namespace SalesCore.Integration.Tests;

/// <summary>
/// 出荷と在庫の連動(Day67 の完了条件): 在庫が足りない受注は API でも出荷を指示できず、同時の指示でも使える数を超えない。
/// 指示で引き当て、確定で出庫し、指示の取消で引当を戻す(2026-12-03 本人の決定)。足りない時は商品ごとに指示と使える数を出す、
/// 指示のままの出荷がある受注は取り消せない、最後に確定した棚卸日以前の出荷日では確定できない(2026-12-09 本人の決定)。
/// 実施中の棚卸がある倉庫では出荷を確定できない(2026-12-08 本人の決定)。画面は <see cref="ShipmentPageTests"/>。
/// </summary>
public sealed class ShipmentStockTests(DatabaseFixture fixture) : ApiTest(fixture)
{
    private static readonly DateOnly ShippedOn = new(2026, 10, 5);

    // 倉庫 W01 にボルト(P001) 10、お茶(P002) 1。棚卸日は 2000-01-01
    private async Task SeedAsync()
    {
        var scenario = new TestScenario(Db);
        var m = await scenario.SeedMastersAsync(withStock: false);
        await scenario.AddStockAsync(m.Warehouse, (m.StandardProduct, 10m), (m.ReducedProduct, 1m));
    }

    private async Task<SalesOrderView> ApprovedOrderAsync(HttpClient api, params CreateSalesOrderLine[] lines)
    {
        var order = await CreateOrder(api, [.. lines]);
        await Send<SalesOrderView>(api, $"/sales-orders/{order.Id}/approve");
        return order;
    }

    // 明細の順に今回の数量。0 の明細は今回は出さない
    private static InstructShipment Request(SalesOrderView order, decimal[] quantities) =>
        new("W01", order.Lines.Select((l, i) => new ShipmentLineRequest(l.Id, quantities[i])).Where(l => l.Quantity > 0m).ToList());

    private static Task<ShipmentView> InstructAsync(HttpClient api, SalesOrderView order, params decimal[] quantities) =>
        Send<ShipmentView>(api, $"/sales-orders/{order.Id}/shipments", Request(order, quantities), HttpStatusCode.Created);

    private static Task<ProblemDetails> AssertInstructRejected(HttpClient api, SalesOrderView order, params decimal[] quantities) =>
        AssertProblem(api, $"/sales-orders/{order.Id}/shipments", HttpStatusCode.Conflict, Request(order, quantities));

    private async Task<List<(string Product, decimal OnHand, decimal Allocated)>> StocksAsync() =>
        (await Db.Stocks.AsNoTracking().Include(s => s.Product).OrderBy(s => s.Product.Code).ToListAsync())
            .Select(s => (s.Product.Code, s.OnHandQuantity, s.AllocatedQuantity)).ToList();

    private Task<int> ShipmentCountAsync(long orderId) => Db.Shipments.CountAsync(s => EF.Property<long>(s, "SalesOrderId") == orderId);

    [Fact]
    public async Task 足りない指示は409で_足りない商品ごとに指示と使える数を返し_指示も引当も増えない()
    {
        await SeedAsync();
        var api = Api();
        var first = await ApprovedOrderAsync(api, new CreateSalesOrderLine("P001", 7m));
        await InstructAsync(api, first, 7m);
        var second = await ApprovedOrderAsync(api, new CreateSalesOrderLine("P001", 5m), new CreateSalesOrderLine("P002", 2m));

        var problem = await AssertInstructRejected(api, second, 5m, 2m);

        Assert.Equal("倉庫 W01 の在庫が足りない: P001 は指示 5、使える数 3(実在庫 10、引当済み 7)、P002 は指示 2、使える数 1(実在庫 1、引当済み 0)。", problem.Detail);
        Assert.Equal(0, await ShipmentCountAsync(second.Id));
        Assert.Equal([("P001", 10m, 7m), ("P002", 1m, 0m)], await StocksAsync());
    }

    // 指示 → 確定(出庫) → 指示 → 取消。在庫の表は、入出庫の履歴の合計(実在庫)と、指示のままの出荷の数の合計(引当済み)に一致する
    [Fact]
    public async Task 確定で実在庫と引当済みが減って出荷明細を指す出庫ができ_取消で引当が戻り_在庫の表が履歴と指示に一致する()
    {
        await SeedAsync();
        var api = Api();
        var order = await ApprovedOrderAsync(api, new CreateSalesOrderLine("P001", 10m), new CreateSalesOrderLine("P002", 1m));
        var shipped = await InstructAsync(api, order, 3m, 1m);
        Assert.Equal([("P001", 10m, 3m), ("P002", 1m, 1m)], await StocksAsync());

        await Send<ShipmentView>(api, $"/shipments/{shipped.Id}/confirm", new ConfirmShipment(ShippedOn));
        Assert.Equal([("P001", 7m, 0m), ("P002", 0m, 0m)], await StocksAsync());
        var instructed = await InstructAsync(api, order, 7m, 0m);
        Assert.Equal([("P001", 7m, 7m), ("P002", 0m, 0m)], await StocksAsync());
        await Send<ShipmentView>(api, $"/shipments/{instructed.Id}/cancel");

        Assert.Equal([("P001", 7m, 0m), ("P002", 0m, 0m)], await StocksAsync());
        var outgoing = await Db.StockMovements.Where(m => m.Reason == StockMovementReason.Shipment).OrderBy(m => m.Product.Code)
            .Select(m => new { m.Product.Code, m.Quantity, m.MovedOn, Shipment = EF.Property<long>(m.ShipmentLine!, "ShipmentId"), OrderLine = EF.Property<long>(m.ShipmentLine!, "SalesOrderLineId") })
            .ToListAsync();
        Assert.Equal(
            [("P001", -3m, ShippedOn, shipped.Id, shipped.Lines[0].OrderLineId), ("P002", -1m, ShippedOn, shipped.Id, shipped.Lines[1].OrderLineId)],
            outgoing.Select(m => (m.Code, m.Quantity, m.MovedOn, m.Shipment, m.OrderLine)));
        await AssertStocksMatchHistoryAsync();
    }

    // 指示のまま残る出荷が無い場面でも、ある場面でも成り立つ: 実在庫 = 入出庫の合計、引当済み = 指示のままの出荷の数の合計
    private async Task AssertStocksMatchHistoryAsync()
    {
        var stocks = await Db.Stocks.AsNoTracking()
            .Select(s => new { Product = EF.Property<long>(s, "ProductId"), Warehouse = EF.Property<long>(s, "WarehouseId"), s.OnHandQuantity, s.AllocatedQuantity })
            .ToListAsync();
        foreach (var stock in stocks)
        {
            var moved = await Db.StockMovements.Where(m => EF.Property<long>(m, "ProductId") == stock.Product && EF.Property<long>(m, "WarehouseId") == stock.Warehouse)
                .SumAsync(m => m.Quantity);
            var allocated = await Db.Shipments.Where(s => s.Status == ShipmentStatus.Instructed && EF.Property<long>(s, "WarehouseId") == stock.Warehouse)
                .SelectMany(s => s.Lines)
                .Where(l => EF.Property<long>(l.OrderLine, "ProductId") == stock.Product)
                .SumAsync(l => l.Quantity);
            Assert.Equal((moved, allocated), (stock.OnHandQuantity, stock.AllocatedQuantity));
        }
    }

    // 使える数 5 に、2人が 5 ずつ指示する。2人目は1人目の指示の前の在庫を読んだまま保存し、在庫の版数で 409 になる
    [Fact]
    public async Task 同じ商品と倉庫に2人が同時に指示すると_後の方は409で_使える数を超えない()
    {
        await SeedAsync();
        var api = Api();
        var first = await ApprovedOrderAsync(api, new CreateSalesOrderLine("P001", 5m));
        var second = await ApprovedOrderAsync(api, new CreateSalesOrderLine("P001", 5m));
        var five = await ApprovedOrderAsync(api, new CreateSalesOrderLine("P001", 5m));
        await InstructAsync(api, five, 5m); // 使える数を 5 にする

        var stale = CreateAnotherSession();
        await stale.Stocks.Include(s => s.Product).Include(s => s.Warehouse).ToListAsync(); // 2人目が開いた時の在庫(引当済み 5)
        await InstructAsync(api, first, 5m);

        var problem = await AssertProblem(Api(() => stale), $"/sales-orders/{second.Id}/shipments", HttpStatusCode.Conflict,
            new InstructShipment("W01", [new ShipmentLineRequest(second.Lines[0].Id, 5m)]));

        Assert.Contains("ほかの人が先に変更した", problem.Detail);
        Assert.Equal([("P001", 10m, 10m), ("P002", 1m, 0m)], await StocksAsync());
        Assert.Equal(0, await ShipmentCountAsync(second.Id));
    }

    // Domain を通らずに書いても、DB の検査制約が止める
    [Theory]
    [InlineData("UPDATE stocks SET allocated_quantity = -1")]
    [InlineData("UPDATE stocks SET allocated_quantity = on_hand_quantity + 0.001")]
    public async Task 引当済みを負や実在庫より多くする書き込みは_DBの検査制約が止める(string sql)
    {
        await SeedAsync();

        var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Db.Database.ExecuteSqlRawAsync(sql));

        Assert.Equal("ck_stocks_allocated", error.ConstraintName);
    }

    [Fact]
    public async Task 指示のままの出荷がある受注は取り消せず_指示を取り消すと取り消せる()
    {
        await SeedAsync();
        var api = Api();
        var order = await ApprovedOrderAsync(api, new CreateSalesOrderLine("P001", 3m));
        var instructed = await InstructAsync(api, order, 3m);

        var problem = await AssertProblem(api, $"/sales-orders/{order.Id}/cancel", HttpStatusCode.Conflict);
        await Send<ShipmentView>(api, $"/shipments/{instructed.Id}/cancel");

        Assert.Equal($"指示のままの出荷がある受注は取り消せない({instructed.Number})。先に出荷の指示を取り消す。", problem.Detail);
        Assert.Equal("Cancelled", (await Send<SalesOrderView>(api, $"/sales-orders/{order.Id}/cancel")).Status);
        Assert.Equal([("P001", 10m, 0m), ("P002", 1m, 0m)], await StocksAsync());
    }

    // 2人目が承認済の受注を開いた後に、1人目が受注を取り消した。2人目の指示は受注の版数で止まり、取り消した受注に引当が残らない
    [Fact]
    public async Task 受注の取消と同時に指示しても_後の方は409で_取り消した受注に引当が残らない()
    {
        await SeedAsync();
        var api = Api();
        var order = await ApprovedOrderAsync(api, new CreateSalesOrderLine("P001", 3m));
        var stale = CreateAnotherSession();
        await stale.SalesOrders.Include(o => o.Lines).SingleAsync(o => o.Id == order.Id);
        await Send<SalesOrderView>(api, $"/sales-orders/{order.Id}/cancel");

        await AssertProblem(Api(() => stale), $"/sales-orders/{order.Id}/shipments", HttpStatusCode.Conflict,
            new InstructShipment("W01", [new ShipmentLineRequest(order.Lines[0].Id, 3m)]));

        Assert.Equal([("P001", 10m, 0m), ("P002", 1m, 0m)], await StocksAsync());
        Assert.Equal(0, await ShipmentCountAsync(order.Id));
    }

    // 棚卸の実施中は確定できない。棚卸を確定すると、棚卸日(今日)の出荷は止まり、翌日の出荷日なら確定できる
    [Fact]
    public async Task 実施中の棚卸がある倉庫と_最後の棚卸日以前の出荷日では確定できない()
    {
        await SeedAsync();
        var api = Api();
        var order = await ApprovedOrderAsync(api, new CreateSalesOrderLine("P001", 3m));
        var instructed = await InstructAsync(api, order, 3m);
        var purchasing = TestUser.With(Roles.Purchasing);
        var inventory = new InventoryUseCases(Sessions(purchasing), Clock, purchasing);
        var stocktake = await inventory.StartStocktakeAsync("W01");

        var inProgress = await AssertProblem(api, $"/shipments/{instructed.Id}/confirm", HttpStatusCode.Conflict, new ConfirmShipment(ShippedOn));
        await inventory.CountAsync(stocktake.Id, new CountStocktakeLine("P001", 10m));
        await inventory.CountAsync(stocktake.Id, new CountStocktakeLine("P002", 1m));
        await inventory.ConfirmStocktakeAsync(stocktake.Id); // 棚卸日 2026-12-31(API の今日)
        var countedOn = await AssertProblem(api, $"/shipments/{instructed.Id}/confirm", HttpStatusCode.Conflict, new ConfirmShipment(stocktake.CountedOn));
        Now = Now.AddDays(1);
        var confirmed = await Send<ShipmentView>(Api(), $"/shipments/{instructed.Id}/confirm", new ConfirmShipment(stocktake.CountedOn.AddDays(1)));

        Assert.Equal("倉庫 W01 は棚卸の実施中。棚卸を確定か中止してから。", inProgress.Detail);
        Assert.Equal("出荷日 2026-12-31 は、倉庫 W01 の最後の棚卸日(2026-12-31)より後にする(棚卸で数えた後の物だけを出庫にする)。", countedOn.Detail);
        Assert.Equal("Confirmed", confirmed.Status);
        Assert.Equal([("P001", 7m, 0m), ("P002", 1m, 0m)], await StocksAsync());
    }

    // 棚卸の開始が、出荷の確定の前の在庫を読んだ(帳簿の数 10)。確定で実在庫は 7 になり、その棚卸は確定できない(中止して始め直す)
    [Fact]
    public async Task 棚卸の開始と出荷の確定が同時でも_その棚卸は帳簿が変わったので確定できない()
    {
        await SeedAsync();
        var api = Api();
        var order = await ApprovedOrderAsync(api, new CreateSalesOrderLine("P001", 3m));
        var instructed = await InstructAsync(api, order, 3m);
        var stale = CreateAnotherSession();
        var warehouse = await stale.Warehouses.SingleAsync(w => w.Code == "W01");
        var stocktake = Stocktake.Start(warehouse, new DateOnly(2026, 12, 31), await stale.Stocks.Include(s => s.Product).Include(s => s.Warehouse).ToListAsync(), inProgress: null);

        await Send<ShipmentView>(api, $"/shipments/{instructed.Id}/confirm", new ConfirmShipment(ShippedOn));
        stale.Add(stocktake);
        await stale.SaveChangesAsync();
        var purchasing = TestUser.With(Roles.Purchasing);
        var inventory = new InventoryUseCases(Sessions(purchasing), Clock, purchasing);
        await inventory.CountAsync(stocktake.Id, new CountStocktakeLine("P001", 7m));
        await inventory.CountAsync(stocktake.Id, new CountStocktakeLine("P002", 1m));

        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => inventory.ConfirmStocktakeAsync(stocktake.Id));

        Assert.Equal("P001 の帳簿の数が、棚卸を始めた後に変わった(開始の時 10、今 7)。中止して始め直す。", error.Message);
        Assert.Equal([("P001", 7m, 0m), ("P002", 1m, 0m)], await StocksAsync());
    }

    [Fact]
    public async Task 数えた数が引当済みより少ない棚卸は_理由付きで確定しない()
    {
        await SeedAsync();
        var api = Api();
        await InstructAsync(api, await ApprovedOrderAsync(api, new CreateSalesOrderLine("P001", 6m)), 6m);
        var purchasing = TestUser.With(Roles.Purchasing);
        var inventory = new InventoryUseCases(Sessions(purchasing), Clock, purchasing);
        var stocktake = await inventory.StartStocktakeAsync("W01");
        await inventory.CountAsync(stocktake.Id, new CountStocktakeLine("P001", 5m));
        await inventory.CountAsync(stocktake.Id, new CountStocktakeLine("P002", 1m));

        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => inventory.ConfirmStocktakeAsync(stocktake.Id));

        Assert.Equal("P001 の数えた数 5 が、出荷の指示の引当済み 6 より少ない。出荷の指示を取り消してから確定する。", error.Message);
        Assert.Equal([("P001", 10m, 6m), ("P002", 1m, 0m)], await StocksAsync());
    }

    // ── 在庫の一覧と入出庫の履歴(2026-12-10 本人の決定: 0の行は出さない、履歴は商品 × 倉庫の行から開く) ──

    // 参照は全員(業務ルール集「役割」)。営業で読む
    private InventoryUseCases Inventory(params string[] roles)
    {
        var user = TestUser.With(roles.Length == 0 ? [Roles.Sales] : roles);
        return new(Sessions(user), Clock, user);
    }

    // W01: P001 10・P002 1(2000-01-01)。P001 を 3 出荷して確定(10/5)、2 を指示のまま。
    // 今日(API の今日)の棚卸で P001 を 8(+1)、P002 を 0(−1)と数える。W02: P001 4(2000-01-01)
    private async Task<(ShipmentView Shipped, StocktakeView Stocktake)> SeedHistoryAsync()
    {
        await SeedAsync();
        var w02 = new Warehouse("W02", "第二倉庫");
        Db.Add(w02);
        await new TestScenario(Db).AddStockAsync(w02, (await Db.Products.SingleAsync(p => p.Code == "P001"), 4m));
        var api = Api();
        var order = await ApprovedOrderAsync(api, new CreateSalesOrderLine("P001", 5m));
        var shipped = await InstructAsync(api, order, 3m);
        await Send<ShipmentView>(api, $"/shipments/{shipped.Id}/confirm", new ConfirmShipment(ShippedOn));
        await InstructAsync(api, order, 2m);
        var inventory = Inventory(Roles.Purchasing);
        var stocktake = await inventory.StartStocktakeAsync("W01");
        await inventory.CountAsync(stocktake.Id, new CountStocktakeLine("P001", 8m));
        await inventory.CountAsync(stocktake.Id, new CountStocktakeLine("P002", 0m));
        return (shipped, await inventory.ConfirmStocktakeAsync(stocktake.Id));
    }

    [Fact]
    public async Task 在庫の一覧は実在庫か引当済みが0でない行だけを出し_引当済みと使える数を出して_倉庫で絞れる()
    {
        await SeedHistoryAsync();

        var all = await Inventory().ListStocksAsync();
        var w02 = await Inventory().ListStocksAsync("W02");

        Assert.Equal(
            [("W01", "P001", 8m, 2m, 6m), ("W02", "P001", 4m, 0m, 4m)],
            all.Select(s => (s.WarehouseCode, s.ProductCode, s.OnHandQuantity, s.AllocatedQuantity, s.AvailableQuantity)));
        Assert.Equal([("W02", "P001")], w02.Select(s => (s.WarehouseCode, s.ProductCode)));
        Assert.Equal(1, await Db.Stocks.CountAsync(s => s.Product.Code == "P002" && s.OnHandQuantity == 0m)); // 行は残っている
    }

    [Fact]
    public async Task 入出庫の履歴は商品と倉庫ごとに日付の順で_残高と出荷の番号と棚卸を出す()
    {
        var (shipped, stocktake) = await SeedHistoryAsync();

        var history = await Inventory().ListMovementsAsync("W01", "P001");

        Assert.Equal(
            [
                (new DateOnly(2000, 1, 1), "棚卸の調整", 10m, 10m, (string?)null, true),
                (ShippedOn, "出荷", -3m, 7m, shipped.Number, false),
                (stocktake.CountedOn, "棚卸の調整", 1m, 8m, null, true),
            ],
            history.Select(m => (m.MovedOn, m.Reason, m.Quantity, m.Balance, m.ShipmentNumber, m.StocktakeId is not null)));
        Assert.Equal(stocktake.Id, history[^1].StocktakeId);
        Assert.Equal([(4m, 4m)], (await Inventory().ListMovementsAsync("W02", "P001")).Select(m => (m.Quantity, m.Balance))); // ほかの倉庫は混ざらない
    }

    // 同じ日の入出庫は記録の順(PR #41 の AIレビューの Minor 2)。先の出庫を書き換えて表の後ろに動かし、順を指定しない読み込みで
    // 後の出庫が先に来やすくしている。ただし並びは実行計画しだいで、ThenBy を外しても落ちたのは4回中2回(2026-12-11 の対照実験)。
    // 確実に確かめるなら SQL の ORDER BY を見るしかなく、今はしない
    [Fact]
    public async Task 同じ日の入出庫は記録の順に並び_残高もその順で足す()
    {
        await SeedAsync();
        var api = Api();
        var order = await ApprovedOrderAsync(api, new CreateSalesOrderLine("P001", 5m));
        var first = await InstructAsync(api, order, 3m);
        var second = await InstructAsync(api, order, 2m);
        await Send<ShipmentView>(api, $"/shipments/{first.Id}/confirm", new ConfirmShipment(ShippedOn));
        await Send<ShipmentView>(api, $"/shipments/{second.Id}/confirm", new ConfirmShipment(ShippedOn));
        await Db.Database.ExecuteSqlAsync($"UPDATE stock_movements SET quantity = quantity WHERE quantity = -3");

        var history = await Inventory().ListMovementsAsync("W01", "P001");

        Assert.Equal(
            [(new DateOnly(2000, 1, 1), 10m, 10m, (string?)null), (ShippedOn, -3m, 7m, first.Number), (ShippedOn, -2m, 5m, second.Number)],
            history.Select(m => (m.MovedOn, m.Quantity, m.Balance, m.ShipmentNumber)));
    }
}
