using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SalesCore.Domain;

namespace SalesCore.Infrastructure.Persistence;

/// <summary>
/// 表ごとの対応付け。列名は <see cref="SalesCoreDbContext"/> が snake_case にそろえ、外部キーはすべて RESTRICT にする。
/// ドメインの判断に使わない列(番号・日付・得意先・商品・倉庫)は、段階1ではシャドウプロパティ(エンティティに無い列)で持つ。
/// ドメインが使うようになったら、エンティティのプロパティに移す(列は変わらないので、マイグレーションは要らない)。
/// </summary>
internal static class Configurations
{
    // 金額・数量の桁。業務ルール集「1. 金額と数量」
    private const int UnitPricePrecision = 15, UnitPriceScale = 2;
    private const int QuantityPrecision = 15, QuantityScale = 3;

    // 全表に共通する列(監査ログの表を除く)。値は保存のときに SalesCoreDbContext が入れる
    public const string CreatedAt = "CreatedAt", CreatedBy = "CreatedBy", UpdatedAt = "UpdatedAt", UpdatedBy = "UpdatedBy";
    public const string RowVersion = "RowVersion";
    public static readonly IReadOnlySet<string> CommonColumns = new HashSet<string> { CreatedAt, CreatedBy, UpdatedAt, UpdatedBy, RowVersion };

    // 番号を振るシーケンス(受注・出荷・売上・請求書)。番号の形は SO-000001
    private const string SalesOrderNumbers = "sales_order_number_seq", ShipmentNumbers = "shipment_number_seq", SalesRecordNumbers = "sales_record_number_seq";
    private const string InvoiceNumbers = "invoice_number_seq", QuotationNumbers = "quotation_number_seq", ReceiptNumbers = "receipt_number_seq";
    private const string PurchaseOrderNumbers = "purchase_order_number_seq", GoodsReceiptNumbers = "goods_receipt_number_seq";
    private const string PurchaseRecordNumbers = "purchase_record_number_seq", SupplierInvoiceNumbers = "supplier_invoice_number_seq", PaymentNumbers = "payment_number_seq";

    public static void Apply(ModelBuilder modelBuilder)
    {
        ApplyTables(modelBuilder);

        foreach (var entity in modelBuilder.Model.GetEntityTypes().Where(e => e.ClrType != typeof(AuditLog)).ToList())
        {
            var b = modelBuilder.Entity(entity.ClrType);
            // 既存の行には、マイグレーションを当てた時点の日時が入る(now())。新しい行には保存のときの日時を入れる
            b.Property<DateTimeOffset>(CreatedAt).HasDefaultValueSql("now()");
            b.Property<string>(CreatedBy).HasMaxLength(100); // ユーザーを作る段階2までは NULL
            b.Property<DateTimeOffset>(UpdatedAt).HasDefaultValueSql("now()");
            b.Property<string>(UpdatedBy).HasMaxLength(100);
            // 楽観ロックの版数。更新のたびに1上げ、保存のときに読んだ時点の値と比べる(違えば DbUpdateConcurrencyException)。
            // PostgreSQL の xmin は同じトランザクションの中では変わらず、トランザクションを取り消す結合テストで衝突を再現できないので使わない
            b.Property<int>(RowVersion).IsConcurrencyToken();
        }
    }

    private static void ApplyTables(ModelBuilder modelBuilder)
    {
        // 上限は6桁。lpad は桁を超えると切り詰めて番号が重なるので、その前にシーケンスの側で止める
        foreach (var sequence in new[] { SalesOrderNumbers, ShipmentNumbers, SalesRecordNumbers, InvoiceNumbers, QuotationNumbers, ReceiptNumbers, PurchaseOrderNumbers, GoodsReceiptNumbers, PurchaseRecordNumbers, SupplierInvoiceNumbers, PaymentNumbers })
        {
            modelBuilder.HasSequence<long>(sequence).HasMax(999999);
        }
        Customers(modelBuilder.Entity<Customer>());
        Products(modelBuilder.Entity<Product>());
        TaxCategories(modelBuilder.Entity<TaxCategory>());
        TaxRates(modelBuilder.Entity<TaxRatePeriod>());
        CustomerPrices(modelBuilder.Entity<CustomerPrice>());
        Warehouses(modelBuilder.Entity<Warehouse>());
        Suppliers(modelBuilder.Entity<Supplier>());
        SupplierPrices(modelBuilder.Entity<SupplierPrice>());
        Stocks(modelBuilder.Entity<Stock>());
        StockMovements(modelBuilder.Entity<StockMovement>());
        Stocktakes(modelBuilder.Entity<Stocktake>());
        StocktakeLines(modelBuilder.Entity<StocktakeLine>());
        PurchaseOrders(modelBuilder.Entity<PurchaseOrder>());
        PurchaseOrderLines(modelBuilder.Entity<PurchaseOrderLine>());
        GoodsReceipts(modelBuilder.Entity<GoodsReceipt>());
        GoodsReceiptLines(modelBuilder.Entity<GoodsReceiptLine>());
        PurchaseRecords(modelBuilder.Entity<PurchaseRecord>());
        PurchaseRecordLines(modelBuilder.Entity<PurchaseRecordLine>());
        SupplierInvoices(modelBuilder.Entity<SupplierInvoice>());
        SupplierInvoiceTaxLines(modelBuilder.Entity<SupplierInvoiceTaxLine>());
        Payments(modelBuilder.Entity<Payment>());
        PaymentAllocations(modelBuilder.Entity<PaymentAllocation>());
        Quotations(modelBuilder.Entity<Quotation>());
        QuotationLines(modelBuilder.Entity<QuotationLine>());
        SalesOrders(modelBuilder.Entity<SalesOrder>());
        SalesOrderLines(modelBuilder.Entity<SalesOrderLine>());
        Shipments(modelBuilder.Entity<Shipment>());
        ShipmentLines(modelBuilder.Entity<ShipmentLine>());
        SalesRecords(modelBuilder.Entity<SalesRecord>());
        SalesRecordLines(modelBuilder.Entity<SalesRecordLine>());
        Invoices(modelBuilder.Entity<Invoice>());
        InvoiceTaxSummaries(modelBuilder.Entity<InvoiceTaxSummary>());
        Receipts(modelBuilder.Entity<Receipt>());
        ReceiptAllocations(modelBuilder.Entity<ReceiptAllocation>());
        MonthlyClosings(modelBuilder.Entity<MonthlyClosing>());
        ReceivableBalances(modelBuilder.Entity<ReceivableBalance>());
        PayableBalances(modelBuilder.Entity<PayableBalance>());
        AuditLogs(modelBuilder.Entity<AuditLog>());
    }

    private static void Customers(EntityTypeBuilder<Customer> b)
    {
        // 回収条件(2026-11-25 本人の決定)。当月の回収は、回収日が締め日より後の時だけ(支払期限が締め日以前にならない)
        b.ToTable("customers", t => t.HasCheckConstraint("ck_customers_collection",
            "collection_months BETWEEN 0 AND 3 AND collection_day IN (5, 10, 15, 20, 25, 31) AND (collection_months > 0 OR collection_day > closing_day)"));
        // 既定値は既存の得意先(翌月末)のためだけ。EF は int の 0(当月)を「値なし」と見なして DB の既定値1で入れてしまうので、
        // 値は常に送る(ValueGeneratedNever。2026-11-25 に当月が翌月で保存されるのを MasterTests で見た)
        b.Property(c => c.CollectionMonths).HasDefaultValue(1).ValueGeneratedNever();
        b.Property(c => c.CollectionDay).HasDefaultValue(31).ValueGeneratedNever();
        b.Property(c => c.Code).HasMaxLength(20);
        b.HasIndex(c => c.Code).IsUnique();
        b.Property(c => c.Name).HasMaxLength(100);
        b.Ignore(c => c.BillingTarget);
        // 請求先が自分なら NULL(ER図の初版は「自分自身のid」だったが、作成時に自分のidがまだ無いので NULL で表す)
        b.HasOne(c => c.BillingCustomer).WithMany().HasForeignKey(c => c.BillingCustomerId);
    }

    private static void Products(EntityTypeBuilder<Product> b)
    {
        b.ToTable("products");
        b.Property(p => p.Code).HasMaxLength(20);
        b.HasIndex(p => p.Code).IsUnique();
        b.Property(p => p.Name).HasMaxLength(100);
        b.Property(p => p.Unit).HasMaxLength(10);
        b.Property(p => p.StandardPrice).HasPrecision(UnitPricePrecision, UnitPriceScale);
        b.HasOne(p => p.TaxCategory).WithMany().HasForeignKey("TaxCategoryId").IsRequired();
    }

    private static void TaxCategories(EntityTypeBuilder<TaxCategory> b)
    {
        b.ToTable("tax_categories");
        b.Property(t => t.Code).HasMaxLength(20);
        b.HasIndex(t => t.Code).IsUnique();
        b.Property(t => t.Name).HasMaxLength(50);
    }

    private static void TaxRates(EntityTypeBuilder<TaxRatePeriod> b)
    {
        // 期間の重なり(同じ日に税率が2つ)は、マイグレーション AddStageOneTables の排他制約 ex_tax_rates_no_overlap で止める。
        // EF Core に排他制約を書く API が無いので、マイグレーションに SQL で足している(2026-10-07 の SQL レビューの指摘)
        b.ToTable("tax_rates", t => t.HasCheckConstraint("ck_tax_rates_valid_period", "valid_to IS NULL OR valid_to >= valid_from"));
        b.HasOne(t => t.TaxCategory).WithMany().HasForeignKey("TaxCategoryId").IsRequired();
        b.HasIndex("TaxCategoryId", nameof(TaxRatePeriod.ValidFrom)).IsUnique(); // 同じ税区分・同じ開始日の税率は1つ
    }

    private static void CustomerPrices(EntityTypeBuilder<CustomerPrice> b)
    {
        // 有効な行の期間の重なりは、マイグレーション AddCustomerPrices の排他制約 ex_customer_prices_no_overlap で止める(税率と同じく SQL で足した)。
        // 同時に2人が同じ得意先・商品の単価を登録しても、DB が後の方を止める(Domain の確かめは、読んだ時点の単価でしか見ない)
        b.ToTable("customer_prices", t => t.HasCheckConstraint("ck_customer_prices_valid_period", "valid_to IS NULL OR valid_to >= valid_from"));
        b.HasOne(p => p.Customer).WithMany().HasForeignKey("CustomerId").IsRequired();
        b.HasOne(p => p.Product).WithMany().HasForeignKey("ProductId").IsRequired();
        b.Property(p => p.UnitPrice).HasPrecision(UnitPricePrecision, UnitPriceScale);
    }

    private static void Warehouses(EntityTypeBuilder<Warehouse> b)
    {
        b.ToTable("warehouses");
        b.Property(w => w.Code).HasMaxLength(20);
        b.HasIndex(w => w.Code).IsUnique();
        b.Property(w => w.Name).HasMaxLength(100);
    }

    private static void Suppliers(EntityTypeBuilder<Supplier> b)
    {
        // 締め日と支払条件(2026-12-07 本人の決定。得意先の締め日・回収条件と同じ形)。当月払いは、支払日が締め日より後の時だけ
        b.ToTable("suppliers", t => t.HasCheckConstraint("ck_suppliers_payment",
            "closing_day IN (5, 10, 15, 20, 25, 31) AND payment_months BETWEEN 0 AND 3 AND payment_day IN (5, 10, 15, 20, 25, 31) " +
            "AND (payment_months > 0 OR payment_day > closing_day)"));
        b.Property(s => s.Code).HasMaxLength(20);
        b.HasIndex(s => s.Code).IsUnique();
        b.Property(s => s.Name).HasMaxLength(100);
        // EF は int の 0(当月)を「値なし」と見なすので、既定値を付けずに値は常に送る(得意先の回収月と同じ。2026-11-25)
        b.Property(s => s.PaymentMonths).ValueGeneratedNever();
        b.Property(s => s.PaymentDay).ValueGeneratedNever();
    }

    private static void SupplierPrices(EntityTypeBuilder<SupplierPrice> b)
    {
        // 有効な行の期間の重なりは、マイグレーション AddSuppliers の排他制約 ex_supplier_prices_no_overlap で止める(得意先別単価と同じ)
        b.ToTable("supplier_prices", t => t.HasCheckConstraint("ck_supplier_prices_valid_period", "valid_to IS NULL OR valid_to >= valid_from"));
        b.HasOne(p => p.Supplier).WithMany().HasForeignKey("SupplierId").IsRequired();
        b.HasOne(p => p.Product).WithMany().HasForeignKey("ProductId").IsRequired();
        b.Property(p => p.UnitCost).HasPrecision(UnitPricePrecision, UnitPriceScale);
    }

    // 在庫(2026-12-08)。数の正は入出庫の履歴で、stocks はその合計の写し。実在庫は負にしない(Domain と検査制約の二重)
    // 引当済み(2026-12-09)は0以上・実在庫以下。同時の出荷の指示は版数が止め、検査制約は Domain を通らない書き込みを止める。
    // ck_stocks_allocated は実在庫 >= 0 も含む。実在庫を負にする書き込みは両方に反し、ck_stocks_allocated の名で止まる(InventoryTests で確かめた)
    private static void Stocks(EntityTypeBuilder<Stock> b)
    {
        b.ToTable("stocks", t =>
        {
            t.HasCheckConstraint("ck_stocks_on_hand", "on_hand_quantity >= 0");
            t.HasCheckConstraint("ck_stocks_allocated", "allocated_quantity >= 0 AND allocated_quantity <= on_hand_quantity");
        });
        b.HasOne(s => s.Product).WithMany().HasForeignKey("ProductId").IsRequired();
        b.HasOne(s => s.Warehouse).WithMany().HasForeignKey("WarehouseId").IsRequired();
        b.HasIndex("ProductId", "WarehouseId").IsUnique(); // 商品 × 倉庫で1行
        b.Property(s => s.OnHandQuantity).HasPrecision(QuantityPrecision, QuantityScale);
        b.Property(s => s.AllocatedQuantity).HasPrecision(QuantityPrecision, QuantityScale);
    }

    private static void StockMovements(EntityTypeBuilder<StockMovement> b)
    {
        b.ToTable("stock_movements", t => t.HasCheckConstraint("ck_stock_movements_quantity", "quantity <> 0"));
        b.HasOne(m => m.Product).WithMany().HasForeignKey("ProductId").IsRequired();
        b.HasOne(m => m.Warehouse).WithMany().HasForeignKey("WarehouseId").IsRequired();
        b.HasOne(m => m.StocktakeLine).WithMany().HasForeignKey("StocktakeLineId"); // 棚卸の調整の時だけ
        b.HasOne(m => m.ShipmentLine).WithMany().HasForeignKey("ShipmentLineId"); // 出荷の確定の時だけ
        b.HasOne(m => m.PurchaseRecordLine).WithMany().HasForeignKey("PurchaseRecordLineId"); // 仕入の入庫・赤伝の出庫の時だけ(2026-12-14)
        b.Property(m => m.Quantity).HasPrecision(QuantityPrecision, QuantityScale);
        b.Property(m => m.Reason).HasConversion<string>().HasMaxLength(30);
    }

    // 実施中の棚卸は倉庫ごとに1つ(2026-12-08 本人の決定。同時に2人が始めた時は、この部分一意インデックスが後の方を止める)
    private static void Stocktakes(EntityTypeBuilder<Stocktake> b)
    {
        b.ToTable("stocktakes");
        b.HasOne(s => s.Warehouse).WithMany().HasForeignKey("WarehouseId").IsRequired();
        b.HasIndex("WarehouseId").IsUnique().HasFilter("status = 'InProgress'");
        b.Property(s => s.Status).HasConversion<string>().HasMaxLength(20);
        b.HasMany(s => s.Lines).WithOne().HasForeignKey("StocktakeId").IsRequired();
    }

    private static void StocktakeLines(EntityTypeBuilder<StocktakeLine> b)
    {
        b.ToTable("stocktake_lines", t => t.HasCheckConstraint("ck_stocktake_lines_quantity",
            "book_quantity >= 0 AND (counted_quantity IS NULL OR counted_quantity >= 0)"));
        b.HasOne(l => l.Product).WithMany().HasForeignKey("ProductId").IsRequired();
        b.HasIndex("StocktakeId", "ProductId").IsUnique(); // 1回の棚卸に同じ商品は1行(Domain でも止めている)
        b.Property(l => l.BookQuantity).HasPrecision(QuantityPrecision, QuantityScale);
        b.Property(l => l.CountedQuantity).HasPrecision(QuantityPrecision, QuantityScale);
    }

    private static void Quotations(EntityTypeBuilder<Quotation> b)
    {
        b.ToTable("quotations", t => t.HasCheckConstraint("ck_quotations_valid_period", "valid_until >= quoted_on"));
        Number(b, "QT", QuotationNumbers);
        b.HasOne(q => q.Customer).WithMany().HasForeignKey("CustomerId").IsRequired();
        b.Property(q => q.Status).HasConversion<string>().HasMaxLength(20);
        b.HasMany(q => q.Lines).WithOne().HasForeignKey("QuotationId").IsRequired();
    }

    private static void QuotationLines(EntityTypeBuilder<QuotationLine> b)
    {
        b.ToTable("quotation_lines");
        b.Property(l => l.Quantity).HasPrecision(QuantityPrecision, QuantityScale);
        b.Property(l => l.UnitPrice).HasPrecision(UnitPricePrecision, UnitPriceScale);
        b.HasOne(l => l.Product).WithMany().HasForeignKey("ProductId").IsRequired();
    }

    // 発注(2026-12-11)。承認は無く、入荷する倉庫は発注に1つ(本人の決定)。番号は PO-000001
    private static void PurchaseOrders(EntityTypeBuilder<PurchaseOrder> b)
    {
        b.ToTable("purchase_orders");
        Number(b, "PO", PurchaseOrderNumbers);
        b.HasOne(o => o.Supplier).WithMany().HasForeignKey("SupplierId").IsRequired();
        b.HasOne(o => o.Warehouse).WithMany().HasForeignKey("WarehouseId").IsRequired();
        b.Property(o => o.Status).HasConversion<string>().HasMaxLength(20);
        b.HasMany(o => o.Lines).WithOne().HasForeignKey("PurchaseOrderId").IsRequired();
    }

    // 入荷の累計は発注の数量まで(Domain と検査制約の二重。検査制約は Domain を通らない書き込みを止める)
    private static void PurchaseOrderLines(EntityTypeBuilder<PurchaseOrderLine> b)
    {
        b.ToTable("purchase_order_lines", t =>
        {
            // 0 ≤ 仕入の累計 ≤ 入荷の累計 ≤ 発注数量(合格は入荷した分だけ。不合格と取消は入荷の累計からも戻す)。
            // 1つの誤りが1つの制約にだけ当たるように分ける
            t.HasCheckConstraint("ck_purchase_order_lines_received", "received_quantity >= purchased_quantity AND received_quantity <= quantity");
            t.HasCheckConstraint("ck_purchase_order_lines_purchased", "purchased_quantity >= 0");
        });
        b.HasOne(l => l.Product).WithMany().HasForeignKey("ProductId").IsRequired();
        b.Property(l => l.Quantity).HasPrecision(QuantityPrecision, QuantityScale);
        b.Property(l => l.UnitCost).HasPrecision(UnitPricePrecision, UnitPriceScale);
        b.Property(l => l.ReceivedQuantity).HasPrecision(QuantityPrecision, QuantityScale);
        b.Property(l => l.PurchasedQuantity).HasPrecision(QuantityPrecision, QuantityScale);
    }

    // 入荷(2026-12-14)。番号は GR-000001。在庫と仕入は検収で動く(仕入日は検収日。本人の決定)
    private static void GoodsReceipts(EntityTypeBuilder<GoodsReceipt> b)
    {
        b.ToTable("goods_receipts");
        Number(b, "GR", GoodsReceiptNumbers);
        b.HasOne(r => r.PurchaseOrder).WithMany().HasForeignKey("PurchaseOrderId").IsRequired();
        b.Property(r => r.Status).HasConversion<string>().HasMaxLength(20);
        b.HasMany(r => r.Lines).WithOne().HasForeignKey("GoodsReceiptId").IsRequired();
    }

    // 合格の数は0以上・入荷数以下(Domain と検査制約の二重。検査制約は Domain を通らない書き込みを止める)
    private static void GoodsReceiptLines(EntityTypeBuilder<GoodsReceiptLine> b)
    {
        b.ToTable("goods_receipt_lines", t => t.HasCheckConstraint("ck_goods_receipt_lines_quantity",
            "quantity > 0 AND (accepted_quantity IS NULL OR accepted_quantity BETWEEN 0 AND quantity)"));
        b.HasOne(l => l.OrderLine).WithMany().HasForeignKey("PurchaseOrderLineId").IsRequired();
        b.Property(l => l.Quantity).HasPrecision(QuantityPrecision, QuantityScale);
        b.Property(l => l.AcceptedQuantity).HasPrecision(QuantityPrecision, QuantityScale);
    }

    // 仕入(2026-12-14)。番号は PU-000001。取消は赤黒で、赤伝は元の仕入を1つだけ指す(一意インデックス。入金の取消と同じ)
    private static void PurchaseRecords(EntityTypeBuilder<PurchaseRecord> b)
    {
        b.ToTable("purchase_records");
        Number(b, "PU", PurchaseRecordNumbers);
        b.HasOne(r => r.GoodsReceipt).WithMany().HasForeignKey("GoodsReceiptId").IsRequired();
        b.HasOne(r => r.Supplier).WithMany().HasForeignKey("SupplierId").IsRequired();
        b.HasOne(r => r.Reverses).WithOne().HasForeignKey<PurchaseRecord>(r => r.ReversesId);
        b.HasMany(r => r.Lines).WithOne().HasForeignKey("PurchaseRecordId").IsRequired();
        // 1つの入荷に元の仕入(赤伝でないもの)は1つ。検収は1度だけ(2026-12-16、PR #45 の AIレビューの Minor 1)
        b.HasIndex("GoodsReceiptId").IsUnique().HasFilter("reverses_id IS NULL");
    }

    // 仕入先の請求書(2026-12-16 本人の決定)。番号は SI-000001。仕入先の請求書番号は仕入先ごとに一意(取り消したものも含む)、
    // 同じ仕入先・同じ締め日は取り消したものを除き1枚。照合済の時だけ、照合した仕入の supplier_invoice_id が付く(販売の請求書と同じ形)
    // 支払った額は照合済だけで、請求額と同じ符号・請求額以下(負の請求書は負。2026-12-17 本人の決定)。支払期限は登録の時に決める
    private static void SupplierInvoices(EntityTypeBuilder<SupplierInvoice> b)
    {
        b.ToTable("supplier_invoices", t => t.HasCheckConstraint("ck_supplier_invoices_paid",
            "(status = 'Matched' OR paid_amount = 0) AND " +
            "((total_amount >= 0 AND paid_amount BETWEEN 0 AND total_amount) OR (total_amount < 0 AND paid_amount BETWEEN total_amount AND 0))"));
        Number(b, "SI", SupplierInvoiceNumbers);
        b.HasOne(i => i.Supplier).WithMany().HasForeignKey("SupplierId").IsRequired();
        b.Property(i => i.SupplierInvoiceNumber).HasMaxLength(50);
        b.Property(i => i.Status).HasConversion<string>().HasMaxLength(20);
        b.HasIndex("SupplierId", nameof(SupplierInvoice.SupplierInvoiceNumber)).IsUnique();
        b.HasIndex("SupplierId", nameof(SupplierInvoice.ClosingDate)).IsUnique().HasFilter("status <> 'Cancelled'");
        b.HasMany(i => i.TaxLines).WithOne().HasForeignKey("SupplierInvoiceId").IsRequired();
        b.HasMany(i => i.PurchaseRecords).WithOne(r => r.SupplierInvoice).HasForeignKey(r => r.SupplierInvoiceId);
    }

    // 支払(2026-12-17 本人の決定)。番号は PY-000001。支払額はいつも割当の合計(前払は持たない)ので、入金と違って割当の合計の列は持たない。
    // 打ち消しの支払は負で、元の支払を1つだけ指す(一意インデックス。同時に2人が取り消しても、元の支払の版数とここで止まる)
    private static void Payments(EntityTypeBuilder<Payment> b)
    {
        b.ToTable("payments", t => t.HasCheckConstraint("ck_payments_amount", "amount <> 0"));
        Number(b, "PY", PaymentNumbers);
        b.HasOne(p => p.Supplier).WithMany().HasForeignKey("SupplierId").IsRequired();
        b.HasOne(p => p.Reverses).WithOne().HasForeignKey<Payment>(p => p.ReversesId);
        b.HasMany(p => p.Allocations).WithOne().HasForeignKey("PaymentId").IsRequired();
    }

    private static void PaymentAllocations(EntityTypeBuilder<PaymentAllocation> b)
    {
        b.ToTable("payment_allocations");
        b.HasOne(a => a.SupplierInvoice).WithMany().HasForeignKey("SupplierInvoiceId").IsRequired();
    }

    private static void SupplierInvoiceTaxLines(EntityTypeBuilder<SupplierInvoiceTaxLine> b)
    {
        b.ToTable("supplier_invoice_tax_lines");
        b.HasIndex("SupplierInvoiceId", nameof(SupplierInvoiceTaxLine.TaxRate)).IsUnique(); // 同じ税率は1行
    }

    private static void PurchaseRecordLines(EntityTypeBuilder<PurchaseRecordLine> b)
    {
        // 数は0でなく、金額は0か数と同じ符号(黒伝は正、赤伝は負。単価0なら金額0。2026-12-15、PR #44 の AIレビューの Minor 3)
        b.ToTable("purchase_record_lines", t => t.HasCheckConstraint("ck_purchase_record_lines_sign", "quantity <> 0 AND quantity * amount >= 0"));
        b.HasOne(l => l.GoodsReceiptLine).WithMany().HasForeignKey("GoodsReceiptLineId").IsRequired();
        b.HasOne(l => l.Product).WithMany().HasForeignKey("ProductId").IsRequired();
        b.Property(l => l.Quantity).HasPrecision(QuantityPrecision, QuantityScale);
        b.Property(l => l.UnitCost).HasPrecision(UnitPricePrecision, UnitPriceScale);
    }

    private static void SalesOrders(EntityTypeBuilder<SalesOrder> b)
    {
        b.ToTable("sales_orders");
        Number(b, "SO", SalesOrderNumbers);
        b.HasOne(o => o.Customer).WithMany().HasForeignKey("CustomerId").IsRequired();
        b.Property(o => o.Status).HasConversion<string>().HasMaxLength(20);
        b.HasMany(o => o.Lines).WithOne().HasForeignKey("SalesOrderId").IsRequired();
        // 見積から作った受注の元の見積。同じ見積から受注は1つだけ(見積から作っていない受注は NULL で、一意の判定から外れる)
        b.HasOne<Quotation>().WithMany().HasForeignKey("QuotationId").IsRequired(false);
        b.HasIndex("QuotationId").IsUnique();
    }

    private static void SalesOrderLines(EntityTypeBuilder<SalesOrderLine> b)
    {
        b.ToTable("sales_order_lines");
        b.Property(l => l.Quantity).HasPrecision(QuantityPrecision, QuantityScale);
        b.Property(l => l.UnitPrice).HasPrecision(UnitPricePrecision, UnitPriceScale);
        b.Property(l => l.ShippedQuantity).HasPrecision(QuantityPrecision, QuantityScale);
        b.Property(l => l.ReturnedQuantity).HasPrecision(QuantityPrecision, QuantityScale);
        b.HasOne<Product>().WithMany().HasForeignKey("ProductId").IsRequired();
    }

    private static void Shipments(EntityTypeBuilder<Shipment> b)
    {
        b.ToTable("shipments");
        Number(b, "SH", ShipmentNumbers);
        b.Property(s => s.Status).HasConversion<string>().HasMaxLength(20);
        b.HasOne<SalesOrder>("_order").WithMany().HasForeignKey("SalesOrderId").IsRequired();
        b.HasOne<Warehouse>().WithMany().HasForeignKey("WarehouseId").IsRequired();
        b.HasMany(s => s.Lines).WithOne().HasForeignKey("ShipmentId").IsRequired();
    }

    private static void ShipmentLines(EntityTypeBuilder<ShipmentLine> b)
    {
        b.ToTable("shipment_lines");
        b.Property(l => l.Quantity).HasPrecision(QuantityPrecision, QuantityScale);
        b.HasOne(l => l.OrderLine).WithMany().HasForeignKey("SalesOrderLineId").IsRequired();
        b.HasIndex("ShipmentId", "SalesOrderLineId").IsUnique(); // 1回の出荷に同じ受注明細は1行(ドメインでも止めている)
    }

    private static void SalesRecords(EntityTypeBuilder<SalesRecord> b)
    {
        b.ToTable("sales_records");
        Number(b, "SR", SalesRecordNumbers);
        // 返品の売上は出荷を持たないので NULL を許す
        b.HasOne(r => r.Shipment).WithMany().HasForeignKey("ShipmentId");
        b.HasOne(r => r.Customer).WithMany().HasForeignKey("CustomerId").IsRequired();
        b.HasOne(r => r.BillingCustomer).WithMany().HasForeignKey("BillingCustomerId").IsRequired(); // 計上した時点の請求先を写す
        b.HasMany(r => r.Lines).WithOne().HasForeignKey("SalesRecordId").IsRequired();
    }

    private static void SalesRecordLines(EntityTypeBuilder<SalesRecordLine> b)
    {
        b.ToTable("sales_record_lines");
        b.Property(l => l.Quantity).HasPrecision(QuantityPrecision, QuantityScale);
        b.Property(l => l.UnitPrice).HasPrecision(UnitPricePrecision, UnitPriceScale);
        b.HasOne(l => l.OrderLine).WithMany().HasForeignKey("SalesOrderLineId").IsRequired();
    }

    private static void Invoices(EntityTypeBuilder<Invoice> b)
    {
        // 消し込んだ額は0以上、今回分(今回売上＋消費税)以下(業務ルール集「入金と消込」。2026-11-20)
        b.ToTable("invoices", t => t.HasCheckConstraint("ck_invoices_allocated", "allocated_amount BETWEEN 0 AND sales_amount + tax_amount"));
        Number(b, "IN", InvoiceNumbers);
        b.HasOne(i => i.BillingCustomer).WithMany().HasForeignKey("BillingCustomerId").IsRequired();
        b.HasIndex("BillingCustomerId", nameof(Invoice.ClosingDate)).IsUnique(); // 同じ請求先・同じ締め日に1枚
        // 支払期限(due_date)は 2026-11-25 から締めた時に決める。それより前に締めた請求書は NULL
        b.Property(i => i.Status).HasConversion<string>().HasMaxLength(20);
        b.Ignore(i => i.Tax); // invoice_tax_summaries から組み立てる
        // 締めで請求書に入るまで、売上の invoice_id は NULL
        b.HasMany(i => i.SalesRecords).WithOne(r => r.Invoice).HasForeignKey(r => r.InvoiceId);
        b.HasMany<InvoiceTaxSummary>("_taxSummaries").WithOne().HasForeignKey("InvoiceId").IsRequired();
    }

    private static void InvoiceTaxSummaries(EntityTypeBuilder<InvoiceTaxSummary> b)
    {
        b.ToTable("invoice_tax_summaries");
    }

    private static void Receipts(EntityTypeBuilder<Receipt> b)
    {
        // 割当の合計は入金額を超えず、符号も同じ(打ち消しの入金は負)。入金額が0の行もここで止まる
        b.ToTable("receipts", t => t.HasCheckConstraint("ck_receipts_allocated",
            "(amount > 0 AND allocated_amount BETWEEN 0 AND amount) OR (amount < 0 AND allocated_amount BETWEEN amount AND 0)"));
        Number(b, "RC", ReceiptNumbers);
        b.HasOne(r => r.BillingCustomer).WithMany().HasForeignKey("BillingCustomerId").IsRequired();
        // 打ち消しの入金は元の入金を1つだけ指す(一意インデックス。同時に2人が取り消しても、元の入金の版数とここで止まる)
        b.HasOne(r => r.Reverses).WithOne().HasForeignKey<Receipt>(r => r.ReversesId);
        b.HasMany(r => r.Allocations).WithOne().HasForeignKey("ReceiptId").IsRequired();
    }

    private static void ReceiptAllocations(EntityTypeBuilder<ReceiptAllocation> b)
    {
        b.ToTable("receipt_allocations");
        b.HasOne(a => a.Invoice).WithMany().HasForeignKey("InvoiceId").IsRequired();
    }

    // 月次締めは月(1日)ごとに1行(2026-11-12 本人の決定)。締めた月の日付の売上・入金・請求書は、マイグレーションのトリガー
    // reject_closed_month が止める(AddMonthlyClosings。確かめた後に月次締めが先に済んだ時の最後の柵)
    private static void MonthlyClosings(EntityTypeBuilder<MonthlyClosing> b)
    {
        b.ToTable("monthly_closings", t => t.HasCheckConstraint("ck_monthly_closings_first_day", "extract(day FROM month) = 1"));
        b.HasIndex(m => m.Month).IsUnique();
        b.Ignore(m => m.LastDay);
        b.HasMany(m => m.Balances).WithOne().HasForeignKey("MonthlyClosingId").IsRequired();
        b.HasMany(m => m.Payables).WithOne().HasForeignKey("MonthlyClosingId").IsRequired();
    }

    private static void ReceivableBalances(EntityTypeBuilder<ReceivableBalance> b)
    {
        b.ToTable("receivable_balances", t => t.HasCheckConstraint("ck_receivable_balances_closing", "closing = opening + sales + tax - received"));
        b.HasOne(r => r.BillingCustomer).WithMany().HasForeignKey("BillingCustomerId").IsRequired();
        b.HasIndex("MonthlyClosingId", "BillingCustomerId").IsUnique(); // 1回の月次締めに同じ請求先は1行
    }

    // 買掛金の残高(2026-12-18)。売掛金の残高と同じ形
    private static void PayableBalances(EntityTypeBuilder<PayableBalance> b)
    {
        b.ToTable("payable_balances", t => t.HasCheckConstraint("ck_payable_balances_closing", "closing = opening + purchases + tax - paid"));
        b.HasOne(p => p.Supplier).WithMany().HasForeignKey("SupplierId").IsRequired();
        b.HasIndex("MonthlyClosingId", "SupplierId").IsUnique(); // 1回の月次締めに同じ仕入先は1行
    }

    // 番号は必須で重複しない。値を入れずに保存すると DB がシーケンスで振る(欠番あり。2026-10-15 決定)。
    // 必須にするのは、文字列のシャドウプロパティは既定で NULL を許し、一意インデックスは NULL を何件でも通すため
    // (2026-10-07 の SQL レビューで、番号の無い受注を作れる状態を見つけた)
    private static void Number(EntityTypeBuilder b, string prefix, string sequence)
    {
        b.Property<string>("Number").HasMaxLength(20).IsRequired()
            .HasDefaultValueSql($"'{prefix}-' || lpad(nextval('{sequence}')::text, 6, '0')");
        b.HasIndex("Number").IsUnique();
    }

    private static void AuditLogs(EntityTypeBuilder<AuditLog> b)
    {
        b.ToTable("audit_logs");
        b.Property(a => a.UserId).HasMaxLength(100);
        b.Property(a => a.EntityType).HasMaxLength(100);
        b.Property(a => a.Action).HasMaxLength(20);
        b.Property(a => a.BeforeValues).HasColumnType("jsonb");
        b.Property(a => a.AfterValues).HasColumnType("jsonb");
        b.HasIndex(a => new { a.EntityType, a.EntityId });
    }
}
