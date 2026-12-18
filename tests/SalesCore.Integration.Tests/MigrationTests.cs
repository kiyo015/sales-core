using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SalesCore.Domain;
using SalesCore.Infrastructure.Persistence.Identity;
using SalesCore.Infrastructure.Persistence.Migrations;

namespace SalesCore.Integration.Tests;

/// <summary>
/// CI のテスト用DBはまっさらで、マイグレーションを最初から順に当てる。手元のテスト用DBは適用済みなので、
/// 「最初から当てると失敗する」誤り(順序の誤り、手で足した SQL の誤り、拡張の不足など)は手元では見えない。
/// ここでは、まっさらなスキーマを作って全マイグレーションを最初から当て、最後にトランザクションごと取り消す。
/// </summary>
public class MigrationTests(DatabaseFixture fixture) : DatabaseTest(fixture)
{
    private const string Schema = "migration_probe";

    [Fact]
    public async Task 全マイグレーションをまっさらなスキーマに最初から適用できる()
    {
        var script = Db.GetService<IMigrator>().GenerateScript(options: MigrationsSqlGenerationOptions.NoTransactions);

        // 表を作る先をこのスキーマにする。拡張(btree_gist)の型や演算子は public から見つける
        await Db.Database.ExecuteSqlRawAsync($"CREATE SCHEMA {Schema}; SET LOCAL search_path TO {Schema}, public;");
        await Db.Database.ExecuteSqlRawAsync(script);

        var applied = await Db.Database
            .SqlQueryRaw<string>($"SELECT \"MigrationId\" AS \"Value\" FROM {Schema}.\"__EFMigrationsHistory\" ORDER BY 1")
            .ToListAsync();
        Assert.Equal(Db.Database.GetMigrations(), applied);

        var tables = await Db.Database
            .SqlQueryRaw<string>($"SELECT table_name AS \"Value\" FROM information_schema.tables WHERE table_schema = '{Schema}' ORDER BY 1")
            .ToListAsync();
        Assert.Equal(
            new[]
            {
                "__EFMigrationsHistory", "audit_logs", "customer_prices", "customers", "goods_receipt_lines", "goods_receipts", "invoice_tax_summaries", "invoices", "monthly_closings", "payable_balances", "payment_allocations", "payments", "products",
                "purchase_order_lines", "purchase_orders", "purchase_record_lines", "purchase_records", "quotation_lines", "quotations", "receipt_allocations", "receipts", "receivable_balances",
                "sales_order_lines", "sales_orders",
                "sales_record_lines", "sales_records", "shipment_lines", "shipments", "stock_movements", "stocks", "stocktake_lines", "stocktakes", "supplier_invoice_tax_lines", "supplier_invoices", "supplier_prices", "suppliers", "tax_categories", "tax_rates", "warehouses",
            },
            tables);
    }

    // 障害のときに戻せるように、最後のマイグレーションの Down が通ることを確かめる(2026-10-15 の AIレビューで、
    // 既定値が使っているシーケンスを先に消そうとして失敗する Down を見つけた)。最初まで戻すと、ほかのスキーマの表が
    // 使っている拡張(btree_gist)まで消そうとするので、1つ前までにする
    [Fact]
    public async Task 最後のマイグレーションは1つ前に巻き戻せる()
    {
        var migrator = Db.GetService<IMigrator>();
        var migrations = Db.Database.GetMigrations().ToList();
        await Db.Database.ExecuteSqlRawAsync($"CREATE SCHEMA {Schema}; SET LOCAL search_path TO {Schema}, public;");
        await Db.Database.ExecuteSqlRawAsync(migrator.GenerateScript(options: MigrationsSqlGenerationOptions.NoTransactions));

        await Db.Database.ExecuteSqlRawAsync(migrator.GenerateScript(
            fromMigration: migrations[^1], toMigration: migrations[^2], options: MigrationsSqlGenerationOptions.NoTransactions));

        var applied = await Db.Database
            .SqlQueryRaw<string>($"SELECT \"MigrationId\" AS \"Value\" FROM {Schema}.\"__EFMigrationsHistory\" ORDER BY 1")
            .ToListAsync();
        Assert.Equal(migrations[..^1], applied);
    }

    // 利用者と役割(Identity)は別の DbContext で、マイグレーションの履歴の表も別(__identity_migrations_history)
    [Fact]
    public async Task Identityのマイグレーションも_まっさらなスキーマに最初から適用でき_巻き戻せる()
    {
        await using var identity = new SalesCoreIdentityDbContext(new DbContextOptionsBuilder<SalesCoreIdentityDbContext>()
            .UseNpgsql(Db.Database.GetDbConnection(), npgsql => npgsql.MigrationsHistoryTable(SalesCoreIdentityDbContext.MigrationsHistoryTable))
            .Options);
        JoinTransaction(identity);
        var migrator = identity.GetService<IMigrator>();
        var migrations = identity.Database.GetMigrations().ToList();
        await Db.Database.ExecuteSqlRawAsync($"CREATE SCHEMA {Schema}; SET LOCAL search_path TO {Schema}, public;");

        await Db.Database.ExecuteSqlRawAsync(migrator.GenerateScript(options: MigrationsSqlGenerationOptions.NoTransactions));

        var tables = await Db.Database
            .SqlQueryRaw<string>($"SELECT table_name AS \"Value\" FROM information_schema.tables WHERE table_schema = '{Schema}' ORDER BY 1")
            .ToListAsync();
        Assert.Equal(
            new[]
            {
                "AspNetRoleClaims", "AspNetRoles", "AspNetUserClaims", "AspNetUserLogins", "AspNetUserRoles", "AspNetUserTokens", "AspNetUsers",
                "__identity_migrations_history",
            },
            tables);

        // 最初のマイグレーションしか無い間は、何も無い状態(0)まで戻す
        await Db.Database.ExecuteSqlRawAsync(migrator.GenerateScript(
            fromMigration: migrations[^1], toMigration: migrations.Count > 1 ? migrations[^2] : Migration.InitialDatabase,
            options: MigrationsSqlGenerationOptions.NoTransactions));
        var applied = await Db.Database
            .SqlQueryRaw<string>($"SELECT \"MigrationId\" AS \"Value\" FROM {Schema}.__identity_migrations_history ORDER BY 1")
            .ToListAsync();
        Assert.Equal(migrations[..^1], applied);
    }

    // AddPayments で既存の仕入先の請求書に入れた支払期限は、Domain の Supplier.DueDateFor と同じ日になる(PR #47 の AIレビューの Minor 2)。
    // 境目: 2月の末日、31日払い(月末)、10日払い、3か月後で年をまたぐ、当月払い。セッションのタイムゾーンによらない
    [Theory]
    [InlineData("UTC")]
    [InlineData("Pacific/Kiritimati")] // UTC+14。日付が時刻つきに変わると前日・翌日にずれる誤りが見える
    public async Task 既存の請求書の支払期限を入れるSQLは_Domainと同じ日を入れる(string timeZone)
    {
        var today = new DateOnly(2031, 1, 1);
        var suppliers = new[]
        {
            new Supplier("S031", "月末締め翌月末払い", 31),
            new Supplier("S020", "20日締め翌月10日払い", 20, 1, 10),
            new Supplier("S315", "15日締め3か月後末払い", 15, 3, 31),
            new Supplier("S015", "15日締め当月末払い", 15, 0, 31),
        };
        var invoices = suppliers.SelectMany(s => new[] { 1, 2, 11, 12 }.Select(month => SupplierInvoice.Register(
            s, $"{s.Code}-{month}", s.ClosingDateIn(2030, month), [new(TaxRate.Of(10m), Money.Of(100m), Money.Of(10m))], [], today))).ToList();
        Db.AddRange(suppliers);
        Db.AddRange(invoices);
        await Db.SaveChangesAsync();
        await Db.Database.ExecuteSqlRawAsync("UPDATE supplier_invoices SET due_date = '2000-01-01'");

        await Db.Database.ExecuteSqlAsync($"SELECT set_config('TimeZone', {timeZone}, true)");
        // 適用済みのマイグレーションは書き換えない(migration スキル)ので、private の定数をそのまま読む
        var fillDueDates = (string)typeof(AddPayments).GetField("FillDueDates", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetRawConstantValue()!;
        await Db.Database.ExecuteSqlRawAsync(fillDueDates);

        Db.ChangeTracker.Clear();
        var filled = await Db.SupplierInvoices.AsNoTracking().Include(i => i.Supplier).ToListAsync();
        Assert.Equal(16, filled.Count);
        Assert.All(filled, i => Assert.Equal(i.Supplier.DueDateFor(i.ClosingDate), i.DueDate));
        Assert.Contains(filled, i => i.DueDate == new DateOnly(2030, 3, 31)); // 2/28 締め翌月末
        Assert.Contains(filled, i => i.DueDate == new DateOnly(2031, 3, 31)); // 12/15 締め3か月後末
    }
}
