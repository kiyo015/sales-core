using System.Net;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using SalesCore.Application;
using SalesCore.Domain;

namespace SalesCore.Integration.Tests;

/// <summary>
/// 発注の API(Day69 の完了条件: 購買が API で発注を登録・取消できる。状態×操作の全組み合わせは Domain の PurchaseOrderTests)。
/// 規則の定義元は業務ルール集「5. 購買」(2026-12-07・12-11 本人の決定: 承認なし、取消は入荷が1件も無い時だけ、
/// 発注日は日本時間の今日まで、入荷する倉庫は発注に1つ、単価は明細で指定 → 発注日に有効な仕入単価)。
/// 今日は日本時間の 2030-07-01 0:30(UTC ではまだ 6/30)。発注日を UTC で決める誤りが見えるように。
/// 仕入先 S001 の P001(ボルト)の仕入単価は 6/30 まで 80円、7/1 から 90円。P002(お茶)の仕入単価は無効にした 20円だけ。
/// </summary>
public sealed class PurchaseOrderApiTests(DatabaseFixture fixture) : ApiTest(fixture)
{
    private static readonly DateOnly Today = new(2030, 7, 1);

    private static DateOnly D(int month, int day) => new(2030, month, day);

    private async Task<HttpClient> SeedAsync()
    {
        Now = new DateTimeOffset(2030, 7, 1, 0, 30, 0, TimeSpan.FromHours(9));
        User = TestUser.With(Roles.Purchasing);
        var scenario = new TestScenario(Db);
        var m = await scenario.SeedMastersAsync(withStock: false);
        var supplier = new Supplier("S001", "部品メーカー", 31);
        var (until, _) = SupplierPrice.Register(supplier, m.StandardProduct, 80m, D(1, 1), null, []);
        var (from, _) = SupplierPrice.Register(supplier, m.StandardProduct, 90m, D(7, 1), null, [until]);
        var (invalid, _) = SupplierPrice.Register(supplier, m.ReducedProduct, 20m, D(1, 1), null, []);
        invalid.Invalidate();
        Db.AddRange(supplier, until, from, invalid);
        await scenario.EndRequestAsync();
        return Api();
    }

    private static Task<PurchaseOrderView> Order(HttpClient api, DateOnly orderedOn, params CreatePurchaseOrderLine[] lines) =>
        Send<PurchaseOrderView>(api, "/purchase-orders", new CreatePurchaseOrder("S001", "W01", orderedOn, lines), HttpStatusCode.Created);

    // 完了条件の1つ目。単価は明細で指定 → 発注日に有効な仕入単価(6/30 なら 80円。7/1 の改定は効かない)
    [Fact]
    public async Task 購買が発注を登録すると_発注済で番号が振られ_単価は指定か発注日の仕入単価になる()
    {
        var api = await SeedAsync();

        var order = await Order(api, D(6, 30), new CreatePurchaseOrderLine("P001", 10m), new CreatePurchaseOrderLine("P002", 3m, 33.33m));

        Assert.Matches(@"^PO-\d{6}$", order.Number);
        Assert.Equal(("Ordered", "S001", "W01", D(6, 30), 800m + 100m), (order.Status, order.SupplierCode, order.WarehouseCode, order.OrderedOn, order.Amount));
        Assert.Equal(
            [("P001", 10m, 80m, 0m, 10m), ("P002", 3m, 33.33m, 0m, 3m)],
            order.Lines.Select(l => (l.ProductCode, l.Quantity, l.UnitCost, l.ReceivedQuantity, l.RemainingQuantity)));
        Assert.Equivalent(order, await Get<PurchaseOrderView>(api, $"/purchase-orders/{order.Id}"), strict: true);
        var newer = await Order(api, Today, new CreatePurchaseOrderLine("P001", 1m));
        Assert.Equal(90m, newer.Lines.Single().UnitCost); // 7/1(日本時間の今日)は改定後
        Assert.Equal(
            [new PurchaseOrderSummary(newer.Id, newer.Number, "Ordered", "S001", "W01", Today, 90m),
             new PurchaseOrderSummary(order.Id, order.Number, "Ordered", "S001", "W01", D(6, 30), 900m)],
            await Get<List<PurchaseOrderSummary>>(api, "/purchase-orders"));
    }

    // 単価の決め方の残り。無効の仕入単価は使わない(2026-12-07 本人の決定)。標準の原価は持たないので、明細で入れてもらう
    [Fact]
    public async Task 仕入単価が無く明細でも指定しないと_400の理由で拒み_何も保存しない()
    {
        var api = await SeedAsync();

        var problem = await AssertProblem(api, "/purchase-orders", HttpStatusCode.BadRequest,
            new CreatePurchaseOrder("S001", "W01", Today, [new("P001", 1m), new("P002", 1m)]));

        Assert.Contains("P002", problem.Detail);
        Assert.Contains("仕入単価が無い", problem.Detail);
        Assert.False(await Db.PurchaseOrders.AnyAsync());
    }

    // 発注日は日本時間の今日まで(2026-12-11 本人の決定)。UTC ではまだ 6/30 なので、UTC で決めると 7/1 も拒んでしまう
    [Fact]
    public async Task 発注日は日本時間の今日まで_明日は400で拒む()
    {
        var api = await SeedAsync();

        Assert.Equal(Today, (await Order(api, Today, new CreatePurchaseOrderLine("P001", 1m))).OrderedOn);
        var problem = await AssertProblem(api, "/purchase-orders", HttpStatusCode.BadRequest,
            new CreatePurchaseOrder("S001", "W01", Today.AddDays(1), [new("P001", 1m)]));
        Assert.Contains("2030-07-02", problem.Detail);
    }

    // 省いた発注日を 0001-01-01 にしない(段階4の設計書「省いた入力」。入金日・見積日と同じ)。単価を明細で入れると
    // 仕入単価で止まらないので、発注日の検査だけで止まることを確かめる(PR #43 の AIレビュー)
    [Fact]
    public async Task 発注日を省くと_400の理由で拒み_何も保存しない()
    {
        var api = await SeedAsync();

        var problem = await AssertProblem(api, "/purchase-orders", HttpStatusCode.BadRequest,
            new { SupplierCode = "S001", WarehouseCode = "W01", Lines = new[] { new { ProductCode = "P001", Quantity = 1m, UnitCost = 10m } } });

        Assert.Contains("発注日を入れる", problem.Detail);
        Assert.False(await Db.PurchaseOrders.AnyAsync());
    }

    // 有るが無効な倉庫・商品も拒む(PR #43 の AIレビュー。無いコードだけでは、無効を除く条件を外しても気づけない)
    [Theory]
    [InlineData("W02", "P001", "倉庫コード W02")]
    [InlineData("W01", "P002", "商品コード P002")]
    public async Task 無効な倉庫_商品は_400の理由で拒む(string warehouse, string product, string expected)
    {
        var api = await SeedAsync();
        Db.Add(new Warehouse("W02", "第二倉庫"));
        await Db.SaveChangesAsync();
        await Db.Database.ExecuteSqlRawAsync("UPDATE warehouses SET is_active = false WHERE code = 'W02'; UPDATE products SET is_active = false WHERE code = 'P002'");

        var problem = await AssertProblem(api, "/purchase-orders", HttpStatusCode.BadRequest,
            new CreatePurchaseOrder("S001", warehouse, Today, [new(product, 1m, 10m)]));

        Assert.Contains(expected, problem.Detail);
        Assert.False(await Db.PurchaseOrders.AnyAsync());
    }

    [Theory]
    [InlineData("S999", "W01", "P001", "仕入先コード S999")]
    [InlineData("S001", "W99", "P001", "倉庫コード W99")]
    [InlineData("S001", "W01", "P999", "商品コード P999")]
    [InlineData("", "W01", "P001", "仕入先を選ぶ")]
    [InlineData("S001", "", "P001", "倉庫を選ぶ")]
    public async Task 無い仕入先_倉庫_商品は_400の理由で拒む(string supplier, string warehouse, string product, string expected)
    {
        var api = await SeedAsync();

        var problem = await AssertProblem(api, "/purchase-orders", HttpStatusCode.BadRequest,
            new CreatePurchaseOrder(supplier, warehouse, Today, [new(product, 1m, 10m)]));

        Assert.Contains(expected, problem.Detail);
    }

    // 完了条件の2つ目。取消は入荷が1件も無い時(発注済)だけ(2026-12-11 本人の決定)。取り消した発注はもう一度取り消せない
    [Fact]
    public async Task 購買は発注済の発注を取り消せ_取り消した発注は409で拒む()
    {
        var api = await SeedAsync();
        var order = await Order(api, Today, new CreatePurchaseOrderLine("P001", 10m));

        var cancelled = await Send<PurchaseOrderView>(api, $"/purchase-orders/{order.Id}/cancel");

        Assert.Equal("Cancelled", cancelled.Status);
        Assert.Equal("Cancelled", (await Get<PurchaseOrderView>(api, $"/purchase-orders/{order.Id}")).Status);
        var problem = await AssertProblem(api, $"/purchase-orders/{order.Id}/cancel", HttpStatusCode.Conflict);
        Assert.Contains("Cancelled", problem.Detail);
    }

    // 入荷は Day70 の API で入れる(入荷・検収の決まりは GoodsReceiptApiTests)
    [Fact]
    public async Task 一部入荷の発注は取り消せず_409で拒む()
    {
        var api = await SeedAsync();
        var created = await Order(api, Today, new CreatePurchaseOrderLine("P001", 10m));
        await Send<GoodsReceiptView>(api, $"/purchase-orders/{created.Id}/receipts", new ReceiveGoods(Today, [new(created.Lines[0].Id, 4m)]), HttpStatusCode.Created);

        var problem = await AssertProblem(api, $"/purchase-orders/{created.Id}/cancel", HttpStatusCode.Conflict);

        Assert.Contains("PartiallyReceived", problem.Detail);
        var read = await Get<PurchaseOrderView>(api, $"/purchase-orders/{created.Id}");
        Assert.Equal(("PartiallyReceived", 4m, 6m), (read.Status, read.Lines[0].ReceivedQuantity, read.Lines[0].RemainingQuantity));
    }

    [Fact]
    public async Task 無い発注は404()
    {
        var api = await SeedAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync("/purchase-orders/999999999")).StatusCode);
        await AssertProblem(api, "/purchase-orders/999999999/cancel", HttpStatusCode.NotFound);
    }

    // 入荷の累計は発注の数量まで。Domain を通らない書き込みは検査制約が止める
    [Theory]
    [InlineData(10.001)]
    [InlineData(-1)]
    public async Task 入荷の累計を数量より多く_または負にする書き込みは_検査制約が止める(decimal received)
    {
        var api = await SeedAsync();
        var order = await Order(api, Today, new CreatePurchaseOrderLine("P001", 10m));
        var lineId = order.Lines[0].Id;

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            Db.Database.ExecuteSqlAsync($"UPDATE purchase_order_lines SET received_quantity = {received} WHERE id = {lineId}"));

        Assert.Equal(("23514", "ck_purchase_order_lines_received"), (error.SqlState, error.ConstraintName));
    }

    // 0 ≤ 仕入の累計 ≤ 入荷の累計(入荷 3 の明細)。仕入の累計は累計差分に使う(Day70)
    [Theory]
    [InlineData(-1, "ck_purchase_order_lines_purchased")]
    [InlineData(3.001, "ck_purchase_order_lines_received")]
    public async Task 仕入の累計を負に_または入荷の累計より多くする書き込みは_検査制約が止める(decimal purchased, string constraint)
    {
        var api = await SeedAsync();
        var order = await Order(api, Today, new CreatePurchaseOrderLine("P001", 10m));
        var lineId = order.Lines[0].Id;
        await Db.Database.ExecuteSqlAsync($"UPDATE purchase_order_lines SET received_quantity = 3 WHERE id = {lineId}");

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            Db.Database.ExecuteSqlAsync($"UPDATE purchase_order_lines SET purchased_quantity = {purchased} WHERE id = {lineId}"));

        Assert.Equal(("23514", constraint), (error.SqlState, error.ConstraintName));
    }

    // 入荷の累計を変えると発注の版数も上がる。古い発注を読んだまま取り消すと、入荷と同時の取消は後の方が止まる
    [Fact]
    public async Task 入荷と同時の取消は_後の方が版数で止まる()
    {
        var api = await SeedAsync();
        var created = await Order(api, Today, new CreatePurchaseOrderLine("P001", 10m));
        await using var stale = CreateAnotherSession();
        var staleOrder = await stale.PurchaseOrders.Include(o => o.Lines).SingleAsync(o => o.Id == created.Id);
        await Send<GoodsReceiptView>(api, $"/purchase-orders/{created.Id}/receipts", new ReceiveGoods(Today, [new(created.Lines[0].Id, 4m)]), HttpStatusCode.Created);

        staleOrder.Cancel(); // 古い発注は、まだ発注済に見える

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => stale.SaveChangesAsync());
    }
}
