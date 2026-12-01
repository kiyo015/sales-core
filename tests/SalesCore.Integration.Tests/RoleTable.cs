using SalesCore.Application;

namespace SalesCore.Integration.Tests;

/// <summary>業務ルール集の「役割」の表を読む。行 → その操作ができる役割。ユースケースの入口(PermissionTests)と API の経路(ApiPermissionMatrixTests)の期待に使う。</summary>
internal static class RoleTable
{
    private const string Header = "| 操作 | 営業 | 経理 | 管理者 |";

    public static Dictionary<string, string[]> Read()
    {
        var lines = File.ReadAllLines(FindBusinessRules());
        var start = Array.FindIndex(lines, l => l.Trim() == Header);
        Assert.True(start >= 0, $"業務ルール集に役割の表({Header})が無い");
        var roles = new[] { Roles.Sales, Roles.Accounting, Roles.Admin };

        return lines.Skip(start + 2)
            .TakeWhile(l => l.TrimStart().StartsWith('|'))
            .Select(l => l.Trim().Trim('|').Split('|').Select(c => c.Trim()).ToArray())
            .ToDictionary(
                cells => cells[0],
                cells => roles.Where((_, i) => cells[i + 1] == "○").ToArray());
    }

    private static string FindBusinessRules()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "docs", "domain", "business-rules.md");
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException("docs/domain/business-rules.md が見つからない");
    }
}
