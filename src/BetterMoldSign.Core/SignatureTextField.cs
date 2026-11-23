namespace BetterMoldSign.Core;

public sealed record SignatureTextField
{
    public int Position { get; set; }
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
    public bool Boxed { get; set; }
}

public sealed record SignatureTextLine(string Text, bool Boxed = false);
