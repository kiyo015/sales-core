using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using SalesCore.Application;
using SalesCore.Infrastructure.Persistence;

namespace SalesCore.Integration.Tests;

/// <summary>
/// 月次締めがロックする表と、そこに書く操作の一覧。月次締めと重ねるテスト(<see cref="MonthlyClosingConcurrencyTests"/>)の対象。
/// 足し忘れは <see cref="TestSessions"/> が見つける: 一覧に無いユースケースがこの表に書くと、その操作を通したテストが終わりに落ちる
/// (PR #51 の AIレビューの Minor。結合テストが1つも無い操作は見つからない)。
/// </summary>
internal static class ClosingWriters
{
    /// <summary>月次締めがロックする表。実際のロックと同じことは <see cref="MonthlyClosingTests"/> が確かめる。</summary>
    public static readonly string[] Tables = ["sales_records", "receipts", "invoices", "purchase_records", "payments", "supplier_invoices"];

    /// <summary>操作の名前と、そのユースケース。</summary>
    public static readonly IReadOnlyDictionary<string, string> Operations = new Dictionary<string, string>
    {
        ["入金の登録"] = $"{nameof(ReceiptUseCases)}.{nameof(ReceiptUseCases.RegisterAsync)}",
        ["入金の取消"] = $"{nameof(ReceiptUseCases)}.{nameof(ReceiptUseCases.CancelAsync)}",
        ["請求の締め"] = $"{nameof(InvoiceUseCases)}.{nameof(InvoiceUseCases.CloseAsync)}",
        ["出荷の確定"] = $"{nameof(SalesOrderUseCases)}.{nameof(SalesOrderUseCases.ConfirmShipmentAsync)}",
        ["検収"] = $"{nameof(PurchaseOrderUseCases)}.{nameof(PurchaseOrderUseCases.InspectAsync)}",
        ["仕入の取消"] = $"{nameof(PurchaseOrderUseCases)}.{nameof(PurchaseOrderUseCases.CancelPurchaseRecordAsync)}",
        ["仕入先の請求書の登録"] = $"{nameof(SupplierInvoiceUseCases)}.{nameof(SupplierInvoiceUseCases.RegisterAsync)}",
        ["仕入先の請求書の取消"] = $"{nameof(SupplierInvoiceUseCases)}.{nameof(SupplierInvoiceUseCases.CancelAsync)}",
        ["支払の登録"] = $"{nameof(PaymentUseCases)}.{nameof(PaymentUseCases.RegisterAsync)}",
        ["支払の取消"] = $"{nameof(PaymentUseCases)}.{nameof(PaymentUseCases.CancelAsync)}",
        [Rematch] = $"{nameof(SupplierInvoiceUseCases)}.{nameof(SupplierInvoiceUseCases.RematchAsync)}",
    };

    /// <summary>これだけは月次締めと逆の順に書き、デッドロックになる(2026-12-23 本人の決定で受け入れた)。</summary>
    public const string Rematch = "照合し直し";

    /// <summary>今 DbContext を作ろうとしているユースケース(クラス.メソッド)。テストが直に作る時は null。</summary>
    public static string? CallingUseCase() => new StackTrace().GetFrames()
        .Select(f => f.GetMethod())
        .Where(m => m?.DeclaringType?.DeclaringType is { } outer && outer.Namespace == typeof(ReceiptUseCases).Namespace && outer.Name.EndsWith("UseCases"))
        // async のメソッドは「<名前>d__番号」という入れ子の型になる
        .Select(m => $"{m!.DeclaringType!.DeclaringType!.Name}.{m.DeclaringType.Name.Split('<', '>')[1]}")
        .FirstOrDefault();

    private static readonly ConcurrentQueue<string> Unlisted = new();

    /// <summary>一覧に無いユースケースが、月次締めのロックする表に書こうとしていれば覚えておく(保存は止めない。API や画面を通ると、止めた理由が 500 や時間切れに隠れるため)。</summary>
    public static void Check(string useCase, SalesCoreDbContext db, IEnumerable<string> listed)
    {
        if (listed.Contains(useCase)) return;
        var written = db.ChangeTracker.Entries()
            .Where(e => e.State is EntityState.Added or EntityState.Modified).Select(e => e.Metadata.GetTableName()!)
            .Intersect(Tables).ToList();
        if (written.Count > 0)
        {
            Unlisted.Enqueue($"{useCase} は、月次締めがロックする表({string.Join("、", written)})に書く。{nameof(ClosingWriters)}.{nameof(Operations)} に足し、月次締めと重ねて確かめる。");
        }
    }

    /// <summary>テストの終わりに呼ぶ。一覧に無い操作が書いていれば、理由を出して落とす。</summary>
    public static void EnsureNoneUnlisted()
    {
        var found = Unlisted.ToArray().Distinct().ToList();
        Unlisted.Clear(); // 次のテストに持ち越さない
        if (found.Count > 0) Assert.Fail(string.Join(Environment.NewLine, found));
    }
}
