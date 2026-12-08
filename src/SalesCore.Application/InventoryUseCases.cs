using Microsoft.EntityFrameworkCore;
using SalesCore.Domain;
using SalesCore.Infrastructure.Persistence;

namespace SalesCore.Application;

/// <summary>
/// 在庫と棚卸(業務ルール集「6. 在庫」)。棚卸の決まりは Domain(<see cref="Stocktake"/>)が決め、ここでは倉庫・商品・在庫を読んで渡す。
/// 棚卸日は開始した日(サーバーの時計の日本時間。2026-12-08 本人の決定)。
/// 同時の操作: 同じ倉庫で2人が始めたら部分一意インデックス、確定と数え直し・確定どうしは棚卸の版数(明細を変えると棚卸の版数も上がる)で後の方が 409。
/// </summary>
public sealed class InventoryUseCases(IDbContextFactory<SalesCoreDbContext> sessions, TimeProvider clock, ICurrentUser user)
{
    /// <summary>在庫の一覧(倉庫・商品のコードの順)。</summary>
    public async Task<IReadOnlyList<StockView>> ListStocksAsync()
    {
        Permissions.Require(user, Operation.ViewPurchasing);
        await using var db = await sessions.CreateDbContextAsync();
        return await db.Stocks.AsNoTracking()
            .OrderBy(s => s.Warehouse.Code).ThenBy(s => s.Product.Code)
            .Select(s => new StockView(s.Warehouse.Code, s.Product.Code, s.Product.Name, s.OnHandQuantity))
            .ToListAsync();
    }

    public async Task<StocktakeView> GetStocktakeAsync(long id)
    {
        Permissions.Require(user, Operation.ViewPurchasing);
        await using var db = await sessions.CreateDbContextAsync();
        return View(await LoadAsync(db, id));
    }

    /// <summary>棚卸を始める。その倉庫の帳簿にある商品を明細に並べる。実施中の棚卸がある倉庫では始められない。</summary>
    public async Task<StocktakeView> StartStocktakeAsync(string warehouseCode)
    {
        Permissions.Require(user, Operation.Stocktake);
        if (string.IsNullOrWhiteSpace(warehouseCode)) throw new InvalidInputException("倉庫を選ぶ。");
        await using var db = await sessions.CreateDbContextAsync();
        var warehouse = await db.Warehouses.SingleOrDefaultAsync(w => w.Code == warehouseCode && w.IsActive)
            ?? throw new InvalidInputException($"倉庫コード {warehouseCode} の倉庫が無い(無効を含む)。");
        var inProgress = await db.Stocktakes.SingleOrDefaultAsync(s => s.Warehouse.Id == warehouse.Id && s.Status == StocktakeStatus.InProgress);
        var stocks = await db.Stocks.Include(s => s.Product).Where(s => s.Warehouse.Id == warehouse.Id).ToListAsync();

        var stocktake = Stocktake.Start(warehouse, clock.Today(), stocks, inProgress);
        db.Add(stocktake);
        await db.SaveChangesAsync();
        return View(stocktake);
    }

    /// <summary>数えた数を入れる。明細に無い商品は足す(無効な商品は足せない。帳簿にある商品は無効でも数える)。</summary>
    public async Task<StocktakeView> CountAsync(long id, CountStocktakeLine request)
    {
        Permissions.Require(user, Operation.Stocktake);
        await using var db = await sessions.CreateDbContextAsync();
        var stocktake = await LoadAsync(db, id);
        var product = await db.Products.SingleOrDefaultAsync(p => p.Code == request.ProductCode)
            ?? throw new InvalidInputException($"商品コード {request.ProductCode} の商品が無い。");

        stocktake.Count(product, request.Quantity);
        await db.SaveChangesAsync();
        return View(stocktake);
    }

    /// <summary>確定する。数えた数 − 帳簿の数 を、棚卸日の調整の入出庫にする。</summary>
    public async Task<StocktakeView> ConfirmStocktakeAsync(long id)
    {
        Permissions.Require(user, Operation.Stocktake);
        await using var db = await sessions.CreateDbContextAsync();
        var stocktake = await LoadAsync(db, id);
        var stocks = await db.Stocks.Include(s => s.Product).Include(s => s.Warehouse).Where(s => s.Warehouse.Id == stocktake.Warehouse.Id).ToListAsync();

        var result = stocktake.Confirm(stocks);
        db.AddRange(result.Created);
        db.AddRange(result.Movements);
        await db.SaveChangesAsync();
        return View(stocktake);
    }

    /// <summary>中止する(調整の入出庫は作らない)。</summary>
    public async Task<StocktakeView> CancelStocktakeAsync(long id)
    {
        Permissions.Require(user, Operation.Stocktake);
        await using var db = await sessions.CreateDbContextAsync();
        var stocktake = await LoadAsync(db, id);

        stocktake.Cancel();
        await db.SaveChangesAsync();
        return View(stocktake);
    }

    private static async Task<Stocktake> LoadAsync(SalesCoreDbContext db, long id) =>
        await db.Stocktakes.Include(s => s.Warehouse).Include(s => s.Lines).ThenInclude(l => l.Product).SingleOrDefaultAsync(s => s.Id == id)
            ?? throw new NotFoundException($"棚卸 {id} が無い。");

    private static StocktakeView View(Stocktake s) => new(
        s.Id, s.Warehouse.Code, s.CountedOn, Stocktake.StatusText(s.Status),
        s.Lines.OrderBy(l => l.Product.Code, StringComparer.Ordinal)
            .Select(l => new StocktakeLineView(l.Product.Code, l.Product.Name, l.BookQuantity, l.CountedQuantity)).ToList());
}
