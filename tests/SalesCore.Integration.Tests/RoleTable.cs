using SalesCore.Application;

namespace SalesCore.Integration.Tests;

/// <summary>
/// 業務ルール集の「役割」の表を読む。行 → その操作ができる役割。ユースケースの入口(PermissionTests)と API の経路(ApiPermissionMatrixTests)の期待に使う。
/// 役割は表の見出しの列から読む(コードの <see cref="SalesCore.Application.Roles.All"/> からは作らない。役割を足し忘れたコードを、表との食い違いで止めるため)。
/// </summary>
internal static class RoleTable
{
    private const string FirstColumn = "| 操作 |";

    // 表は「### 役割」の節の中(次の見出しまで)で探す(ほかの節に「| 操作 |」で始まる表を置いても、黙って読まない。PR #37・#38 の AIレビュー)
    private const string Section = "### 役割";

    /// <summary>表の見出しの役割(左から順)。</summary>
    public static string[] Roles() => Load().Roles;

    public static Dictionary<string, string[]> Read() => Load().Rows;

    private static (string[] Roles, Dictionary<string, string[]> Rows) Load()
    {
        var lines = File.ReadAllLines(FindBusinessRules());
        var section = Array.FindIndex(lines, l => l.StartsWith(Section, StringComparison.Ordinal));
        Assert.True(section >= 0, $"業務ルール集に「{Section}」の節が無い");
        var next = Array.FindIndex(lines, section + 1, l => l.StartsWith('#'));
        var end = next < 0 ? lines.Length : next;
        var start = Array.FindIndex(lines, section, end - section, l => l.Trim().StartsWith(FirstColumn, StringComparison.Ordinal));
        Assert.True(start >= 0, $"業務ルール集の「{Section}」に役割の表(見出しが「{FirstColumn}」で始まる)が無い");
        var roles = Cells(lines[start]).Skip(1).ToArray();

        var rows = lines.Skip(start + 2)
            .TakeWhile(l => l.TrimStart().StartsWith('|'))
            .Select(Cells)
            .ToDictionary(
                cells => cells[0],
                cells =>
                {
                    Assert.True(cells.Length == roles.Length + 1, $"役割の表の「{cells[0]}」の列の数が見出しと違う");
                    Assert.All(cells.Skip(1), c => Assert.Contains(c, new[] { "○", "―" }));
                    return roles.Where((_, i) => cells[i + 1] == "○").ToArray();
                });
        return (roles, rows);

        static string[] Cells(string line) => line.Trim().Trim('|').Split('|').Select(c => c.Trim()).ToArray();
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
