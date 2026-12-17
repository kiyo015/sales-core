namespace SalesCore.Application;

// 支払(2026-12-17)。省いた値は null で受け、理由を返す

public sealed record RegisterPayment(string SupplierCode, DateOnly? PaidOn, decimal? Amount);

public sealed record PaymentView(
    long Id, string Number, string SupplierCode, DateOnly PaidOn, decimal Amount, bool IsCancelled, PaymentLink? Reverses, PaymentLink? ReversedBy,
    IReadOnlyList<PaymentAllocationView> Allocations);

public sealed record PaymentLink(long Id, string Number);

public sealed record PaymentAllocationView(long SupplierInvoiceId, string Number, string SupplierInvoiceNumber, DateOnly ClosingDate, decimal Amount);

public sealed record PaymentSummary(long Id, string Number, string SupplierCode, DateOnly PaidOn, decimal Amount, bool IsCancelled, string? ReversesNumber);

public sealed record PaymentSupplierView(string Code, string Name, bool IsActive);

public sealed record UnpaidSupplierInvoiceView(long Id, string Number, string SupplierInvoiceNumber, DateOnly ClosingDate, DateOnly DueDate, decimal Unpaid);
