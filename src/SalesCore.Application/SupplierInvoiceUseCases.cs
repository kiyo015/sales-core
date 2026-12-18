using Microsoft.EntityFrameworkCore;
using SalesCore.Domain;
using SalesCore.Infrastructure.Persistence;

namespace SalesCore.Application;

/// <summary>
/// 仕入先の請求書のユースケース(2026-12-16)。登録・照合し直し・取消は経理と管理者、参照は全員(業務ルール集「8.」の「役割」)。
/// 照合の判断(締め日・差額・状態)は Domain が行い、ここでは締め日以前の未照合の仕入を集める。
/// 同じ仕入を2枚の請求書が同時に照合した時は、仕入の版数で後の方が 409。同じ締め日の同時の登録は部分一意インデックスで後の方が 409。
/// </summary>
public sealed class SupplierInvoiceUseCases(IDbContextFactory<SalesCoreDbContext> sessions, ICurrentUser user, TimeProvider clock)
{
    public async Task<SupplierInvoiceView> RegisterAsync(RegisterSupplierInvoice request)
    {
        Permissions.Require(user, Operation.MatchSupplierInvoice);
        if (string.IsNullOrWhiteSpace(request.SupplierCode)) throw new InvalidInputException("仕入先を選ぶ。");
        var closingDate = request.ClosingDate ?? throw new InvalidInputException("締め日を入れる。");
        var taxLines = (request.TaxLines ?? []).Select(TaxLine).ToList();
        await using var db = await sessions.CreateDbContextAsync();
        // 取引が残る仕入先なので、無効にした仕入先の請求書も受ける(販売の締め請求と同じ)
        var supplier = await db.Suppliers.SingleOrDefaultAsync(s => s.Code == request.SupplierCode)
            ?? throw new InvalidInputException($"仕入先コード {request.SupplierCode} の仕入先が無い。");
        // 入力の誤り(400)を、番号や締め日の重なり(409)より先に返す(PR #46 の AIレビューの Minor)。Domain が入力を確かめてから重なりを見る。
        // 照合で仕入に請求書を付けても、重なりで止めれば保存しない
        var invoice = SupplierInvoice.Register(supplier, request.SupplierInvoiceNumber ?? "", closingDate, taxLines,
            await UnmatchedAsync(db, supplier, closingDate, tracking: true), clock.Today());
        // 締めた月の締め日の請求書は受けない(2026-12-18 本人の決定。照合済なら消費税が締めた月に入るため)
        MonthlyClosing.EnsureOpen(await MonthlyClosingUseCases.LatestAsync(db), closingDate, "締め日");
        var number = invoice.SupplierInvoiceNumber;
        if (await db.SupplierInvoices.AnyAsync(i => i.Supplier.Id == supplier.Id && i.SupplierInvoiceNumber == number))
        {
            throw new BusinessRuleException($"仕入先 {supplier.Code} の請求書番号 {number} は登録済(取り消したものを含む)。");
        }
        if (await db.SupplierInvoices.AnyAsync(i => i.Supplier.Id == supplier.Id && i.ClosingDate == closingDate && i.Status != SupplierInvoiceStatus.Cancelled))
        {
            throw new BusinessRuleException($"仕入先 {supplier.Code} の {closingDate:yyyy-MM-dd} 締めの請求書は登録済。訂正なら、不一致の請求書を取り消してから登録し直す。");
        }

        db.Add(invoice);
        await db.SaveChangesAsync();
        return await ReadAsync(db, invoice.Id);
    }

    /// <summary>仕入先の請求書の一覧。新しい順(登録の順)。</summary>
    // ponytail: 全件を読む。件数が増えたら、仕入先や締め日で絞る・ページに分ける(発注の一覧と同じ)
    public async Task<IReadOnlyList<SupplierInvoiceSummary>> ListAsync()
    {
        Permissions.Require(user, Operation.ViewPurchasing);
        await using var db = await sessions.CreateDbContextAsync();
        var invoices = await db.SupplierInvoices.AsNoTracking().Include(i => i.Supplier)
            .OrderByDescending(i => i.Id).Select(i => new { Invoice = i, Number = EF.Property<string>(i, "Number") }).ToListAsync();
        return invoices.Select(i => new SupplierInvoiceSummary(i.Invoice.Id, i.Number, i.Invoice.Supplier.Code, i.Invoice.SupplierInvoiceNumber,
            i.Invoice.ClosingDate, i.Invoice.Status.ToString(), i.Invoice.TotalAmount.Yen, i.Invoice.DueDate, Unpaid(i.Invoice))).ToList();
    }

    /// <summary>登録の画面の仕入先と、締め日の初期値(今日以前で最も近い締め日)。無効にした仕入先も出す(登録と同じ)。</summary>
    public async Task<IReadOnlyList<SupplierClosingView>> ListSuppliersAsync()
    {
        Permissions.Require(user, Operation.MatchSupplierInvoice);
        await using var db = await sessions.CreateDbContextAsync();
        var today = clock.Today();
        return (await db.Suppliers.AsNoTracking().OrderBy(s => s.Code).ToListAsync())
            .Select(s => new SupplierClosingView(s.Code, s.Name, s.IsActive, s.LatestClosingDate(today))).ToList();
    }

    public async Task<SupplierInvoiceView> GetAsync(long id)
    {
        Permissions.Require(user, Operation.ViewPurchasing);
        await using var db = await sessions.CreateDbContextAsync();
        return await ReadAsync(db, id);
    }

    /// <summary>不一致の請求書を、今の締め日以前の未照合の仕入でもう一度照合する(購買が仕入を直した後)。</summary>
    public async Task<SupplierInvoiceView> RematchAsync(long id)
    {
        Permissions.Require(user, Operation.MatchSupplierInvoice);
        await using var db = await sessions.CreateDbContextAsync();
        var invoice = await LoadAsync(db, id);
        // 照合済になると消費税が締め日の月に入るので、締めた月の締め日の請求書は照合し直さない(2026-12-18 本人の決定。DB のトリガーは INSERT だけ見る)
        MonthlyClosing.EnsureOpen(await MonthlyClosingUseCases.LatestAsync(db), invoice.ClosingDate, "締め日");
        invoice.Rematch(await UnmatchedAsync(db, invoice.Supplier, invoice.ClosingDate, tracking: true));
        await db.SaveChangesAsync();
        return await ReadAsync(db, id);
    }

    /// <summary>不一致の請求書を取り消す(訂正の請求書が来たら、取り消して登録し直す)。</summary>
    public async Task<SupplierInvoiceView> CancelAsync(long id)
    {
        Permissions.Require(user, Operation.MatchSupplierInvoice);
        await using var db = await sessions.CreateDbContextAsync();
        (await LoadAsync(db, id)).Cancel();
        await db.SaveChangesAsync();
        return await ReadAsync(db, id);
    }

    // 省いた値は既定値にせず理由を返す。円未満の端数と誤った税率は 400(Money・TaxRate は ArgumentException で 500 にする)
    // 支払を充てるのは照合済だけなので、未払も照合済だけ出す(不一致の請求書に負の未払を出さない。PR #47 の Minor 4)
    private static decimal? Unpaid(SupplierInvoice invoice) => invoice.Status == SupplierInvoiceStatus.Matched ? invoice.Unpaid.Yen : null;

    private static SupplierInvoiceTaxLine TaxLine(SupplierInvoiceTaxLineInput? input)
    {
        _ = input ?? throw new InvalidInputException("税率の行が空(null)。");
        var rate = input.TaxRate ?? throw new InvalidInputException("税率を入れる。");
        var taxable = input.TaxableAmount ?? throw new InvalidInputException("税抜額を入れる。");
        var tax = input.TaxAmount ?? throw new InvalidInputException("消費税を入れる。");
        if (rate is < 0m or > 100m || rate * 100m % 1m != 0m) throw new InvalidInputException($"税率 {rate}% は 0〜100 の小数2桁までで入れる。");
        if (taxable % 1m != 0m) throw new InvalidInputException($"税抜額 {taxable} 円は、円単位で入れる。");
        if (tax % 1m != 0m) throw new InvalidInputException($"消費税 {tax} 円は、円単位で入れる。");
        return new SupplierInvoiceTaxLine(TaxRate.Of(rate), Money.Of(taxable), Money.Of(tax));
    }

    // 仕入先の、締め日以前の未照合の仕入。赤伝は元の仕入日で数える(Domain の CountedOn と同じ条件。Domain も確かめる)
    private static async Task<List<PurchaseRecord>> UnmatchedAsync(SalesCoreDbContext db, Supplier supplier, DateOnly closingDate, bool tracking)
    {
        var records = tracking ? db.PurchaseRecords : db.PurchaseRecords.AsNoTracking();
        return await records.Include(r => r.Supplier).Include(r => r.Lines).Include(r => r.Reverses)
            .Where(r => r.Supplier.Id == supplier.Id && r.SupplierInvoiceId == null
                && (r.Reverses == null ? r.RecordedOn : r.Reverses.RecordedOn) <= closingDate)
            .OrderBy(r => r.Id).ToListAsync();
    }

    private static async Task<SupplierInvoice> LoadAsync(SalesCoreDbContext db, long id) =>
        await db.SupplierInvoices.Include(i => i.Supplier).Include(i => i.TaxLines).SingleOrDefaultAsync(i => i.Id == id) ?? throw NotFound(id);

    // 変更の後の読み直しにも使うので、参照の検査はしない。不一致は、今照合したらどうなるかを出す(差額は読むたびに比べ直す)
    private static async Task<SupplierInvoiceView> ReadAsync(SalesCoreDbContext db, long id)
    {
        var invoice = await db.SupplierInvoices.AsNoTracking().Include(i => i.Supplier).Include(i => i.TaxLines)
                .Include(i => i.PurchaseRecords).ThenInclude(r => r.Lines)
                .SingleOrDefaultAsync(i => i.Id == id)
            ?? throw NotFound(id);
        var number = await db.SupplierInvoices.Where(i => i.Id == id).Select(i => EF.Property<string>(i, "Number")).SingleAsync();
        var records = invoice.Status switch
        {
            SupplierInvoiceStatus.Matched => invoice.PurchaseRecords.OrderBy(r => r.Id).ToList(),
            SupplierInvoiceStatus.Unmatched => await UnmatchedAsync(db, invoice.Supplier, invoice.ClosingDate, tracking: false),
            _ => [],
        };
        var differences = invoice.Status == SupplierInvoiceStatus.Cancelled ? [] : invoice.Compare(records);
        var reason = invoice.Status == SupplierInvoiceStatus.Cancelled ? null : SupplierInvoice.Reason(invoice.ClosingDate, differences, records.Count > 0);
        var ids = records.Select(r => r.Id).ToList();
        var purchaseNumbers = await db.PurchaseRecords.Where(r => ids.Contains(r.Id)).OrderBy(r => r.Id).Select(r => EF.Property<string>(r, "Number")).ToListAsync();
        return new SupplierInvoiceView(invoice.Id, number, invoice.Supplier.Code, invoice.SupplierInvoiceNumber, invoice.ClosingDate, invoice.Status.ToString(),
            invoice.TotalAmount.Yen, invoice.DueDate, Unpaid(invoice),
            invoice.TaxLines.OrderByDescending(l => l.TaxRate.Percent).Select(l => new SupplierInvoiceTaxLineView(l.TaxRate.Percent, l.TaxableAmount.Yen, l.TaxAmount.Yen)).ToList(),
            differences.Select(d => new SupplierInvoiceDifferenceView(d.Rate.Percent, d.InvoiceTaxable.Yen, d.PurchaseTaxable.Yen, d.InvoiceTax.Yen, d.PurchaseTax.Yen)).ToList(),
            reason, purchaseNumbers);
    }

    private static NotFoundException NotFound(long id) => new($"仕入先の請求書 {id} が無い。");
}
