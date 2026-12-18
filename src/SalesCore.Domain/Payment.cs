namespace SalesCore.Domain;

/// <summary>
/// 支払(2026-12-17 本人の決定)。仕入先の照合済で未払の請求書に、締め日の古い順で自動に充てる(入金と同じ。請求書は選ばせない)。
/// 負の請求書(赤伝だけの締め)は、締め日に関わらず先に全額差し引く。支払は照合済の未払の合計までで、前払は持たない
/// (充て切れない支払は無いので、入金と違って割当の合計を行に持たない。合計はいつも支払額)。
/// 取消は赤黒(打ち消しの支払と割当)で表し、元の支払は書き換えない。決まりは業務ルール集「5. 購買」の「支払」。
/// </summary>
public sealed class Payment
{
    // 額の列は numeric(15,0)。超えると DB の桁あふれ(500)になるので、その前に入力の誤りとして止める(入金と同じ)
    private const decimal MaxYen = 999_999_999_999_999m;

    private readonly List<PaymentAllocation> _allocations = [];

    private Payment()
    {
        // DB から読み込むとき(EF Core)に使う
    }

    private Payment(Supplier supplier, DateOnly paidOn, Money amount, Payment? reverses)
    {
        Supplier = supplier;
        PaidOn = paidOn;
        Amount = amount;
        Reverses = reverses;
    }

    public long Id { get; private set; }

    public Supplier Supplier { get; private set; } = null!;

    public DateOnly PaidOn { get; private set; }

    /// <summary>支払額。打ち消しの支払は負。</summary>
    public Money Amount { get; private set; }

    /// <summary>打ち消しの支払なら、元の支払。</summary>
    public Payment? Reverses { get; private set; }

    public long? ReversesId { get; private set; }

    /// <summary>打ち消された元の支払。</summary>
    public bool IsCancelled { get; private set; }

    public IReadOnlyList<PaymentAllocation> Allocations => _allocations;

    /// <summary>支払を登録し、渡した請求書の未払に充てる。負の請求書を先に全額、残りを締め日の古い順に。</summary>
    /// <param name="invoices">仕入先の照合済の請求書(ユースケースが集める)。払い終えたものが混じっていてもよい(飛ばす)。順は問わない。</param>
    /// <param name="today">日本時間の今日。支払日はこの日まで(入金と同じ)。</param>
    public static Payment Register(Supplier supplier, DateOnly paidOn, Money amount, IEnumerable<SupplierInvoice> invoices, DateOnly today)
    {
        if (amount.Yen <= 0m)
        {
            throw new InvalidInputException($"支払額 {amount.Yen} 円は、1円以上にする。", nameof(amount));
        }
        if (amount.Yen > MaxYen)
        {
            throw new InvalidInputException($"支払額は {MaxYen:#,0} 円まで。", nameof(amount));
        }
        if (paidOn > today)
        {
            throw new InvalidInputException($"支払日 {paidOn:yyyy-MM-dd} は、今日({today:yyyy-MM-dd})より先にできない。", nameof(paidOn));
        }
        var targets = invoices.ToList();
        // 同じ請求書が2度渡されたら、未払を二重に数えて充てすぎるので止める(PR #47 の Minor 1)
        if (targets.Distinct().Count() != targets.Count)
        {
            throw new BusinessRuleException("同じ仕入先の請求書が2度渡された。請求書を集める条件を確かめる。");
        }
        // 請求書を集める条件(ユースケースの検索)を誤っても、ほかの仕入先・照合済でない請求書には充てない
        foreach (var invoice in targets)
        {
            if (invoice.Supplier.Code != supplier.Code)
            {
                throw new BusinessRuleException($"仕入先 {invoice.Supplier.Code} の請求書に、仕入先 {supplier.Code} の支払を充てない。");
            }
            if (invoice.Status != SupplierInvoiceStatus.Matched)
            {
                throw new BusinessRuleException($"仕入先の請求書 {invoice.SupplierInvoiceNumber} は照合済でない。照合済の請求書にだけ支払う。");
            }
        }
        // 古い締め日から。締め日が同じ請求書(請求書番号を分けて送られた時)は登録した順(Id)にして、毎回同じ順に充てる(PR #47 の Minor 5)
        var open = targets.Where(i => i.Unpaid.Yen != 0m).OrderBy(i => i.ClosingDate).ThenBy(i => i.Id).ToList();
        var unpaid = open.Aggregate(Money.Zero, (sum, i) => sum + i.Unpaid);
        if (amount.Yen > unpaid.Yen)
        {
            throw new BusinessRuleException($"支払額 {amount.Yen:#,0} 円は、仕入先 {supplier.Code} の照合済で未払の額({unpaid.Yen:#,0} 円)まで。");
        }

        var payment = new Payment(supplier, paidOn, amount, reverses: null);
        foreach (var credit in open.Where(i => i.Unpaid.Yen < 0m))
        {
            payment.AllocateTo(credit, credit.Unpaid);
        }
        // 支払額が未払の合計以下なので、正の請求書で充て切れる
        foreach (var invoice in open.Where(i => i.Unpaid.Yen > 0m))
        {
            var rest = payment.Amount - payment.Allocated;
            if (rest.Yen == 0m)
            {
                break;
            }
            payment.AllocateTo(invoice, rest.Yen < invoice.Unpaid.Yen ? rest : invoice.Unpaid);
        }
        return payment;
    }

    /// <summary>
    /// 取り消す。打ち消しの支払(今日の日付・負の額)を作り、元の割当を同じ請求書・同じ額で打ち消す(請求書は元の未払に戻る)。
    /// 割当(と請求書)を読み込んでから呼ぶ。
    /// </summary>
    /// <param name="today">日本時間の今日。打ち消しの支払の日付(入金と同じ)。</param>
    public Payment Cancel(DateOnly today)
    {
        if (Reverses is not null || ReversesId is not null)
        {
            throw new BusinessRuleException("打ち消しの支払は取り消せない。入れ直すなら、新しい支払を登録する。");
        }
        if (IsCancelled)
        {
            throw new BusinessRuleException($"支払 {Id} は取り消し済み。");
        }
        // 読み込み忘れは、どの請求書も書き換える前に止める(入金と同じ)
        if (Allocated != Amount || _allocations.Any(a => a.SupplierInvoice is null) || Supplier is null)
        {
            throw new InvalidOperationException($"支払 {Id} の割当・請求書・仕入先を読み込んでいない。");
        }

        var reversal = new Payment(Supplier, today, -Amount, reverses: this);
        foreach (var allocation in _allocations)
        {
            reversal.AllocateTo(allocation.SupplierInvoice, -allocation.Amount);
        }
        IsCancelled = true;
        return reversal;
    }

    private Money Allocated => _allocations.Aggregate(Money.Zero, (sum, a) => sum + a.Amount);

    private void AllocateTo(SupplierInvoice invoice, Money amount)
    {
        invoice.Pay(amount);
        _allocations.Add(new PaymentAllocation(invoice, amount));
    }
}

/// <summary>支払の割当(payment_allocations の1行)。どの請求書に、いくら充てたか。負の請求書への割当と打ち消しは負。</summary>
public sealed class PaymentAllocation
{
    private PaymentAllocation()
    {
        // DB から読み込むとき(EF Core)に使う
    }

    internal PaymentAllocation(SupplierInvoice supplierInvoice, Money amount)
    {
        SupplierInvoice = supplierInvoice;
        Amount = amount;
    }

    public long Id { get; private set; }

    public SupplierInvoice SupplierInvoice { get; private set; } = null!;

    public Money Amount { get; private set; }
}
