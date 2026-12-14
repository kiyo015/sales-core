using Microsoft.EntityFrameworkCore;
using SalesCore.Domain;
using SalesCore.Infrastructure.Persistence;

namespace SalesCore.Application;

/// <summary>
/// 受注・出荷のユースケース。1回の呼び出しが1回の操作で、DB から読み直したものに Domain の操作をして保存する。
/// 業務の判断(状態遷移・数量・金額)は Domain が行い、ここではマスタを引き、エンティティに無い列
/// (番号以外のシャドウプロパティ: 得意先・商品・倉庫)を埋める。番号は DB が振る。
/// DbContext は操作ごとに作って捨てる(<paramref name="sessions"/>)。画面ではユースケースが回線の間ずっと生きるので、
/// 前の操作で読んだデータを次の操作に持ち越さない(本人の決定 2026-10-30。CircuitLifetimeTests)。
/// 「今日」(出荷日の上限)は、サーバーの時計の日本時間で決める。
/// </summary>
public sealed class SalesOrderUseCases(IDbContextFactory<SalesCoreDbContext> sessions, ICurrentUser user, TimeProvider clock, ApprovalThreshold threshold)
{
    /// <summary>
    /// 受注を登録する。単価を省くと、受注日に有効な請求先の得意先別単価、無ければ商品の標準単価(<see cref="CustomerPrice.UnitPriceFor"/>)。
    /// 請求先は、登録する時の得意先マスタの請求先(2026-11-16 本人の決定)。税率は受注日時点の商品の税区分の税率。
    /// </summary>
    public async Task<SalesOrderView> CreateAsync(CreateSalesOrder request)
    {
        Permissions.Require(user, Operation.RegisterSalesOrder);
        await using var db = await sessions.CreateDbContextAsync();
        var customer = await ActiveCustomerAsync(db, request.CustomerCode);
        var prices = await CustomerPricesAsync(db, customer);

        var lines = new List<(SalesOrderLine Line, Product Product)>();
        foreach (var requested in request.Lines ?? [])
        {
            _ = requested ?? throw new InvalidInputException("明細が空(null)。");
            var product = await ActiveProductAsync(db, requested.ProductCode);
            var rate = await TaxRateOnAsync(db, product, request.OrderedOn);
            var unitPrice = CustomerPrice.UnitPriceFor(customer, product, request.OrderedOn, prices, requested.UnitPrice);
            lines.Add((new SalesOrderLine(requested.Quantity, unitPrice, rate), product));
        }

        var order = new SalesOrder(customer, request.OrderedOn, lines.Select(l => l.Line), threshold.Amount);
        db.Add(order);
        foreach (var (line, product) in lines)
        {
            db.Entry(line).Property("ProductId").CurrentValue = product.Id;
        }
        await db.SaveChangesAsync();
        return await ReadOrderAsync(db, order.Id);
    }

    /// <summary>
    /// 受注の画面で、商品を選んだ時に入れる単価の初期値。登録の時と同じ決め方(得意先別単価 → 標準単価)。
    /// 得意先か商品を選んでいなければ null(画面は空欄のままにする)。
    /// </summary>
    public async Task<decimal?> UnitPriceForAsync(string? customerCode, string? productCode, DateOnly orderedOn)
    {
        Permissions.Require(user, Operation.RegisterSalesOrder);
        await using var db = await sessions.CreateDbContextAsync();
        return await UnitPriceForAsync(db, customerCode, productCode, orderedOn);
    }

    // 受注と見積の画面の単価の問い合わせで共有する(決め方は登録と同じ。得意先・商品が無い・無効なら null)
    internal static async Task<decimal?> UnitPriceForAsync(SalesCoreDbContext db, string? customerCode, string? productCode, DateOnly on)
    {
        var customer = await db.Customers.Include(c => c.BillingCustomer).SingleOrDefaultAsync(c => c.Code == customerCode && c.IsActive);
        var product = await db.Products.SingleOrDefaultAsync(p => p.Code == productCode && p.IsActive);
        if (customer is null || product is null) return null;
        return CustomerPrice.UnitPriceFor(customer, product, on, await CustomerPricesAsync(db, customer));
    }

    // 受注と見積の登録で共有する(得意先・商品の引き方と理由の文言をそろえる)。請求先も読む(得意先別単価は請求先のもの)
    internal static async Task<Customer> ActiveCustomerAsync(SalesCoreDbContext db, string? code)
    {
        // 画面で選ばずに送った時(空)は、「コード  の…が無い」でなく、選ぶよう求める
        if (string.IsNullOrWhiteSpace(code)) throw new InvalidInputException("得意先を選ぶ。");
        return await db.Customers.Include(c => c.BillingCustomer).SingleOrDefaultAsync(c => c.Code == code && c.IsActive)
            ?? throw new InvalidInputException($"得意先コード {code} の得意先が無い(無効を含む)。");
    }

    internal static async Task<Product> ActiveProductAsync(SalesCoreDbContext db, string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) throw new InvalidInputException("明細の商品を選ぶ。");
        return await db.Products.Include(p => p.TaxCategory).SingleOrDefaultAsync(p => p.Code == code && p.IsActive)
            ?? throw new InvalidInputException($"商品コード {code} の商品が無い(無効を含む)。");
    }

    // 請求先の有効な得意先別単価(商品と期間は Domain が選ぶ)。同じ DbContext で読むので、得意先・商品は同じインスタンスになる
    // ponytail: 請求先の単価を全部読む。商品が増えたら、明細の商品で絞る
    internal static Task<List<CustomerPrice>> CustomerPricesAsync(SalesCoreDbContext db, Customer customer)
    {
        var billingId = customer.BillingTarget.Id;
        return db.CustomerPrices.Include(p => p.Customer).Include(p => p.Product)
            .Where(p => p.Customer.Id == billingId && p.IsActive).ToListAsync();
    }

    /// <summary>受注の一覧。新しい順(登録の順)。金額は税抜合計。</summary>
    // ponytail: 全件を読む。件数が増えたら、期間や状態で絞る・ページに分ける
    public async Task<IReadOnlyList<SalesOrderSummary>> ListAsync()
    {
        Permissions.Require(user, Operation.ViewSalesOrder);
        await using var db = await sessions.CreateDbContextAsync();
        var orders = await db.SalesOrders.AsNoTracking().Include(o => o.Lines).OrderByDescending(o => o.Id).ToListAsync();
        var headers = await (
                from o in db.SalesOrders
                join c in db.Customers on EF.Property<long>(o, "CustomerId") equals c.Id
                select new { o.Id, Number = EF.Property<string>(o, "Number"), OrderedOn = o.OrderedOn, CustomerCode = c.Code })
            .ToDictionaryAsync(h => h.Id);
        // 金額は明細から Money で足す(DB の SUM に任せない)
        return orders.Select(o => new SalesOrderSummary(
                o.Id, headers[o.Id].Number, o.Status.ToString(), headers[o.Id].CustomerCode, headers[o.Id].OrderedOn, o.Amount.Yen))
            .ToList();
    }

    public async Task<SalesOrderView> GetAsync(long id)
    {
        Permissions.Require(user, Operation.ViewSalesOrder);
        await using var db = await sessions.CreateDbContextAsync();
        return await ReadOrderAsync(db, id);
    }

    // 変更の後の読み直しにも使うので、参照の検査はしない(検査は呼ぶ側の入口で済んでいる。PR #11 の AIレビューの Minor)
    internal static async Task<SalesOrderView> ReadOrderAsync(SalesCoreDbContext db, long id)
    {
        var order = await db.SalesOrders.AsNoTracking().Include(o => o.Lines).SingleOrDefaultAsync(o => o.Id == id)
            ?? throw new NotFoundException($"受注 {id} が無い。");
        var header = await (
                from o in db.SalesOrders
                join c in db.Customers on EF.Property<long>(o, "CustomerId") equals c.Id
                where o.Id == id
                select new { Number = EF.Property<string>(o, "Number"), OrderedOn = o.OrderedOn, CustomerCode = c.Code })
            .SingleAsync();
        var lineIds = order.Lines.Select(l => l.Id).ToList();
        var productCodes = await (
                from l in db.Set<SalesOrderLine>()
                join p in db.Products on EF.Property<long>(l, "ProductId") equals p.Id
                where lineIds.Contains(l.Id)
                select new { l.Id, p.Code })
            .ToDictionaryAsync(l => l.Id, l => l.Code);

        return new SalesOrderView(order.Id, header.Number, order.Status.ToString(), header.CustomerCode, header.OrderedOn, order.Amount.Yen,
            order.Lines.OrderBy(l => l.Id)
                .Select(l => new SalesOrderLineView(l.Id, productCodes[l.Id], l.Quantity, l.UnitPrice, l.TaxRate.Percent, l.ShippedQuantity, l.RemainingQuantity))
                .ToList());
    }

    /// <summary>
    /// 受付の受注は営業も承認できる。承認待ち(登録の時に税抜合計が基準額以上)は管理者だけ(業務ルール集「承認」)。
    /// どちらに当たるかは状態で決める(判定は登録の時の基準額。承認の時に金額で判定し直さない)。
    /// </summary>
    public Task<SalesOrderView> ApproveAsync(long id) => ChangeOrderAsync(id, Operation.ApproveSalesOrder, order =>
    {
        if (order.Status is SalesOrderStatus.PendingApproval) Permissions.Require(user, Operation.ApprovePendingSalesOrder);
        order.Approve();
    });

    /// <summary>
    /// 受注を取り消す。指示のままの出荷があれば取り消せない(2026-12-09 本人の決定。先に出荷の指示を取り消し、引当はそこで戻る)。
    /// 同時に出荷を指示されても、指示が受注の版数を上げるので、後の方が 409 になる。
    /// </summary>
    public async Task<SalesOrderView> CancelAsync(long id)
    {
        Permissions.Require(user, Operation.CancelSalesOrder);
        await using var db = await sessions.CreateDbContextAsync();
        var order = await LoadOrderAsync(db, id);
        var instructed = await db.Shipments
            .Where(s => EF.Property<long>(s, "SalesOrderId") == id && s.Status == ShipmentStatus.Instructed)
            .OrderBy(s => s.Id).Select(s => EF.Property<string>(s, "Number")).ToListAsync();
        if (instructed.Count > 0)
        {
            throw new BusinessRuleException($"指示のままの出荷がある受注は取り消せない({string.Join("、", instructed)})。先に出荷の指示を取り消す。");
        }
        order.Cancel();
        await db.SaveChangesAsync();
        return await ReadOrderAsync(db, id);
    }

    /// <summary>
    /// 出荷を指示し、その倉庫の在庫を引き当てる(2026-12-03 本人の決定)。使える数が足りなければ、足りない商品をすべて並べて止める。
    /// 受注の状態と出荷済み数量は、確定するまで変わらない。同時の指示は在庫の版数、同時の受注の取消は受注の版数で後の方が 409。
    /// </summary>
    public async Task<ShipmentView> InstructShipmentAsync(long orderId, InstructShipment request)
    {
        Permissions.Require(user, Operation.InstructShipment);
        if (string.IsNullOrWhiteSpace(request.WarehouseCode)) throw new InvalidInputException("倉庫を選ぶ。");
        await using var db = await sessions.CreateDbContextAsync();
        var order = await LoadOrderAsync(db, orderId);
        var warehouse = await db.Warehouses.SingleOrDefaultAsync(w => w.Code == request.WarehouseCode && w.IsActive)
            ?? throw new InvalidInputException($"倉庫コード {request.WarehouseCode} の倉庫が無い(無効を含む)。");
        var lines = (request.Lines ?? []).Select(l => l ?? throw new InvalidInputException("明細が空(null)。")).Select(l => new OrderLineQuantity(
            order.Lines.SingleOrDefault(line => line.Id == l.OrderLineId)
                ?? throw new InvalidInputException($"受注明細 {l.OrderLineId} はこの受注の明細ではない。"),
            l.Quantity));

        var shipment = order.InstructShipment(lines);
        var products = await ProductsOfAsync(db, shipment);
        StockAllocation.Allocate(warehouse, products, await StocksAsync(db, warehouse, products));
        db.Add(shipment);
        db.Entry(shipment).Property("WarehouseId").CurrentValue = warehouse.Id; // 受注の版数は DbContext が上げる(同時の受注の取消を止める)
        await db.SaveChangesAsync();
        return await ReadShipmentAsync(db, shipment.Id);
    }

    public async Task<ShipmentView> GetShipmentAsync(long id)
    {
        Permissions.Require(user, Operation.ViewShipment);
        await using var db = await sessions.CreateDbContextAsync();
        return await ReadShipmentAsync(db, id);
    }

    /// <summary>受注に出した出荷(指示・確定・取消のすべて)。指示した順。</summary>
    // ponytail: 出荷ごとに読む(1件ずつ問い合わせる)。1件の受注の出荷は数件なので、増えたらまとめて読む
    public async Task<IReadOnlyList<ShipmentView>> ListShipmentsAsync(long orderId)
    {
        Permissions.Require(user, Operation.ViewShipment);
        await using var db = await sessions.CreateDbContextAsync();
        // 出荷の無い受注(空の一覧)と、無い受注(404)を分ける。ほかの参照と同じ
        if (!await db.SalesOrders.AnyAsync(o => o.Id == orderId)) throw new NotFoundException($"受注 {orderId} が無い。");
        var ids = await db.Shipments.Where(s => EF.Property<long>(s, "SalesOrderId") == orderId).OrderBy(s => s.Id).Select(s => s.Id).ToListAsync();
        var shipments = new List<ShipmentView>();
        foreach (var id in ids)
        {
            shipments.Add(await ReadShipmentAsync(db, id));
        }
        return shipments;
    }

    private static async Task<ShipmentView> ReadShipmentAsync(SalesCoreDbContext db, long id)
    {
        var shipment = await db.Shipments.AsNoTracking().Include(s => s.Lines).ThenInclude(l => l.OrderLine).SingleOrDefaultAsync(s => s.Id == id)
            ?? throw new NotFoundException($"出荷 {id} が無い。");
        var header = await db.Shipments.Where(s => s.Id == id)
            .Select(s => new { Number = EF.Property<string>(s, "Number"), OrderId = EF.Property<long>(s, "SalesOrderId") })
            .SingleAsync();
        var record = await db.SalesRecords.Where(r => r.Shipment != null && r.Shipment.Id == id)
            .Select(r => new SalesRecordView(r.Id, EF.Property<string>(r, "Number"), r.RecordedOn, 0m))
            .SingleOrDefaultAsync();
        if (record is not null)
        {
            // 金額は明細から Money で足す(DB の SUM に任せない)
            var amount = (await db.SalesRecords.AsNoTracking().Include(r => r.Lines).SingleAsync(r => r.Id == record.Id)).Amount;
            record = record with { Amount = amount.Yen };
        }

        return new ShipmentView(shipment.Id, header.Number, shipment.Status.ToString(), header.OrderId, shipment.ShippedOn,
            shipment.Lines.OrderBy(l => l.Id).Select(l => new ShipmentLineView(l.OrderLine.Id, l.Quantity)).ToList(), record);
    }

    /// <summary>
    /// 出荷を確定し、売上を計上する。売上の請求先は、確定した時点の得意先の請求先を写す(Domain が決める)。
    /// 引当を外して出荷日の出庫を作る。実施中の棚卸がある倉庫と、最後に確定した棚卸日以前の出荷日では確定できない。
    /// </summary>
    public async Task<ShipmentView> ConfirmShipmentAsync(long id, ConfirmShipment request)
    {
        Permissions.Require(user, Operation.ConfirmShipment);
        await using var db = await sessions.CreateDbContextAsync();
        var shipment = await db.Shipments.Include("_order.Lines").Include("_order.Customer.BillingCustomer")
                .Include(s => s.Lines).ThenInclude(l => l.OrderLine).SingleOrDefaultAsync(s => s.Id == id)
            ?? throw new NotFoundException($"出荷 {id} が無い。");
        MonthlyClosing.EnsureOpen(await MonthlyClosingUseCases.LatestAsync(db), request.ShippedOn, "出荷日");
        // 出荷日(売上日)は日本時間の今日まで(2026-12-01 本人の決定)。先の日付だと、まだ来ていない日の売上が立つ
        var today = clock.Today();
        if (request.ShippedOn > today) throw new InvalidInputException($"出荷日 {request.ShippedOn:yyyy-MM-dd} は、今日({today:yyyy-MM-dd})より先にできない。");

        var warehouse = await WarehouseOfAsync(db, shipment);
        Stocktake.EnsureCanMove(warehouse, await StocktakesAsync(db, warehouse), request.ShippedOn, "出荷日");

        var record = shipment.Confirm(request.ShippedOn);
        var products = await ProductsOfAsync(db, shipment);
        db.AddRange(StockAllocation.Ship(warehouse, products, await StocksAsync(db, warehouse, products), request.ShippedOn));
        db.Add(record);
        await db.SaveChangesAsync();
        return await ReadShipmentAsync(db, id);
    }

    public async Task<ShipmentView> CancelShipmentAsync(long id)
    {
        Permissions.Require(user, Operation.CancelShipment);
        await using var db = await sessions.CreateDbContextAsync();
        var shipment = await db.Shipments.Include(s => s.Lines).ThenInclude(l => l.OrderLine).SingleOrDefaultAsync(s => s.Id == id)
            ?? throw new NotFoundException($"出荷 {id} が無い。");
        shipment.Cancel();
        var warehouse = await WarehouseOfAsync(db, shipment);
        var products = await ProductsOfAsync(db, shipment);
        StockAllocation.Release(warehouse, products, await StocksAsync(db, warehouse, products)); // 指示した時に引き当てた数を戻す
        await db.SaveChangesAsync();
        return await ReadShipmentAsync(db, id);
    }

    private async Task<SalesOrderView> ChangeOrderAsync(long id, Operation operation, Action<SalesOrder> change)
    {
        Permissions.Require(user, operation);
        await using var db = await sessions.CreateDbContextAsync();
        change(await LoadOrderAsync(db, id));
        await db.SaveChangesAsync();
        return await ReadOrderAsync(db, id);
    }

    // 受注明細は商品を持たない(列 ProductId だけ)ので、出荷明細ごとの商品を DB から読む
    private static async Task<IReadOnlyList<ShipmentLineProduct>> ProductsOfAsync(SalesCoreDbContext db, Shipment shipment)
    {
        var ids = shipment.Lines.Select(l => db.Entry(l.OrderLine).Property<long>("ProductId").CurrentValue).ToList();
        var products = await db.Products.Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id);
        return shipment.Lines.Select((line, i) => new ShipmentLineProduct(line, products[ids[i]])).ToList();
    }

    private static async Task<List<Stock>> StocksAsync(SalesCoreDbContext db, Warehouse warehouse, IReadOnlyList<ShipmentLineProduct> lines)
    {
        var ids = lines.Select(l => l.Product.Id).Distinct().ToList();
        return await db.Stocks.Include(s => s.Product).Include(s => s.Warehouse)
            .Where(s => s.Warehouse.Id == warehouse.Id && ids.Contains(s.Product.Id)).ToListAsync();
    }

    private static async Task<Warehouse> WarehouseOfAsync(SalesCoreDbContext db, Shipment shipment)
    {
        var id = db.Entry(shipment).Property<long>("WarehouseId").CurrentValue;
        return await db.Warehouses.SingleAsync(w => w.Id == id);
    }

    // 実施中(倉庫ごとに1つ)と、最後に確定した棚卸。在庫を動かす操作(出荷の確定・検収・仕入の取消)が Stocktake.EnsureCanMove に渡す
    internal static async Task<List<Stocktake>> StocktakesAsync(SalesCoreDbContext db, Warehouse warehouse) =>
        await db.Stocktakes.Include(s => s.Warehouse)
            .Where(s => s.Warehouse.Id == warehouse.Id && s.Status != StocktakeStatus.Cancelled)
            .OrderByDescending(s => s.Status == StocktakeStatus.InProgress).ThenByDescending(s => s.CountedOn)
            .Take(2).ToListAsync();

    private static async Task<SalesOrder> LoadOrderAsync(SalesCoreDbContext db, long id) =>
        await db.SalesOrders.Include(o => o.Lines).SingleOrDefaultAsync(o => o.Id == id)
            ?? throw new NotFoundException($"受注 {id} が無い。");

    // 税率は税区分と期間で決まる(業務ルール集「2. 消費税」)。期間が重ならないことは DB の排他制約が保証する
    // 期間の行ごと読む(税率の値だけを読むと、0%(非課税)と「無い」の区別が付かない)
    internal static async Task<TaxRate> TaxRateOnAsync(SalesCoreDbContext db, Product product, DateOnly date) =>
        (await db.TaxRatePeriods
            .Where(r => r.TaxCategory.Id == product.TaxCategory.Id && r.ValidFrom <= date && (r.ValidTo == null || r.ValidTo >= date))
            .SingleOrDefaultAsync())?.Rate
            ?? throw new InvalidInputException($"商品 {product.Code} の税区分に、{date:yyyy-MM-dd} 時点の税率が無い。");
}
