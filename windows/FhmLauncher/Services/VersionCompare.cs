using System.Globalization;

namespace FhmLauncher.Services;

/// <summary>
/// 宽松版本号比较：按 . - + 分段，逐段比较前导数字；非数字段忽略。
/// 例：1.10.0 &gt; 1.9.0，1.0.0 == 1.0。
/// </summary>
public static class VersionCompare
{
    public static int Compare(string a, string b)
    {
        var pa = Split(a);
        var pb = Split(b);
        var len = Math.Max(pa.Length, pb.Length);
        for (var i = 0; i < len; i++)
        {
            var x = i < pa.Length ? pa[i] : 0;
            var y = i < pb.Length ? pb[i] : 0;
            if (x != y) return x < y ? -1 : 1;
        }
        return 0;
    }

    /// <summary>version 低于 min（需要更新）时返回 true。</summary>
    public static bool IsLower(string version, string min) => Compare(version, min) < 0;

    /// <summary>
    /// 两个包版本是否等价：1.0 与 1.0.0 视为同一版。
    /// 服务端填 1.0、mrpack 里 versionId 是 1.0.0 时，不能因为写法不同就判定要重装。
    /// </summary>
    public static bool Equivalent(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            return string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
        return Compare(a, b) == 0;
    }

    private static long[] Split(string version)
    {
        if (string.IsNullOrWhiteSpace(version)) return Array.Empty<long>();
        var parts = version.Split('.', '-', '+', '_');
        var result = new List<long>(parts.Length);
        foreach (var part in parts)
        {
            var digits = new string(part.TakeWhile(char.IsDigit).ToArray());
            if (long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                result.Add(n);
            else
                result.Add(0);
        }
        return result.ToArray();
    }
}
