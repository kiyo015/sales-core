using Xunit.Abstractions;
using Xunit.Sdk;

namespace SalesCore.E2E.Tests;

/// <summary>クラスの中でテストを流す順(小さい番号が先)。付けていないテストは最後。</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class OrderAttribute(int number) : Attribute
{
    public int Number { get; } = number;
}

/// <summary>
/// クラスの中のテストを <see cref="OrderAttribute"/> の番号の順に流す。月次締めは DB に1つなので、締める月の早いテストを先にする(<see cref="SalesToClosingE2ETests"/>)。
/// </summary>
public sealed class NumberedOrderer : ITestCaseOrderer
{
    // xUnit の GetNamedArgument は、名前付き引数だけでなくプロパティの値を読む。番号はコンストラクターで渡しているが、Number から読める
    public IEnumerable<TTestCase> OrderTestCases<TTestCase>(IEnumerable<TTestCase> testCases) where TTestCase : ITestCase =>
        testCases.OrderBy(t => t.TestMethod.Method.GetCustomAttributes(typeof(OrderAttribute)).SingleOrDefault()?.GetNamedArgument<int>(nameof(OrderAttribute.Number)) ?? int.MaxValue);
}
