using System.Globalization;

namespace Kura;

/// <summary>
/// Minimal bilingual messages. Every user-facing string is written as an (English, Japanese) pair
/// at the call site, so a translation can never drift away from the text it translates.
/// </summary>
public static class Msg
{
    static bool? _japanese;

    /// <summary>True to print Japanese. Defaults to KURA_LANG, then the UI culture.</summary>
    public static bool Japanese
    {
        get => _japanese ??= Detect();
        set => _japanese = value;
    }

    static bool Detect()
    {
        string? env = Environment.GetEnvironmentVariable("KURA_LANG");
        if (!string.IsNullOrWhiteSpace(env))
            return env.StartsWith("ja", StringComparison.OrdinalIgnoreCase);
        return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ja";
    }

    public static string T(string en, string ja) => Japanese ? ja : en;

    public static string Size(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : $"{v:0.0} {units[i]}";
    }

    public static string Count(long n) => n.ToString("N0", CultureInfo.InvariantCulture);
}
