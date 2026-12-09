using Microsoft.EntityFrameworkCore;
using Npgsql;
using SalesCore.Application;
using SalesCore.Domain;

namespace SalesCore.Integration.Tests;

/// <summary>
/// 在庫と棚卸(Day66 の完了条件)。棚卸で在庫が入り、在庫の表(stocks)が入出庫の履歴から計算し直した値と一致する。実在庫を負にする入出庫が止まる。
/// 棚卸は 2026-12-08 本人の決定: 倉庫の全商品・中止できる・棚卸日は開始した日(日本時間)。日付は 2030 年(書いた日・実行する日と重ならない)。
/// </summary>
public class InventoryTests(DatabaseFixture fixture) : DatabaseTest(fixture)
{
    private static readonly TestUser Purchasing = TestUser.With(Roles.Purchasing);

    // 日本時間の 4/1 0:30(UTC では 3/31)。棚卸日は日本時間の日付になる
    private DateTimeOffset Now { get; set; } = new(2030, 4, 1, 0, 30, 0, TimeSpan.FromHours(9));

    private static DateOnly D(int month, int day) => new(2030, month, day);

    private InventoryUseCases Inventory() => new(Sessions(Purchasing), new FixedClock(Now), Purchasing);

    private async Task SeedAsync()
    {
        await new TestScenario(Db).SeedMastersAsync(withStock: false);
        Db.Add(new Warehouse("W02", "第二倉庫"));
        await Db.SaveChangesAsync();
    }

    private async Task<StocktakeView> CountAndConfirmAsync(string warehouse, params (string Product, decimal Counted)[] counts)
    {
        var stocktake = await Inventory().StartStocktakeAsync(warehouse);
        foreach (var (product, counted) in counts) await Inventory().CountAsync(stocktake.Id, new CountStocktakeLine(product, counted));
        return await Inventory().ConfirmStocktakeAsync(stocktake.Id);
    }

    //   4/1  W01: 最初の棚卸で ボルト 10・お茶 2.5 を入れる。W02: ボルト 4
    //   4/10 W01: 始めて ボルト 1 と数えたが中止(在庫は変わらない)
    //   4/15 W01: ボルト 8(−2)・お茶 2.5(差なし、入出庫を作らない)
    //   在庫: W01 ボルト 8・お茶 2.5、W02 ボルト 4
    [Fact]
    public async Task 棚卸で在庫が入り_差が調整され_在庫の表が手で計算した値と履歴から計算し直した値に一致する()
    {
        await SeedAsync();
        await CountAndConfirmAsync("W01", ("P001", 10m), ("P002", 2.5m));
        await CountAndConfirmAsync("W02", ("P001", 4m));
        Now = Now.AddDays(9);
        var cancelled = await Inventory().StartStocktakeAsync("W01");
        await Inventory().CountAsync(cancelled.Id, new CountStocktakeLine("P001", 1m));
        await Inventory().CancelStocktakeAsync(cancelled.Id);
        Now = Now.AddDays(5);

        var last = await CountAndConfirmAsync("W01", ("P001", 8m), ("P002", 2.5m));

        Assert.Equal(("W01", D(4, 15), "確定"), (last.WarehouseCode, last.CountedOn, last.Status));
        Assert.Equal([("P001", 10m, (decimal?)8m), ("P002", 2.5m, 2.5m)], last.Lines.Select(l => (l.ProductCode, l.BookQuantity, l.CountedQuantity)));
        Assert.Equal(
            [("W01", "P001", 8m), ("W01", "P002", 2.5m), ("W02", "P001", 4m)],
            (await Inventory().ListStocksAsync()).Select(s => (s.WarehouseCode, s.ProductCode, s.OnHandQuantity)));
        var movements = await Db.StockMovements.AsNoTracking().Include(m => m.Product).Include(m => m.Warehouse).OrderBy(m => m.Id).ToListAsync();
        Assert.Equal(
            [("W01", "P001", 10m, D(4, 1)), ("W01", "P002", 2.5m, D(4, 1)), ("W02", "P001", 4m, D(4, 1)), ("W01", "P001", -2m, D(4, 15))],
            movements.Select(m => (m.Warehouse.Code, m.Product.Code, m.Quantity, m.MovedOn)));
        Assert.All(movements, m => Assert.Equal(StockMovementReason.StocktakeAdjustment, m.Reason));
        Assert.Equal("中止", (await Inventory().GetStocktakeAsync(cancelled.Id)).Status);

        // 履歴から計算し直す: 商品 × 倉庫ごとの入出庫の合計 = 在庫の表
        var recalculated = movements.GroupBy(m => (m.Warehouse.Code, m.Product.Code)).ToDictionary(g => g.Key, g => g.Sum(m => m.Quantity));
        var stocks = await Db.Stocks.AsNoTracking().Include(s => s.Product).Include(s => s.Warehouse).ToListAsync();
        Assert.Equal(recalculated.OrderBy(r => r.Key), stocks.ToDictionary(s => (s.Warehouse.Code, s.Product.Code), s => s.OnHandQuantity).OrderBy(r => r.Key));
    }

    [Fact]
    public async Task 開始すると_帳簿にある商品が並び_棚卸日は日本時間の今日で_読み直しても同じ()
    {
        await SeedAsync();
        await CountAndConfirmAsync("W01", ("P002", 3m));

        var started = await Inventory().StartStocktakeAsync("W01");
        await Inventory().CountAsync(started.Id, new CountStocktakeLine("P001", 0.125m)); // 帳簿に無い商品を足す

        var loaded = await Inventory().GetStocktakeAsync(started.Id);
        Assert.Equal(("W01", D(4, 1), "実施中"), (loaded.WarehouseCode, loaded.CountedOn, loaded.Status));
        Assert.Equal([("P001", "ボルト", 0m, (decimal?)0.125m), ("P002", "お茶", 3m, null)], loaded.Lines.Select(l => (l.ProductCode, l.ProductName, l.BookQuantity, l.CountedQuantity)));
    }

    [Fact]
    public async Task 実施中の棚卸がある倉庫では_開始を409で拒み_ほかの倉庫は始められる()
    {
        await SeedAsync();
        await Inventory().StartStocktakeAsync("W01");

        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => Inventory().StartStocktakeAsync("W01"));

        Assert.Equal(409, OperationError.From(error)!.Status);
        Assert.Contains("W01 は棚卸の実施中", error.Message);
        Assert.Equal("実施中", (await Inventory().StartStocktakeAsync("W02")).Status);
    }

    // Domain の確かめは読んだ時点しか見ない。2人が同時に始めた場面を、確かめを通った2つの棚卸を別々に保存して再現する
    [Fact]
    public async Task 同時に2人が同じ倉庫で始めても_DBの部分一意インデックスが後の方を409で止める()
    {
        await SeedAsync();
        await using var other = CreateAnotherSession();
        var warehouse = await Db.Warehouses.SingleAsync(w => w.Code == "W01");
        other.Add(Stocktake.Start(await other.Warehouses.SingleAsync(w => w.Code == "W01"), D(4, 1), [], inProgress: null));
        await other.SaveChangesAsync();
        Db.Add(Stocktake.Start(warehouse, D(4, 1), [], inProgress: null));

        var error = await Assert.ThrowsAnyAsync<DbUpdateException>(() => Db.SaveChangesAsync());

        Assert.Equal((409, "同じ倉庫の実施中の棚卸は、ほかの人が先に登録した。読み直してからやり直す。"), (OperationError.From(error)!.Status, OperationError.From(error)!.Message));
    }

    // 同じ棚卸を2人が同時に確定した、または確定と数え直しが重なった。後の方は棚卸の版数で止まり、調整は1回だけ
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 確定と同時に確定や数え直しをされても_後の方は止まり_調整は1回だけ(bool otherConfirms)
    {
        await SeedAsync();
        await CountAndConfirmAsync("W01", ("P001", 10m));
        var started = await Inventory().StartStocktakeAsync("W01");
        await Inventory().CountAsync(started.Id, new CountStocktakeLine("P001", 8m));
        var mine = await Db.Stocktakes.Include(s => s.Warehouse).Include(s => s.Lines).ThenInclude(l => l.Product).SingleAsync(s => s.Id == started.Id);
        var stocks = await Db.Stocks.Include(s => s.Product).Include(s => s.Warehouse).ToListAsync();

        if (otherConfirms) await Inventory().ConfirmStocktakeAsync(started.Id);
        else await Inventory().CountAsync(started.Id, new CountStocktakeLine("P001", 9m));
        var result = mine.Confirm(stocks);
        Db.AddRange(result.Movements);

        var error = await Assert.ThrowsAnyAsync<DbUpdateException>(() => Db.SaveChangesAsync());
        Assert.Equal(409, OperationError.From(error)!.Status);
        Assert.Equal(otherConfirms ? 2 : 1, await Db.StockMovements.CountAsync());
    }

    // Domain を通らずに書いても、DB の検査制約が止める
    [Theory]
    [InlineData("UPDATE stocks SET on_hand_quantity = -0.001", "ck_stocks_allocated")] // ck_stocks_on_hand にも反するが、引当済み <= 実在庫 が先に止める(2026-12-09)
    [InlineData("UPDATE stock_movements SET quantity = 0", "ck_stock_movements_quantity")]
    [InlineData("UPDATE stocktake_lines SET counted_quantity = -1", "ck_stocktake_lines_quantity")]
    public async Task 実在庫を負にする書き込みと0の入出庫は_DBの検査制約でも止まる(string sql, string constraint)
    {
        await SeedAsync();
        await CountAndConfirmAsync("W01", ("P001", 10m));

        var error = await Assert.ThrowsAsync<PostgresException>(() => Db.Database.ExecuteSqlRawAsync(sql));

        Assert.Equal(("23514", constraint), (error.SqlState, error.ConstraintName));
    }

    // 実在庫が 0 になった在庫の行は残る。次の開始では明細に並ばず(帳簿に無い)、足して確定すると、新しい行を作らずその行を使う(PR #39 の AIレビューの Minor 2)
    [Fact]
    public async Task 実在庫が0の在庫の行に足して確定すると_行を作らずに同じ行が増える()
    {
        await SeedAsync();
        await CountAndConfirmAsync("W01", ("P001", 10m));
        Now = Now.AddDays(1);
        await CountAndConfirmAsync("W01", ("P001", 0m));
        Now = Now.AddDays(1);
        var started = await Inventory().StartStocktakeAsync("W01");
        Assert.Empty(started.Lines);

        await Inventory().CountAsync(started.Id, new CountStocktakeLine("P001", 5m));
        await Inventory().ConfirmStocktakeAsync(started.Id);

        Assert.Equal([("W01", "P001", 5m)], (await Inventory().ListStocksAsync()).Select(s => (s.WarehouseCode, s.ProductCode, s.OnHandQuantity)));
        Assert.Equal(1, await Db.Stocks.CountAsync());
        Assert.Equal([10m, -10m, 5m], await Db.StockMovements.OrderBy(m => m.Id).Select(m => m.Quantity).ToListAsync());
    }

    [Theory]
    [InlineData("", "倉庫を選ぶ")]
    [InlineData("NO-SUCH", "倉庫コード NO-SUCH")]
    public async Task 開始の入力の誤りは_400の理由で拒む(string warehouse, string expected)
    {
        await SeedAsync();

        var error = await Assert.ThrowsAsync<InvalidInputException>(() => Inventory().StartStocktakeAsync(warehouse));

        Assert.Equal(400, OperationError.From(error)!.Status);
        Assert.Contains(expected, error.Message);
    }

    // 無効化の操作はまだ無い(ほかのマスタと同じ)ので、DB で無効にする
    [Fact]
    public async Task 無効な倉庫では始められず_無効な商品は足せない()
    {
        await SeedAsync();
        var started = await Inventory().StartStocktakeAsync("W01");
        await Db.Database.ExecuteSqlRawAsync("UPDATE warehouses SET is_active = false WHERE code = 'W02'; UPDATE products SET is_active = false WHERE code = 'P002'");

        var warehouse = await Assert.ThrowsAsync<InvalidInputException>(() => Inventory().StartStocktakeAsync("W02"));
        var product = await Assert.ThrowsAsync<InvalidInputException>(() => Inventory().CountAsync(started.Id, new CountStocktakeLine("P002", 1m)));

        Assert.Contains("倉庫コード W02", warehouse.Message);
        Assert.Contains("無効な商品 P002", product.Message);
    }

    [Fact]
    public async Task 無い商品と無い棚卸は_理由をつけて拒む()
    {
        await SeedAsync();
        var started = await Inventory().StartStocktakeAsync("W01");

        var product = await Assert.ThrowsAsync<InvalidInputException>(() => Inventory().CountAsync(started.Id, new CountStocktakeLine("NO-SUCH", 1m)));
        var stocktake = await Assert.ThrowsAsync<NotFoundException>(() => Inventory().ConfirmStocktakeAsync(999_999_999));

        Assert.Contains("商品コード NO-SUCH", product.Message);
        Assert.Equal(404, OperationError.From(stocktake)!.Status);
    }

    [Fact]
    public async Task 中止した棚卸は_数えることも確定もできず409()
    {
        await SeedAsync();
        var started = await Inventory().StartStocktakeAsync("W01");
        await Inventory().CancelStocktakeAsync(started.Id);

        var count = await Assert.ThrowsAsync<BusinessRuleException>(() => Inventory().CountAsync(started.Id, new CountStocktakeLine("P001", 1m)));
        var confirm = await Assert.ThrowsAsync<BusinessRuleException>(() => Inventory().ConfirmStocktakeAsync(started.Id));

        Assert.Equal((409, 409), (OperationError.From(count)!.Status, OperationError.From(confirm)!.Status));
        Assert.Contains("実施中の棚卸だけ(今は中止)", count.Message);
    }
}
