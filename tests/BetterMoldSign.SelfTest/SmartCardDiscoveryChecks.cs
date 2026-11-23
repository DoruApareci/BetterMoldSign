using System.Reflection;
using BetterMoldSign.Core;

internal static class SmartCardDiscoveryChecks
{
    public static void Run()
    {
        char[] names = "USB Reader\0Cititor șț\0\0".ToCharArray();
        Check(Invoke<List<string>>("ParseReaderNames", names, (uint)names.Length).SequenceEqual(new[] { "USB Reader", "Cititor șț" }), "MULTI_SZ lost reader names or Unicode.");
        Check(Invoke<List<string>>("ParseReaderNames", new[] { '\0', '\0' }, 2u).Count == 0, "Empty MULTI_SZ was not empty.");
        Rejects(() => Invoke<List<string>>("ParseReaderNames", "Reader\0".ToCharArray(), 7u));
        Rejects(() => Invoke<List<string>>("ParseReaderNames", "Reader".ToCharArray(), 6u));
        Rejects(() => Invoke<List<string>>("ParseReaderNames", new char[2], 3u));
        Rejects(() => Invoke<List<string>>("ParseReaderNames", new char[2], 0u));
        Rejects(() => Invoke<List<string>>("ParseReaderNames", new char[65537], 65537u));
        Rejects(() => Invoke<List<string>>("ParseReaderNames", "A\0\0B\0\0".ToCharArray(), 6u));
        char[] excessive = (string.Join('\0', Enumerable.Range(0, 65).Select(index => "Reader" + index)) + "\0\0").ToCharArray();
        Rejects(() => Invoke<List<string>>("ParseReaderNames", excessive, (uint)excessive.Length));
        byte[] atr = [0x3B, 0x80, 0x01];
        SmartCardReaderInfo Describe(uint state, uint size = 3) => Invoke<SmartCardReaderInfo>("DescribeReader", "Synthetic reader", state, atr, size);
        Check(Describe(0x22).Present && Describe(0x22).AtrHex == "3B8001", "PRESENT/CHANGED lost card presence or ATR.");
        Check(Describe(0x00050022).EventCounter == 5, "Card insertion/removal counter was lost.");
        Check(Describe(0xA0).Present && Describe(0x120).Present && Describe(0x220).Present, "Present/in-use/exclusive cards were hidden.");
        Check(Describe(0x420, 0).Present && Describe(0x420, 0).AtrHex == "", "Unpowered card invented an ATR.");
        foreach (uint state in new uint[] { 0, 1, 4, 8, 0x10, 0x24, 0x28, 0x30, 0x80, 0x100 })
            Check(!Describe(state).Present && Describe(state).AtrHex == "", "Unavailable or empty state established presence.");
        Rejects(() => Describe(0x20, 4));
        Rejects(() => Invoke<SmartCardReaderInfo>("DescribeReader", "Synthetic reader", 0x20u, new byte[37], 37u));
        var error = Invoke<SmartCardDiscoveryResult>("Error", unchecked((int)0x8010001D));
        Check(error.Readers.Count == 0 && error.Errors.Single().Contains("0x8010001D", StringComparison.Ordinal), "Native failure lost its redacted code.");
        Console.WriteLine("Smart-card inventory checks passed: bounded MULTI_SZ, flags, ATR lengths and error codes; no native API called.");
    }

    private static T Invoke<T>(string method, params object[] arguments) => (T)typeof(SmartCardDiscovery).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, arguments)!;
    private static void Rejects(Action action)
    {
        try { action(); }
        catch (TargetInvocationException error) when (error.InnerException is ArgumentException) { return; }
        throw new InvalidOperationException("Malformed smart-card discovery data was accepted.");
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Smart-card inventory check failed: " + message);
    }
}
