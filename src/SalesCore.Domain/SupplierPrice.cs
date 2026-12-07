namespace SalesCore.Domain;

/// <summary>
/// 仕入単価(仕入先 × 商品 × 期間)。業務ルール集「5. 購買」(2026-12-07 本人の決定: 得意先別単価と同じ期間の決まり)。
/// 期間は初日と末日を含み、末日が空なら無期限。改定は新しい単価の登録で行い、無期限の前の単価を新しい初日の前日で閉じる。
/// 新しい単価が末日つき(特価など)なら、前の単価を末日の翌日から続ける。誤りは無効にする(物理削除しない)。
/// 発注の単価は、明細で指定 → 発注日に有効な仕入単価(標準の原価は持たない。段階4では作らない)。
/// </summary>
public sealed class SupplierPrice : IPricePeriod
{
    private SupplierPrice()
    {
        // DB から読み込むとき(EF Core)に使う
    }

    private SupplierPrice(Supplier supplier, Product product, decimal unitCost, DateOnly validFrom, DateOnly? validTo)
    {
        Supplier = supplier;
        Product = product;
        UnitCost = unitCost;
        ValidFrom = validFrom;
        ValidTo = validTo;
    }

    public long Id { get; private set; }

    public Supplier Supplier { get; private set; } = null!;

    public Product Product { get; private set; } = null!;

    public decimal UnitCost { get; private set; }

    public DateOnly ValidFrom { get; private set; }

    /// <summary>この日まで有効。無ければ無期限。</summary>
    public DateOnly? ValidTo { get; private set; }

    public bool IsActive { get; private set; } = true;

    /// <summary>
    /// 仕入単価を登録する。<paramref name="existing"/> には、同じ仕入先・商品の登録済みの単価を渡す。
    /// 閉じた時に新しい単価が末日つきなら、前の単価の続き(<c>Continued</c>)を返す(呼ぶ側が保存する)。
    /// </summary>
    public static (SupplierPrice Registered, SupplierPrice? Continued) Register(
        Supplier supplier, Product product, decimal unitCost, DateOnly validFrom, DateOnly? validTo, IEnumerable<SupplierPrice> existing)
    {
        MasterInput.UnitPrice(unitCost, "仕入単価", nameof(unitCost));
        var same = existing.Where(p => p.IsActive && p.Is(supplier, product)).ToList();
        var (closing, closeOn, continueFrom) = PricePeriods.Fit(same, validFrom, validTo, clash =>
            new BusinessRuleException($"{supplier.Code} の {product.Code} の仕入単価は、{clash.PeriodText()} の単価と期間が重なる。"));
        if (closing is not null) closing.ValidTo = closeOn;
        var continued = continueFrom is { } from ? new SupplierPrice(supplier, product, closing!.UnitCost, from, null) : null;
        return (new SupplierPrice(supplier, product, unitCost, validFrom, validTo), continued);
    }

    /// <summary>誤って登録した単価を無効にする。無効の単価は発注で引かず、重なりの判定からも外す。</summary>
    public void Invalidate()
    {
        if (!IsActive) throw new BusinessRuleException($"{ValidFrom:yyyy-MM-dd} からの仕入単価は既に無効。");
        IsActive = false;
    }

    /// <summary>発注の単価。明細で指定 → 発注日に有効な仕入単価。どちらも無ければ null(明細で入れてもらう)。</summary>
    public static decimal? UnitCostFor(Supplier supplier, Product product, DateOnly orderedOn, IEnumerable<SupplierPrice> prices, decimal? specified = null) =>
        // 有効な単価は重ならない(登録と DB の排他制約が止める)ので、あっても1つ
        specified ?? prices.SingleOrDefault(p => p.Is(supplier, product) && p.Covers(orderedOn))?.UnitCost;

    // 仕入先と商品はコードで照らす(コードは一意。別の DbContext で読んだものを見落とさない。得意先別単価と同じ)
    private bool Is(Supplier supplier, Product product) => Supplier.Code == supplier.Code && Product.Code == product.Code;
}
