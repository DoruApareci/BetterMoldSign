using System.Globalization;
using System.Resources;

namespace BetterMoldSign.Core;

public static class AppText
{
    private static readonly ResourceManager Resources = new("BetterMoldSign.Core.Localization.Strings", typeof(AppText).Assembly);
    private static CultureInfo culture = CultureInfo.GetCultureInfo("en");
    public static string Language => Volatile.Read(ref culture).Name;
    public static void SetLanguage(string code)
    {
        if (code is not ("en" or "ro" or "ru")) throw new ArgumentException("Choose English, Romanian or Russian.", nameof(code));
        var selected = CultureInfo.GetCultureInfo(code);
        Volatile.Write(ref culture, selected);
        CultureInfo.CurrentUICulture = selected;
        CultureInfo.DefaultThreadCurrentUICulture = selected;
    }
    public static string Text(string englishText)
    {
        ArgumentNullException.ThrowIfNull(englishText);
        var selected = Volatile.Read(ref culture);
        if (selected.Name == "en") return englishText;
        string? match = Resources.GetString(englishText, selected);
        // Resource lookups are case-sensitive; a few status strings start lowercase ("server stopped").
        if (match is null && englishText.Length > 0 && char.IsLower(englishText[0]))
            match = Resources.GetString(char.ToUpperInvariant(englishText[0]) + englishText[1..], selected);
        return match ?? englishText;
    }
    public static string Format(string englishFormat, params object?[] arguments) =>
        string.Format(Volatile.Read(ref culture), Text(englishFormat), arguments);
}
