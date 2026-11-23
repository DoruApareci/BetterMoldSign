using System.Security.Cryptography;
using BetterMoldSign.Core;

internal static class Epass2003PinChecks
{
    public static void Run()
    {
        int calls = 0;
        byte[]? suppliedCommand = null;
        Epass2003PinAuthentication.Login(command =>
        {
            calls++;
            if (calls == 1)
            {
                Check(command.SequenceEqual(Convert.FromHexString("0084000008")), "Unexpected challenge command.");
                return Convert.FromHexString("0102030405060708");
            }
            Check(calls == 2 && command.SequenceEqual(Convert.FromHexString("0082018108F503E2DAADCB7C24")), "User reference or independent synthetic PIN fixture differs.");
            suppliedCommand = command;
            return [];
        }, "246810"u8);
        Check(calls == 2 && suppliedCommand!.All(value => value == 0), "PIN proof command was retained or repeated.");
        calls = 0;
        Reject(() => Epass2003PinAuthentication.Login(_ => { calls++; return []; }, []));
        Check(calls == 0, "Empty PIN reached the token.");
        Reject(() => Epass2003PinAuthentication.Login(_ => { calls++; return []; }, new byte[129]));
        Check(calls == 0, "Oversized PIN reached the token.");
        Reject(() => Epass2003PinAuthentication.Login(_ => { calls++; return new byte[7]; }, "246810"u8));
        Check(calls == 1, "Malformed challenge triggered PIN authentication.");
        calls = 0;
        Reject(() => Epass2003PinAuthentication.Login(_ => { calls++; if (calls == 1) return new byte[8]; throw new CryptographicException("Synthetic transport failure"); }, "246810"u8));
        Check(calls == 2, "Failed authentication was retried.");
        Console.WriteLine("Independent PIN client checks passed: synthetic on-card exchange, user reference, ephemeral proof buffers, bounds and no retry. No hardware/PIN accessed.");
    }
    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is CryptographicException or ArgumentException) { return; }
        throw new InvalidOperationException("Invalid PIN flow was accepted.");
    }
    private static void Check(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); }
}
