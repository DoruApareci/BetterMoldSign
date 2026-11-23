namespace BetterMoldSign.Core;

public sealed record TrayColors(string Stopped = "#708090", string Running = "#4169E1", string Token = "#2E8B57")
{
    internal static string? Normalize(string? color) =>
        color is { Length: 7 } && color[0] == '#' && color.Skip(1).All(Uri.IsHexDigit) ? color.ToUpperInvariant() : null;
}
