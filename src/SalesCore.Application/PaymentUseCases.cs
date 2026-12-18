using Microsoft.EntityFrameworkCore;
using SalesCore.Domain;
using SalesCore.Infrastructure.Persistence;

namespace SalesCore.Application;

/// <summary>
/// 支払(2026-12-17 本人の決定)。どの請求書にいくら充てるか・取消の打ち消しは Domain(<see cref="Payment"/>)が決め、
/// ここでは仕入先と、その仕入先の照合済の請求書を集めて渡す。登録・取消は経理と管理者、参照は全員。
/// 同じ請求書に同時に払った時は請求書の版数、同じ支払を同時に取り消した時は打ち消しの一意インデックスか版数で、後の方が 409。
/// 仕入の月次締めは Day74 で決めるので、まだ見ない。
/// </summary>
public sealed class PaymentUseCases(IDbContextFactory<SalesCoreDbContext> sessions, ICurrentUser user, TimeProvider clock)
{
    public async Task<PaymentView> RegisterAsync(RegisterPayment request)
    {
        Permissions.Require(user, Operation.Pay);
        if (string.IsNullOrWhiteSpace(request.SupplierCode)) throw new InvalidInputException("仕入先を選ぶ。");
        var paidOn = request.PaidOn ?? throw new InvalidInputException("支払日を入れる。");
        var amount = request.Amount ?? throw new InvalidInputException("支払額を入れる。");
        if (amount % 1m != 0m) throw new InvalidInputException($"支払額 {amount} 円は、円単位で入れる。"); // Money は端数を丸めずに例外(500)にする
        await using var db = await sessions.CreateDbContextAsync();
        // 無効にした仕入先にも、残った買掛金を払う(仕入先の請求書の登録と同じ)
        var supplier = await db.Suppliers.SingleOrDefaultAsync(s => s.Code == request.SupplierCode)
            ?? throw new InvalidInputException($"仕入先コード {request.SupplierCode} の仕入先が無い。");
        // ponytail: 照合済の請求書を全部読み、未払かどうかは Domain が見る(入金と同じ。請求書は仕入先ごとに月1枚)
        var invoices = await db.SupplierInvoices.Include(i => i.Supplier)
            .Where(i => i.Supplier.Id == supplier.Id && i.Status == SupplierInvoiceStatus.Matched).ToListAsync();

        var payment = Payment.Register(supplier, paidOn, Money.Of(amount), invoices, clock.Today());
        // 締めた月の日付の支払は止める(2026-12-18 本人の決定。支払日の下限はこれだけ。PR #47 の Minor 7)
        MonthlyClosing.EnsureOpen(await MonthlyClosingUseCases.LatestAsync(db), paidOn, "支払日");
        db.Add(payment);
        await db.SaveChangesAsync();
        return await ReadAsync(db, payment.Id);
    }

    /// <summary>支払を取り消す(赤黒)。取り消した日(日本時間の今日)の日付で、打ち消しの支払を立てて返す。</summary>
    public async Task<PaymentView> CancelAsync(long id)
    {
        Permissions.Require(user, Operation.Pay);
        await using var db = await sessions.CreateDbContextAsync();
        var payment = await db.Payments.Include(p => p.Supplier).Include(p => p.Allocations).ThenInclude(a => a.SupplierInvoice)
            .SingleOrDefaultAsync(p => p.Id == id)
            ?? throw NotFound(id);

        var reversal = payment.Cancel(clock.Today());
        db.Add(reversal);
        await db.SaveChangesAsync();
        return await ReadAsync(db, reversal.Id);
    }

    /// <summary>支払の一覧。新しい順(登録の順)。取り消した支払と打ち消しの支払を両方並べる(入金と同じ)。</summary>
    // ponytail: 全件を読む(入金の一覧と同じ)。件数が増えたら、期間や仕入先で絞る・ページに分ける
    public async Task<IReadOnlyList<PaymentSummary>> ListAsync()
    {
        Permissions.Require(user, Operation.ViewPurchasing);
        await using var db = await sessions.CreateDbContextAsync();
        var rows = await db.Payments.AsNoTracking().OrderByDescending(p => p.Id)
            .Select(p => new
            {
                Payment = p,
                Number = EF.Property<string>(p, "Number"),
                p.Supplier.Code,
                ReversesNumber = p.Reverses == null ? null : EF.Property<string>(p.Reverses, "Number"),
            })
            .ToListAsync();
        return rows.Select(r => new PaymentSummary(r.Payment.Id, r.Number, r.Code, r.Payment.PaidOn, r.Payment.Amount.Yen, r.Payment.IsCancelled, r.ReversesNumber))
            .ToList();
    }

    public async Task<PaymentView> GetAsync(long id)
    {
        Permissions.Require(user, Operation.ViewPurchasing);
        await using var db = await sessions.CreateDbContextAsync();
        return await ReadAsync(db, id);
    }

    /// <summary>登録の画面の仕入先。無効にした仕入先も出す(登録と同じ)。</summary>
    public async Task<IReadOnlyList<PaymentSupplierView>> ListSuppliersAsync()
    {
        Permissions.Require(user, Operation.Pay);
        await using var db = await sessions.CreateDbContextAsync();
        return await db.Suppliers.AsNoTracking().OrderBy(s => s.Code).Select(s => new PaymentSupplierView(s.Code, s.Name, s.IsActive)).ToListAsync();
    }

    /// <summary>
    /// 仕入先の照合済で未払の請求書を、支払を充てる順(負の請求書が先、次に締め日の古い順、同じ日なら Id の順。<see cref="Payment.Register"/> と同じ)に返す。
    /// 登録の画面で、支払額を入れる前にどこに充たるかを確かめるため。無い仕入先なら空。
    /// </summary>
    public async Task<IReadOnlyList<UnpaidSupplierInvoiceView>> ListUnpaidInvoicesAsync(string supplierCode)
    {
        Permissions.Require(user, Operation.Pay);
        await using var db = await sessions.CreateDbContextAsync();
        var rows = await db.SupplierInvoices.AsNoTracking().Where(i => i.Supplier.Code == supplierCode && i.Status == SupplierInvoiceStatus.Matched)
            .Select(i => new { Invoice = i, Number = EF.Property<string>(i, "Number") })
            .ToListAsync();
        // 負の請求書を先に、次に古い締め日から。締め日が同じなら登録した順(Id)で、Payment.Register が充てる順と同じにする(PR #47 の Minor 5)
        return rows.Where(r => r.Invoice.Unpaid.Yen != 0m)
            .OrderBy(r => r.Invoice.Unpaid.Yen > 0m).ThenBy(r => r.Invoice.ClosingDate).ThenBy(r => r.Invoice.Id)
            .Select(r => new UnpaidSupplierInvoiceView(r.Invoice.Id, r.Number, r.Invoice.SupplierInvoiceNumber, r.Invoice.ClosingDate, r.Invoice.DueDate, r.Invoice.Unpaid.Yen))
            .ToList();
    }

    // 登録・取消の後の読み直しにも使うので、参照の検査はしない(検査は呼ぶ側の入口で済んでいる)
    private static async Task<PaymentView> ReadAsync(SalesCoreDbContext db, long id)
    {
        var row = await db.Payments.AsNoTracking().Where(p => p.Id == id)
            .Select(p => new
            {
                Payment = p,
                Number = EF.Property<string>(p, "Number"),
                p.Supplier.Code,
                Reverses = p.Reverses == null ? null : new PaymentLink(p.Reverses.Id, EF.Property<string>(p.Reverses, "Number")),
            })
            .SingleOrDefaultAsync()
            ?? throw NotFound(id);
        var reversedBy = await db.Payments.Where(p => p.ReversesId == id)
            .Select(p => new PaymentLink(p.Id, EF.Property<string>(p, "Number")))
            .SingleOrDefaultAsync();
        var allocations = await db.Payments.Where(p => p.Id == id).SelectMany(p => p.Allocations).OrderBy(a => a.Id)
            .Select(a => new { a.SupplierInvoice.Id, Number = EF.Property<string>(a.SupplierInvoice, "Number"), a.SupplierInvoice.SupplierInvoiceNumber, a.SupplierInvoice.ClosingDate, a.Amount })
            .ToListAsync();

        var payment = row.Payment;
        return new PaymentView(payment.Id, row.Number, row.Code, payment.PaidOn, payment.Amount.Yen, payment.IsCancelled, row.Reverses, reversedBy,
            allocations.Select(a => new PaymentAllocationView(a.Id, a.Number, a.SupplierInvoiceNumber, a.ClosingDate, a.Amount.Yen)).ToList());
    }

    private static NotFoundException NotFound(long id) => new($"支払 {id} が無い。");
}
