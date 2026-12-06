using System.Globalization;

namespace FamilyMoney.Updates;

/// <summary>Версия релиза в формате 0.YYMMDD.run.</summary>
public sealed record ReleaseVersion(int Date, int Build) : IComparable<ReleaseVersion>
{
    public static bool TryParse(string? value, out ReleaseVersion version)
    {
        version = null!;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var text = value.Trim();
        if (text.StartsWith('v') || text.StartsWith('V'))
        {
            text = text[1..];
        }

        var parts = text.Split('.');
        if (parts.Length is < 2 or > 3 || parts[0] != "0")
        {
            return false;
        }

        if (parts[1].Length != 6
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var date))
        {
            return false;
        }

        var year = 2000 + date / 10000;
        var month = date / 100 % 100;
        var day = date % 100;
        try
        {
            _ = new DateOnly(year, month, day);
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }

        var build = 0;
        if (parts.Length == 3
            && (!int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out build)
                || build < 0))
        {
            return false;
        }

        version = new ReleaseVersion(date, build);
        return true;
    }

    public int CompareTo(ReleaseVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        var dateComparison = Date.CompareTo(other.Date);
        return dateComparison != 0 ? dateComparison : Build.CompareTo(other.Build);
    }

    public override string ToString() => $"0.{Date:D6}.{Build}";
}
