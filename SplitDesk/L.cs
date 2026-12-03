using System.Globalization;

namespace SplitDesk;

/// <summary>Oberflächensprache: Deutsch bei deutschem Windows, sonst Englisch.</summary>
internal static class L
{
    public static readonly bool German =
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("de", StringComparison.OrdinalIgnoreCase);

    public static string T(string de, string en) => German ? de : en;
}
