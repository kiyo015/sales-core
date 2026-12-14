using Microsoft.EntityFrameworkCore;
using SalesCore.Domain;
using SalesCore.Infrastructure.Persistence;

namespace SalesCore.Application;

/// <summary>
/// 発注のユースケース(2026-12-11)。登録・取消は購買と管理者、参照は全員(業務ルール集「8.」の「役割」)。
/// 業務の判断(状態・数量・発注日)は Domain が行い、ここではマスタと仕入単価を引く。番号は DB が振る。
/// 「今日」(発注日・入荷日・検収日の上限、赤伝の日付)は、サーバーの時計の日本時間で決める。
/// 入荷・検収・仕入の取消(2026-12-14)も ここに置く(発注の累計を変える操作なので)。入荷・検収と仕入の取消は購買と管理者。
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
        // 番号は射影で一緒に読む(PR #43 の AIレビューの Minor 3)。金額は明細から Money で足す(DB の SUM に任せない)
        var orders = await db.PurchaseOrders.AsNoTracking().Include(o => o.Supplier).Include(o => o.Warehouse).Include(o => o.Lines)
            .OrderByDescending(o => o.Id).Select(o => new { Order = o, Number = EF.Property<string>(o, "Number") }).ToListAsync();
        return orders.Select(o => new PurchaseOrderSummary(
                o.Order.Id, o.Number, o.Order.Status.ToString(), o.Order.Supplier.Code, o.Order.Warehouse.Code, o.Order.OrderedOn, o.Order.Amount.Yen))
            .ToList();
    }

    public async Task<PurchaseOrderView> GetAsync(long id)
    {
        Permissions.Require(user, Operation.ViewPurchasing);
        await using var db = await sessions.CreateDbContextAsync();
        return await ReadAsync(db, id);
    }

    /// <summary>取り消せるのは発注済(入荷の累計が0の時)だけ(2026-12-11 本人の決定、2026-12-14 に言い直し)。同時の入荷とは発注の版数で後の方が 409。</summary>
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

    /// <summary>
    /// 入荷する(発注の累計に足すだけ。在庫と仕入は検収で動く)。入荷日は発注日から日本時間の今日まで(2026-12-14 本人の決定)。
    /// 棚卸の実施中でも受け付ける(在庫を動かさないので。同じ日の本人の決定)。同じ発注への同時の入荷は、発注の版数で後の方が 409。
    /// </summary>
    public async Task<GoodsReceiptView> ReceiveAsync(long orderId, ReceiveGoods request)
    {
        Permissions.Require(user, Operation.ReceiveGoods);
        await using var db = await sessions.CreateDbContextAsync();
        // 明細の商品も読む(超過の理由に商品コードを出す。読み忘れると 409 でなく 500。PR #43 の AIレビューの Minor 2)
        var order = await db.PurchaseOrders.Include(o => o.Lines).ThenInclude(l => l.Product).SingleOrDefaultAsync(o => o.Id == orderId)
            ?? throw NotFound(orderId);
        var receivedOn = request.ReceivedOn ?? throw new InvalidInputException("入荷日を入れる。");
        var lines = (request.Lines ?? []).Select(l => l ?? throw new InvalidInputException("明細が空(null)。")).Select(l => new PurchaseLineQuantity(
            order.Lines.SingleOrDefault(line => line.Id == l.PurchaseOrderLineId)
                ?? throw new InvalidInputException($"発注明細 {l.PurchaseOrderLineId} はこの発注の明細ではない。"),
            l.Quantity));

        var receipt = order.Receive(receivedOn, lines, clock.Today());
        db.Add(receipt);
        await db.SaveChangesAsync();
        return await ReadReceiptAsync(db, receipt.Id);
    }

    /// <summary>発注の入荷(入荷した順)。</summary>
    public async Task<IReadOnlyList<GoodsReceiptView>> ListReceiptsAsync(long orderId)
    {
        Permissions.Require(user, Operation.ViewPurchasing);
        await using var db = await sessions.CreateDbContextAsync();
        if (!await db.PurchaseOrders.AnyAsync(o => o.Id == orderId)) throw NotFound(orderId);
        var ids = await db.GoodsReceipts.Where(r => r.PurchaseOrder.Id == orderId).OrderBy(r => r.Id).Select(r => r.Id).ToListAsync();
        var receipts = new List<GoodsReceiptView>();
        // ponytail: 入荷ごとに読む(1件の発注の入荷は数件。出荷の一覧と同じ)。増えたらまとめて読む
        foreach (var id in ids)
        {
            receipts.Add(await ReadReceiptAsync(db, id));
        }
        return receipts;
    }

    public async Task<GoodsReceiptView> GetReceiptAsync(long id)
    {
        Permissions.Require(user, Operation.ViewPurchasing);
        await using var db = await sessions.CreateDbContextAsync();
        return await ReadReceiptAsync(db, id);
    }

    /// <summary>
    /// 検収する。合格の数だけ検収日に仕入を立てて入庫し、不合格の数は発注の残りに戻す(2026-12-14 本人の決定)。
    /// 税率は検収日の税率を明細に写す。実施中の棚卸がある倉庫と、最後に確定した棚卸日以前の検収日では検収できない(出荷の確定と同じ)。
    /// </summary>
    public async Task<GoodsReceiptView> InspectAsync(long id, InspectGoods request)
    {
        Permissions.Require(user, Operation.ReceiveGoods);
        await using var db = await sessions.CreateDbContextAsync();
        var receipt = await db.GoodsReceipts
                .Include(r => r.Lines).ThenInclude(l => l.OrderLine).ThenInclude(l => l.Product).ThenInclude(p => p.TaxCategory)
                .Include(r => r.PurchaseOrder.Lines).Include(r => r.PurchaseOrder.Supplier).Include(r => r.PurchaseOrder.Warehouse)
                .SingleOrDefaultAsync(r => r.Id == id)
            ?? throw ReceiptNotFound(id);
        var inspectedOn = request.InspectedOn ?? throw new InvalidInputException("検収日を入れる。");
        var lines = (request.Lines ?? []).Select(l => l ?? throw new InvalidInputException("明細が空(null)。")).Select(l => new AcceptedQuantity(
            receipt.Lines.SingleOrDefault(line => line.Id == l.GoodsReceiptLineId)
                ?? throw new InvalidInputException($"入荷明細 {l.GoodsReceiptLineId} はこの入荷の明細ではない。"),
            l.AcceptedQuantity ?? throw new InvalidInputException($"入荷明細 {l.GoodsReceiptLineId} の合格の数を入れる(全部不合格なら 0)。")))
            .ToList();
        var warehouse = receipt.PurchaseOrder.Warehouse;
        Stocktake.EnsureCanMove(warehouse, await SalesOrderUseCases.StocktakesAsync(db, warehouse), inspectedOn, "検収日");
        var taxRates = new Dictionary<Product, TaxRate>();
        foreach (var product in receipt.Lines.Select(l => l.OrderLine.Product).Distinct())
        {
            taxRates[product] = await SalesOrderUseCases.TaxRateOnAsync(db, product, inspectedOn);
        }

        var record = receipt.Inspect(inspectedOn, lines, taxRates, clock.Today());
        if (record is not null)
        {
            await MoveStocksAsync(db, record);
            db.Add(record);
        }
        await db.SaveChangesAsync();
        return await ReadReceiptAsync(db, id);
    }

    public async Task<PurchaseRecordView> GetPurchaseRecordAsync(long id)
    {
        Permissions.Require(user, Operation.ViewPurchasing);
        await using var db = await sessions.CreateDbContextAsync();
        return await ReadPurchaseRecordAsync(db, id);
    }

    /// <summary>
    /// 仕入を取り消す(赤黒)。日本時間の今日の赤伝を作って入庫を打ち消し、取り消した数を発注の残りに戻す(2026-12-14 本人の決定)。
    /// 実在庫が足りなければ止める(409)。棚卸の実施中と、今日が最後の棚卸日以前なら止める(出荷の確定と同じ)。
    /// 同時に2人が取り消した時は、一意インデックス(赤伝は元の仕入を1つだけ指す)が先に止め、後の方が 409(元の仕入の版数も守る)。
    /// </summary>
    public async Task<PurchaseRecordView> CancelPurchaseRecordAsync(long id)
    {
        Permissions.Require(user, Operation.CancelPurchase);
        await using var db = await sessions.CreateDbContextAsync();
        var record = await db.PurchaseRecords
                .Include(r => r.Lines).ThenInclude(l => l.Product)
                .Include(r => r.Lines).ThenInclude(l => l.GoodsReceiptLine).ThenInclude(l => l.OrderLine)
                .Include(r => r.GoodsReceipt.PurchaseOrder.Lines).Include(r => r.GoodsReceipt.PurchaseOrder.Warehouse).Include(r => r.Supplier)
                .SingleOrDefaultAsync(r => r.Id == id)
            ?? throw PurchaseRecordNotFound(id);
        var today = clock.Today();
        var warehouse = record.GoodsReceipt.PurchaseOrder.Warehouse;
        Stocktake.EnsureCanMove(warehouse, await SalesOrderUseCases.StocktakesAsync(db, warehouse), today, "仕入の取消の日");

        var reversal = record.Cancel(today);
        await MoveStocksAsync(db, reversal);
        db.Add(reversal);
        await db.SaveChangesAsync();
        return await ReadPurchaseRecordAsync(db, reversal.Id);
    }

    // 仕入の倉庫の在庫を読んで入出庫を作る。在庫の行が無い商品は Domain が作るので、足す
    private static async Task MoveStocksAsync(SalesCoreDbContext db, PurchaseRecord record)
    {
        var warehouse = record.GoodsReceipt.PurchaseOrder.Warehouse;
        var productIds = record.Lines.Select(l => l.Product.Id).Distinct().ToList();
        var stocks = await db.Stocks.Include(s => s.Product).Include(s => s.Warehouse)
            .Where(s => s.Warehouse.Id == warehouse.Id && productIds.Contains(s.Product.Id)).ToListAsync();
        var existing = stocks.Count;
        db.AddRange(record.MoveStocks(stocks));
        db.AddRange(stocks.Skip(existing));
    }

    private static async Task<GoodsReceiptView> ReadReceiptAsync(SalesCoreDbContext db, long id)
    {
        var receipt = await db.GoodsReceipts.AsNoTracking().Include(r => r.PurchaseOrder).Include(r => r.Lines).ThenInclude(l => l.OrderLine).ThenInclude(l => l.Product)
                .Where(r => r.Id == id).Select(r => new { Receipt = r, Number = EF.Property<string>(r, "Number") }).SingleOrDefaultAsync()
            ?? throw ReceiptNotFound(id);
        var recordId = await db.PurchaseRecords.Where(p => p.GoodsReceipt.Id == id && p.ReversesId == null).Select(p => (long?)p.Id).SingleOrDefaultAsync();
        var r = receipt.Receipt;
        return new GoodsReceiptView(r.Id, receipt.Number, r.PurchaseOrder.Id, r.Status.ToString(), r.ReceivedOn, r.InspectedOn,
            r.Lines.OrderBy(l => l.Id).Select(l => new GoodsReceiptLineView(l.Id, l.OrderLine.Id, l.OrderLine.Product.Code, l.Quantity, l.AcceptedQuantity)).ToList(),
            recordId);
    }

    private static async Task<PurchaseRecordView> ReadPurchaseRecordAsync(SalesCoreDbContext db, long id)
    {
        var read = await db.PurchaseRecords.AsNoTracking().Include(r => r.Supplier).Include(r => r.GoodsReceipt.PurchaseOrder.Warehouse)
                .Include(r => r.Lines).ThenInclude(l => l.Product)
                .Where(r => r.Id == id).Select(r => new { Record = r, Number = EF.Property<string>(r, "Number") }).SingleOrDefaultAsync()
            ?? throw PurchaseRecordNotFound(id);
        var r = read.Record;
        return new PurchaseRecordView(r.Id, read.Number, r.GoodsReceipt.Id, r.Supplier.Code, r.GoodsReceipt.PurchaseOrder.Warehouse.Code, r.RecordedOn,
            r.IsCancelled, r.ReversesId, r.Amount.Yen,
            r.Lines.OrderBy(l => l.Id).Select(l => new PurchaseRecordLineView(l.Product.Code, l.Quantity, l.UnitCost, l.TaxRate.Percent, l.Amount.Yen)).ToList());
    }

    private static NotFoundException ReceiptNotFound(long id) => new($"入荷 {id} が無い。");

    private static NotFoundException PurchaseRecordNotFound(long id) => new($"仕入 {id} が無い。");
}
