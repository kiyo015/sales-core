namespace SalesCore.Application;

// 仕入先の請求書(2026-12-16)。額は請求書に書いてある税率ごとの税抜額と消費税。省いた値は null で受け、理由を返す

public sealed record RegisterSupplierInvoice(string SupplierCode, string SupplierInvoiceNumber, DateOnly? ClosingDate, IReadOnlyList<SupplierInvoiceTaxLineInput>? TaxLines);

public sealed record SupplierInvoiceTaxLineInput(decimal? TaxRate, decimal? TaxableAmount, decimal? TaxAmount);

/// <summary>
/// 仕入先の請求書。差額と照合する仕入の番号は、照合済なら照合した仕入、不一致なら今照合したらどうなるか(締め日以前の未照合の仕入)。
/// 取消は差額も仕入も出さない。未払は照合済だけ出し、ほかは null(支払を充てない請求書。PR #47 の AIレビューの Minor 4)。
/// </summary>
public sealed record SupplierInvoiceView(
    long Id, string Number, string SupplierCode, string SupplierInvoiceNumber, DateOnly ClosingDate, string Status, decimal TotalAmount,
    DateOnly DueDate, decimal? UnpaidAmount, IReadOnlyList<SupplierInvoiceTaxLineView> TaxLines, IReadOnlyList<SupplierInvoiceDifferenceView> Differences, string? Reason,
    IReadOnlyList<string> PurchaseNumbers);

public sealed record SupplierInvoiceTaxLineView(decimal TaxRate, decimal TaxableAmount, decimal TaxAmount);

public sealed record SupplierInvoiceDifferenceView(decimal TaxRate, decimal InvoiceTaxable, decimal PurchaseTaxable, decimal InvoiceTax, decimal PurchaseTax);

/// <summary>登録の画面の仕入先。締め日の初期値は今日以前で最も近い締め日。</summary>
public sealed record SupplierClosingView(string Code, string Name, bool IsActive, DateOnly LatestClosingDate);

public sealed record SupplierInvoiceSummary(
    long Id, string Number, string SupplierCode, string SupplierInvoiceNumber, DateOnly ClosingDate, string Status, decimal TotalAmount, DateOnly DueDate, decimal? UnpaidAmount);
