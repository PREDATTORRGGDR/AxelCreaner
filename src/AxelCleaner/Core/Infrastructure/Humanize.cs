using System.Globalization;

namespace AxelCleaner.Core.Infrastructure;

public static class Humanize
{
    private static readonly string[] Units = { "Б", "КБ", "МБ", "ГБ", "ТБ" };

    public static string Bytes(long value)
    {
        if (value <= 0) return "0 Б";
        double v = value;
        var i = 0;
        while (v >= 1024 && i < Units.Length - 1) { v /= 1024; i++; }
        var digits = v >= 100 || i == 0 ? 0 : v >= 10 ? 1 : 2;
        return v.ToString("N" + digits, CultureInfo.CurrentCulture) + " " + Units[i];
    }

    public static string Count(int n, string one, string few, string many)
    {
        var mod100 = n % 100;
        var mod10 = n % 10;
        if (mod100 is >= 11 and <= 14) return $"{n} {many}";
        return mod10 switch
        {
            1 => $"{n} {one}",
            2 or 3 or 4 => $"{n} {few}",
            _ => $"{n} {many}"
        };
    }

    public static string Files(int n) => Count(n, "файл", "файла", "файлов");

    public static string Duration(TimeSpan t) =>
        t.TotalSeconds < 1 ? $"{t.TotalMilliseconds:N0} мс"
        : t.TotalMinutes < 1 ? $"{t.TotalSeconds:N1} с"
        : $"{(int)t.TotalMinutes} мин {t.Seconds} с";
}
