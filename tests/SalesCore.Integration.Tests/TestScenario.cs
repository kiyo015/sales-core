using Microsoft.EntityFrameworkCore;
using SalesCore.Application;
using SalesCore.Domain;
using SalesCore.Infrastructure.Persistence;

namespace SalesCore.Integration.Tests;

/// <summary>
/// 結合テストでデータを組み立てる役。番号・日付・得意先などのシャドウプロパティ(エンティティに無い列)を、ここでまとめて設定する。
/// API を通さずにデータを作るときに使う(API が埋める値を、テストが代わりに決める)。番号は DB も振れるが、ここでは読みやすい連番を入れる。
/// 番号はこのシナリオの中で連番にする。テストはトランザクションごと取り消すので、別のテストと重ならない。
/// 同じテストの中で2つ目のセッション(<see cref="DatabaseTest.CreateAnotherSession"/>)を使うときは、
/// 番号が重ならないように接頭辞を変える。
/// </summary>
internal sealed class TestScenario(SalesCoreDbContext db, string numberPrefix = "")
{
    private int _sequence;

    public sealed record MasterData(
        TaxCategory Standard, TaxCategory Reduced, Product StandardProduct, Product ReducedProduct,
        Customer HeadOffice, Customer Branch, Customer OtherCustomer, Warehouse Warehouse);

    /// <summary>
    /// 標準税率(10%)と軽減税率(8%)の商品を1つずつ、本社・支店(請求先は本社)・別の得意先、倉庫1件。
    /// 単価は、明細ごとに丸めると税額がずれる 105円と、累計差分で端数が出る 33.33円。
    /// 倉庫には2つの商品を 1000 ずつ入れる(出荷の指示は在庫を引き当てる。2026-12-09)。在庫のテストは <paramref name="withStock"/> を false にする。
    /// </summary>
    public async Task<MasterData> SeedMastersAsync(bool withStock = true)
    {
        // 税区分と税率(標準10%・軽減8%、2019-10-01 から)はマイグレーションで入っている(本人の決定 2026-11-02)
        var standard = await db.TaxCategories.SingleAsync(t => t.Code == "STD");
        var reduced = await db.TaxCategories.SingleAsync(t => t.Code == "RED");
        var headOffice = new Customer("C001", "本社", 31);
        var masters = new MasterData(
            standard,
            reduced,
            new Product("P001", "ボルト", "箱", standard, 105m),
            new Product("P002", "お茶", "本", reduced, 33.33m),
            headOffice,
            new Customer("C002", "大阪支店", 31, billingCustomer: headOffice),
            new Customer("C003", "別の会社", 31),
            new Warehouse("W01", "本社倉庫"));
        db.AddRange(
            masters.StandardProduct, masters.ReducedProduct, masters.Branch, masters.OtherCustomer, masters.Warehouse);
        await db.SaveChangesAsync();
        if (withStock) await AddStockAsync(masters.Warehouse, (masters.StandardProduct, 1000m), (masters.ReducedProduct, 1000m));
        return masters;
    }

    /// <summary>
    /// 在庫の無い商品に、棚卸で最初の在庫を入れる。棚卸日は 2000-01-01(出荷日は最後の棚卸日より後に限るので、どのテストの日付もこの後になる)。
    /// </summary>
    public async Task AddStockAsync(Warehouse warehouse, params (Product Product, decimal Quantity)[] stocks)
    {
        var stocktake = Stocktake.Start(warehouse, new DateOnly(2000, 1, 1), [], inProgress: null);
        foreach (var (product, quantity) in stocks) stocktake.Count(product, quantity);
        var result = stocktake.Confirm([]);
        db.Add(stocktake);
        db.AddRange(result.Created);
        db.AddRange(result.Movements);
        await db.SaveChangesAsync();
    }

    /// <summary>受注を登録する。明細の単価と税率は商品から写す(受注時点の値)。</summary>
    public SalesOrder AddOrder(Customer customer, DateOnly orderedOn, params (Product Product, decimal Quantity, TaxRate Rate)[] lines)
    {
        var orderLines = lines.Select(l => (Line: new SalesOrderLine(l.Quantity, l.Product.StandardPrice, l.Rate), l.Product)).ToList();
        // EndRequestAsync の後は得意先が追跡から外れている。そのまま足すと、得意先まで新しい行として挿入される
        if (db.Entry(customer).State == EntityState.Detached) db.Attach(customer);
        var order = new SalesOrder(customer, orderedOn, orderLines.Select(l => l.Line), ApprovalThreshold.Default.Amount);
        db.Add(order);
        Set(order, "Number", NextNumber("SO"));
        foreach (var (line, product) in orderLines)
        {
            Set(line, "ProductId", product.Id);
        }
        return order;
    }

    public Shipment AddShipment(Shipment shipment, Warehouse warehouse)
    {
        db.Add(shipment);
        Set(shipment, "Number", NextNumber("SH"));
        Set(shipment, "WarehouseId", warehouse.Id);
        return shipment;
    }

    /// <summary>売上を登録する。請求先は計上した時点の請求先を写す(支店の売上なら本社)。</summary>
    public SalesRecord AddSalesRecord(SalesRecord record)
    {
        db.Add(record);
        Set(record, "Number", NextNumber("SR"));
        return record;
    }

    /// <summary>
    /// 本社(C001)の受注を承認・出荷して売上にし、締め日で請求書にする(締め日の10日前の売上)。今回分は 105円×数量＋税10%。
    /// 番号は DB が振る(IN-000001 の形)。入金のテストで、未回収の請求書を作るのに使う。
    /// </summary>
    public async Task<Invoice> AddInvoiceAsync(MasterData m, DateOnly closingDate, decimal quantity)
    {
        var order = AddOrder(m.HeadOffice, closingDate.AddDays(-20), (m.StandardProduct, quantity, TaxRate.Of(10m)));
        order.Approve();
        var shipment = AddShipment(order.InstructShipment([new(order.Lines[0], quantity)]), m.Warehouse);
        await db.SaveChangesAsync();
        var record = AddSalesRecord(shipment.Confirm(closingDate.AddDays(-10)));
        await db.SaveChangesAsync();
        var invoice = Invoice.Create(m.HeadOffice, closingDate.AddDays(1 - closingDate.Day), closingDate, [record], [], []);
        db.Add(invoice);
        await db.SaveChangesAsync();
        return invoice;
    }

    /// <summary>
    /// 仕入先の発注を、締め日の10日前に入荷・全数合格で検収して仕入にし、同じ額の仕入先の請求書(締め日)で照合する。
    /// 単価 80円×数量・税10%(数量は消費税が円になる数にする)。月次締めの買掛金のテストで、照合済の請求書を作るのに使う。番号は DB が振る。
    /// </summary>
    public async Task<SupplierInvoice> AddSupplierInvoiceAsync(Supplier supplier, Warehouse warehouse, Product product, DateOnly closingDate, decimal quantity)
    {
        var today = closingDate.AddDays(1);
        var record = await AddPurchaseAsync(supplier, warehouse, product, closingDate.AddDays(-10), quantity);
        var taxable = 80m * quantity;
        var invoice = SupplierInvoice.Register(supplier, NextNumber("SI"), closingDate,
            [new SupplierInvoiceTaxLine(TaxRate.Of(10m), Money.Of(taxable), Money.Of(taxable / 10m))], [record], today);
        db.Add(invoice);
        await db.SaveChangesAsync();
        return invoice;
    }

    /// <summary>仕入先の発注を、その日に入荷・全数合格で検収して仕入にする(単価 80円、税10%)。在庫は動かさない。</summary>
    public async Task<PurchaseRecord> AddPurchaseAsync(Supplier supplier, Warehouse warehouse, Product product, DateOnly purchasedOn, decimal quantity)
    {
        var today = purchasedOn.AddDays(11);
        var order = new PurchaseOrder(supplier, warehouse, purchasedOn.AddDays(-10), [new PurchaseOrderLine(product, quantity, 80m)], today);
        var receipt = order.Receive(purchasedOn, [new PurchaseLineQuantity(order.Lines[0], quantity)], today);
        var record = receipt.Inspect(purchasedOn, receipt.Lines.Select(l => new AcceptedQuantity(l, l.Quantity)),
            new Dictionary<Product, TaxRate> { [product] = TaxRate.Of(10m) }, today)!;
        db.AddRange(order, receipt, record);
        await db.SaveChangesAsync();
        return record;
    }

    /// <summary>
    /// 1つの操作(画面や API の1回の呼び出し)の終わり。保存して、メモリ上のオブジェクトを手放す。
    /// 次の操作では DB から読み直したものを使うので、保存し忘れや対応付けの漏れが結果に出る。
    /// </summary>
    public async Task EndRequestAsync()
    {
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private string NextNumber(string prefix) => $"{numberPrefix}{prefix}-{++_sequence:D4}";

    private void Set(object entity, string property, object value) => db.Entry(entity).Property(property).CurrentValue = value;
}
