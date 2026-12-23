using Microsoft.EntityFrameworkCore;
using SalesCore.Domain;
using SalesCore.Infrastructure.Persistence;

namespace SalesCore.Application;

/// <summary>
/// 月次締め(業務ルール集「4. 請求」の「月次締め」と「5. 購買」の「買掛金と月次締め」)。締められるか・残高の計算は Domain(<see cref="MonthlyClosing.Close"/>)が決め、
/// ここでは前の月の締めと、その月の売上・請求書・入金・仕入・仕入先の請求書・支払を集めて渡す。「今日」(締められるのは終わった月だけ)はサーバーの時計の日本時間。
/// </summary>
public sealed class MonthlyClosingUseCases(IDbContextFactory<SalesCoreDbContext> sessions, TimeProvider clock, ICurrentUser user)
{
    public async Task<MonthlyClosingView> CloseAsync(int year, int month)
    {
        Permissions.Require(user, Operation.CloseMonth);
        await using var db = await sessions.CreateDbContextAsync();
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync() : null;
        // 締めている間は、売上・入金・請求書・仕入・支払・仕入先の請求書を書かせない(書き終わるのを待ってから読む)。月次締めどうしも1つずつ。
        // 書く側が先に月次締めの行を読んで通っても、この後に保存しようとすれば DB のトリガー(締めた月の日付を止める)が止める。
        // 表の順は、書く側が書く順(請求書 → 入金 → 売上、支払 → 仕入先の請求書 → 仕入)に合わせる。逆だと互いに待ち合い、PostgreSQL が片方を止める
        // (2026-12-23 本人の決定。MonthlyClosingConcurrencyTests)。照合し直しだけは 仕入 → 仕入先の請求書 と書くので逆が残り、止まった方が 409 になる(やり直せば通る)
        // ponytail: 表ごとロックする。締めは月に1回で短いので、書く側を少し待たせるだけ
        await db.Database.ExecuteSqlRawAsync("LOCK TABLE monthly_closings IN EXCLUSIVE MODE; LOCK TABLE invoices, receipts, sales_records, payments, supplier_invoices, purchase_records IN SHARE MODE");

        var previous = await WithBalances(db.MonthlyClosings).OrderByDescending(m => m.Month).FirstOrDefaultAsync();
        var first = new DateOnly(Math.Clamp(year, 1, 9998), Math.Clamp(month, 1, 12), 1); // 範囲外の年月は Domain が理由をつけて止める
        var last = first.AddMonths(1).AddDays(-1);
        DateOnly? firstTransaction = previous is not null ? null : await FirstTransactionAsync(db);
        // その月の売上と、月末までの未請求の売上(締め忘れの検査)。請求先は同じ DbContext で読むので、同じ請求先は同じオブジェクトになる
        var sales = await db.SalesRecords.Include(r => r.Lines).Include(r => r.BillingCustomer)
            .Where(r => r.RecordedOn <= last && (r.RecordedOn >= first || r.InvoiceId == null)).ToListAsync();
        // ponytail: 請求書を全部読む(締め忘れの検査に、その月以後の締め日の請求書も使う)。請求書は請求先ごとに月1件なので、多くなったら締め日で絞る
        var invoices = await db.Invoices.Include(i => i.BillingCustomer).ToListAsync();
        var receipts = await db.Receipts.Include(r => r.BillingCustomer).Where(r => r.ReceivedOn >= first && r.ReceivedOn <= last).ToListAsync();

        // その月の仕入と、月末までに数える未照合の仕入(照合待ちの検査。赤伝は元の仕入日で数えるので元の仕入も読む)。仕入先も同じ DbContext で読む
        var purchases = await db.PurchaseRecords.Include(r => r.Lines).Include(r => r.Supplier).Include(r => r.Reverses)
            .Where(r => (r.RecordedOn >= first && r.RecordedOn <= last)
                || (r.SupplierInvoiceId == null && (r.RecordedOn <= last || r.Reverses!.RecordedOn <= last))).ToListAsync();
        // ponytail: 照合済の仕入先の請求書を全部読む(請求書と同じ。仕入先ごとに月1件なので、多くなったら締め日で絞る)
        var supplierInvoices = await db.SupplierInvoices.Include(i => i.Supplier).Include(i => i.TaxLines)
            .Where(i => i.Status == SupplierInvoiceStatus.Matched).ToListAsync();
        var payments = await db.Payments.Include(p => p.Supplier).Where(p => p.PaidOn >= first && p.PaidOn <= last).ToListAsync();

        var closing = MonthlyClosing.Close(year, month, clock.Today(), previous, firstTransaction, sales, invoices, receipts, purchases, supplierInvoices, payments);
        db.Add(closing);
        await db.SaveChangesAsync();
        if (transaction is not null) await transaction.CommitAsync();
        return View(await WithBalances(db.MonthlyClosings.AsNoTracking()).SingleAsync(m => m.Id == closing.Id));
    }

    /// <summary>締めた月の一覧(新しい順)。期末は請求先の期末の合計、買掛金の期末は仕入先の期末の合計。</summary>
    // 合計まで1つの SQL で出す。ロックを取らずに読むので、月と残高を別の SQL で読むと、間に締められた新しい月の行が混ざって
    // 締めてある月まで 0円になった(PR #51 の AIレビュー)。(decimal)(object) は、円の列をそのまま足すための書き方(Money のままでは SQL にできない)
    public async Task<IReadOnlyList<MonthlyClosingSummary>> ListAsync()
    {
        Permissions.Require(user, Operation.ViewReceivableBalance);
        await using var db = await sessions.CreateDbContextAsync();
        return await db.MonthlyClosings.OrderByDescending(m => m.Month)
            .Select(m => new MonthlyClosingSummary(m.Month.Year, m.Month.Month, m.Balances.Sum(b => (decimal)(object)b.Closing), m.Payables.Sum(p => (decimal)(object)p.Closing)))
            .ToListAsync();
    }

    /// <summary>締めた月の請求先ごとの残高と仕入先ごとの買掛金の残高。締めていない月は出さない(2026-11-27・2026-12-18 本人の決定)。</summary>
    public async Task<MonthlyClosingView> GetAsync(int year, int month)
    {
        Permissions.Require(user, Operation.ViewReceivableBalance);
        await using var db = await sessions.CreateDbContextAsync();
        var first = year is >= 1 and <= 9999 && month is >= 1 and <= 12 ? new DateOnly(year, month, 1) : (DateOnly?)null;
        var closing = first is null ? null : await WithBalances(db.MonthlyClosings.AsNoTracking()).SingleOrDefaultAsync(m => m.Month == first);
        return closing is null ? throw new NotFoundException($"{year}年{month}月は月次締めしていない。") : View(closing);
    }

    /// <summary>請求先の残高の推移(締めた月の古い順)。支店の売上は請求先の残高に入るので、支店は請求先として探さない。</summary>
    // ponytail: 全部の月の残高を読んで、その請求先の行を選ぶ(画面の推移と同じく、件数が増えたら DB で絞る)
    public async Task<ReceivableHistoryView> GetHistoryAsync(string billingCustomerCode)
    {
        Permissions.Require(user, Operation.ViewReceivableBalance);
        await using var db = await sessions.CreateDbContextAsync();
        var customer = await db.Customers.AsNoTracking().SingleOrDefaultAsync(c => c.Code == billingCustomerCode && c.BillingCustomerId == null)
            ?? throw new NotFoundException($"請求先 {billingCustomerCode} は無い(支店の残高は請求先の残高に入る)。");
        var closings = await db.MonthlyClosings.AsNoTracking().Include(m => m.Balances).ThenInclude(b => b.BillingCustomer).OrderBy(m => m.Month).ToListAsync();
        var months = closings
            .SelectMany(m => m.Balances.Where(b => b.BillingCustomer.Code == customer.Code)
                .Select(b => new MonthlyBalanceView(m.Month.Year, m.Month.Month, b.Opening.Yen, b.Sales.Yen, b.Tax.Yen, b.Received.Yen, b.Closing.Yen)))
            .ToList();
        return new ReceivableHistoryView(customer.Code, customer.Name, months);
    }

    /// <summary>仕入先の買掛金の残高の推移(締めた月の古い順)。</summary>
    // ponytail: 全部の月の残高を読んで、その仕入先の行を選ぶ(売掛金の推移と同じ)。参照は購買の参照と同じく全員(2026-12-18 本人の決定)
    public async Task<PayableHistoryView> GetPayableHistoryAsync(string supplierCode)
    {
        Permissions.Require(user, Operation.ViewPurchasing);
        await using var db = await sessions.CreateDbContextAsync();
        var supplier = await db.Suppliers.AsNoTracking().SingleOrDefaultAsync(s => s.Code == supplierCode)
            ?? throw new NotFoundException($"仕入先 {supplierCode} は無い。");
        var closings = await db.MonthlyClosings.AsNoTracking().Include(m => m.Payables).ThenInclude(p => p.Supplier).OrderBy(m => m.Month).ToListAsync();
        var months = closings
            .SelectMany(m => m.Payables.Where(p => p.Supplier.Code == supplier.Code)
                .Select(p => new MonthlyPayableView(m.Month.Year, m.Month.Month, p.Opening.Yen, p.Purchases.Yen, p.Tax.Yen, p.Paid.Yen, p.Closing.Yen)))
            .ToList();
        return new PayableHistoryView(supplier.Code, supplier.Name, months);
    }

    /// <summary>
    /// 次に締める月(月次締めの画面の初期値)。締めた月の翌月、まだ締めていなければ取引の一番古い月。取引が無ければ null。
    /// 締める人が使う問い合わせなので、締めと同じ行(経理と管理者)で検査する。
    /// </summary>
    public async Task<NextClosingView?> NextAsync()
    {
        Permissions.Require(user, Operation.CloseMonth);
        await using var db = await sessions.CreateDbContextAsync();
        var next = (await LatestAsync(db))?.Month.AddMonths(1) ?? FirstDayOfMonth(await FirstTransactionAsync(db));
        return next is { } first ? new NextClosingView(first.Year, first.Month, first.AddMonths(1).AddDays(-1) < clock.Today()) : null;
    }

    // 請求書の締め日は見ない(請求書は売上からしか作れず、締め日はその売上の売上日以後なので、一番古い日付にならない)。
    // 仕入先の請求書も見ない(照合済の請求書の税が入る月より前に、照合した仕入の月がある。不一致の請求書は残高に入らない)
    private static async Task<DateOnly?> FirstTransactionAsync(SalesCoreDbContext db) => Min(Min(
        await db.SalesRecords.MinAsync(r => (DateOnly?)r.RecordedOn), await db.Receipts.MinAsync(r => (DateOnly?)r.ReceivedOn)), Min(
        await db.PurchaseRecords.MinAsync(r => (DateOnly?)r.RecordedOn), await db.Payments.MinAsync(p => (DateOnly?)p.PaidOn)));

    /// <summary>一番新しい月次締め(残高は読まない)。締めた月の日付を止める <see cref="MonthlyClosing.EnsureOpen"/> に渡す。</summary>
    internal static Task<MonthlyClosing?> LatestAsync(SalesCoreDbContext db) =>
        db.MonthlyClosings.AsNoTracking().OrderByDescending(m => m.Month).FirstOrDefaultAsync();

    private static DateOnly? FirstDayOfMonth(DateOnly? date) => date?.AddDays(1 - date.Value.Day);

    private static DateOnly? Min(DateOnly? a, DateOnly? b) => a is null ? b : b is null ? a : a < b ? a : b;

    // 売掛金と買掛金を1つの SQL で読むと、請求先の数×仕入先の数の行になるので分ける。
    // 分けて読んでよいのは、1つの月に絞る時か、締めのロックの中だけ(締めた月は変わらない)。月を並べて読むと、間に締められた月の行が混ざる
    private static IQueryable<MonthlyClosing> WithBalances(IQueryable<MonthlyClosing> closings) =>
        closings.Include(m => m.Balances).ThenInclude(b => b.BillingCustomer).Include(m => m.Payables).ThenInclude(p => p.Supplier).AsSplitQuery();

    private static MonthlyClosingView View(MonthlyClosing closing) =>
        new(closing.Month.Year, closing.Month.Month, closing.Balances
            .OrderBy(b => b.BillingCustomer.Code, StringComparer.Ordinal) // DB から読んだ子の行は順序が決まらない
            .Select(b => new ReceivableBalanceView(b.BillingCustomer.Code, b.BillingCustomer.Name, b.Opening.Yen, b.Sales.Yen, b.Tax.Yen, b.Received.Yen, b.Closing.Yen))
            .ToList(), closing.Payables
            .OrderBy(p => p.Supplier.Code, StringComparer.Ordinal)
            .Select(p => new PayableBalanceView(p.Supplier.Code, p.Supplier.Name, p.Opening.Yen, p.Purchases.Yen, p.Tax.Yen, p.Paid.Yen, p.Closing.Yen))
            .ToList());
}
