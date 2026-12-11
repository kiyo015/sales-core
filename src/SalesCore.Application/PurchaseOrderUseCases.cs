using Microsoft.EntityFrameworkCore;
using SalesCore.Domain;
using SalesCore.Infrastructure.Persistence;

namespace SalesCore.Application;

/// <summary>
/// 発注のユースケース(2026-12-11)。登録・取消は購買と管理者、参照は全員(業務ルール集「8.」の「役割」)。
/// 業務の判断(状態・数量・発注日)は Domain が行い、ここではマスタと仕入単価を引く。番号は DB が振る。
/// 「今日」(発注日の上限)は、サーバーの時計の日本時間で決める。入荷は Day70。
/// </summary>
public sealed class PurchaseOrderUseCases(IDbContextFactory<SalesCoreDbContext> sessions, ICurrentUser user, TimeProvider clock)
{
    /// <summary>
    /// 発注を登録する。単価は、明細で指定 → 発注日に有効な仕入単価(2026-12-07 本人の決定)。どちらも無ければ拒む
    /// (標準の原価は持たない)。決めた単価は明細に写す。承認は無く、発注済で始まる(2026-12-11 本人の決定)。
    /// </summary>
    public async Task<PurchaseOrderView> CreateAsync(CreatePurchaseOrder request)
    {
        Permissions.Require(user, Operation.ManagePurchaseOrder);
        var orderedOn = request.OrderedOn ?? throw new InvalidInputException("発注日を入れる。");
        await using var db = await sessions.CreateDbContextAsync();
        if (string.IsNullOrWhiteSpace(request.SupplierCode)) throw new InvalidInputException("仕入先を選ぶ。");
        if (string.IsNullOrWhiteSpace(request.WarehouseCode)) throw new InvalidInputException("倉庫を選ぶ。");
        var supplier = await db.Suppliers.SingleOrDefaultAsync(s => s.Code == request.SupplierCode && s.IsActive)
            ?? throw new InvalidInputException($"仕入先コード {request.SupplierCode} の仕入先が無い(無効を含む)。");
        var warehouse = await db.Warehouses.SingleOrDefaultAsync(w => w.Code == request.WarehouseCode && w.IsActive)
            ?? throw new InvalidInputException($"倉庫コード {request.WarehouseCode} の倉庫が無い(無効を含む)。");
        // ponytail: 仕入先の有効な単価を全部読む。商品が増えたら、明細の商品で絞る(受注の得意先別単価と同じ)
        var prices = await db.SupplierPrices.Include(p => p.Supplier).Include(p => p.Product)
            .Where(p => p.Supplier.Id == supplier.Id && p.IsActive).ToListAsync();

        var lines = new List<PurchaseOrderLine>();
        foreach (var requested in request.Lines ?? [])
        {
            _ = requested ?? throw new InvalidInputException("明細が空(null)。");
            var product = await SalesOrderUseCases.ActiveProductAsync(db, requested.ProductCode);
            var unitCost = SupplierPrice.UnitCostFor(supplier, product, orderedOn, prices, requested.UnitCost)
                ?? throw new InvalidInputException(
                    $"{supplier.Code} の {product.Code} に、発注日 {orderedOn:yyyy-MM-dd} に有効な仕入単価が無い。明細で単価を入れる。");
            lines.Add(new PurchaseOrderLine(product, requested.Quantity, unitCost));
        }

        var order = new PurchaseOrder(supplier, warehouse, orderedOn, lines, clock.Today());
        db.Add(order);
        await db.SaveChangesAsync();
        return await ReadAsync(db, order.Id);
    }

    /// <summary>発注の一覧。新しい順(登録の順)。金額は税抜合計。</summary>
    // ponytail: 全件を読む。件数が増えたら、期間や状態で絞る・ページに分ける(受注の一覧と同じ)
    public async Task<IReadOnlyList<PurchaseOrderSummary>> ListAsync()
    {
        Permissions.Require(user, Operation.ViewPurchasing);
        await using var db = await sessions.CreateDbContextAsync();
        var orders = await db.PurchaseOrders.AsNoTracking().Include(o => o.Supplier).Include(o => o.Warehouse).Include(o => o.Lines)
            .OrderByDescending(o => o.Id).ToListAsync();
        var numbers = await db.PurchaseOrders.Select(o => new { o.Id, Number = EF.Property<string>(o, "Number") }).ToDictionaryAsync(o => o.Id, o => o.Number);
        return orders.Select(o => new PurchaseOrderSummary(
                o.Id, numbers[o.Id], o.Status.ToString(), o.Supplier.Code, o.Warehouse.Code, o.OrderedOn, o.Amount.Yen))
            .ToList();
    }

    public async Task<PurchaseOrderView> GetAsync(long id)
    {
        Permissions.Require(user, Operation.ViewPurchasing);
        await using var db = await sessions.CreateDbContextAsync();
        return await ReadAsync(db, id);
    }

    /// <summary>取り消せるのは発注済(入荷が1件も無い時)だけ(2026-12-11 本人の決定)。同時の入荷とは発注の版数で後の方が 409。</summary>
    public async Task<PurchaseOrderView> CancelAsync(long id)
    {
        Permissions.Require(user, Operation.ManagePurchaseOrder);
        await using var db = await sessions.CreateDbContextAsync();
        var order = await db.PurchaseOrders.SingleOrDefaultAsync(o => o.Id == id) ?? throw NotFound(id);
        order.Cancel();
        await db.SaveChangesAsync();
        return await ReadAsync(db, id);
    }

    // 変更の後の読み直しにも使うので、参照の検査はしない(受注と同じ)
    private static async Task<PurchaseOrderView> ReadAsync(SalesCoreDbContext db, long id)
    {
        var order = await db.PurchaseOrders.AsNoTracking()
                .Include(o => o.Supplier).Include(o => o.Warehouse).Include(o => o.Lines).ThenInclude(l => l.Product)
                .SingleOrDefaultAsync(o => o.Id == id)
            ?? throw NotFound(id);
        var number = await db.PurchaseOrders.Where(o => o.Id == id).Select(o => EF.Property<string>(o, "Number")).SingleAsync();
        return new PurchaseOrderView(order.Id, number, order.Status.ToString(), order.Supplier.Code, order.Warehouse.Code, order.OrderedOn, order.Amount.Yen,
            order.Lines.OrderBy(l => l.Id)
                .Select(l => new PurchaseOrderLineView(l.Id, l.Product.Code, l.Quantity, l.UnitCost, l.ReceivedQuantity, l.RemainingQuantity))
                .ToList());
    }

    private static NotFoundException NotFound(long id) => new($"発注 {id} が無い。");
}
