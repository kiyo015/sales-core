using Microsoft.EntityFrameworkCore;
using SalesCore.Infrastructure.Persistence;

namespace SalesCore.Integration.Tests;

/// <summary>
/// ユースケースに渡す DbContext の工場。作り方(テストのトランザクションに入れるなど)を渡す。
/// 月次締めと重ねて確かめていない操作が、月次締めのロックする表に書くと、テストの終わりに落ちる(<see cref="ClosingWriters"/>)。
/// </summary>
/// <param name="listed">重ねて確かめてあるユースケース。省くと <see cref="ClosingWriters.Operations"/>。</param>
internal sealed class TestSessions(Func<SalesCoreDbContext> create, IEnumerable<string>? listed = null) : IDbContextFactory<SalesCoreDbContext>
{
    public SalesCoreDbContext CreateDbContext()
    {
        var db = create();
        if (ClosingWriters.CallingUseCase() is { } useCase)
        {
            db.SavingChanges += (_, _) => ClosingWriters.Check(useCase, db, listed ?? ClosingWriters.Operations.Values);
        }
        return db;
    }
}
