using System.Globalization;

namespace AwesomeDownloader.Core;

public static class SemVer
{
    public static int Compare(string a, string b)
    {
        var (coreA, preA) = Split(a);
        var (coreB, preB) = Split(b);
        for (var i = 0; i < 3; i++)
        {
            var c = Part(coreA, i).CompareTo(Part(coreB, i));
            if (c != 0) return c;
        }
        if (preA.Length == 0 || preB.Length == 0) return preA.Length == preB.Length ? 0 : preA.Length == 0 ? 1 : -1;
        for (var i = 0; i < Math.Min(preA.Length, preB.Length); i++)
        {
            var x = preA[i];
            var y = preB[i];
            var xn = long.TryParse(x, NumberStyles.None, CultureInfo.InvariantCulture, out var nx);
            var yn = long.TryParse(y, NumberStyles.None, CultureInfo.InvariantCulture, out var ny);
            var c = xn && yn ? nx.CompareTo(ny) : xn ? -1 : yn ? 1 : string.CompareOrdinal(x, y);
            if (c != 0) return Math.Sign(c);
        }
        return preA.Length.CompareTo(preB.Length);
    }

    private static (string[] Core, string[] Pre) Split(string v)
    {
        v = v.TrimStart('v', 'V');
        var plus = v.IndexOf('+');
        if (plus >= 0) v = v[..plus];
        var dash = v.IndexOf('-');
        var pre = dash >= 0 ? v[(dash + 1)..].Split('.') : [];
        return ((dash >= 0 ? v[..dash] : v).Split('.'), pre);
    }

    private static long Part(string[] core, int i) =>
        i < core.Length && long.TryParse(core[i], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
}
