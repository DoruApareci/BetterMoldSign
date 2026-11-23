using System.Security.Cryptography;
using BetterMoldSign.Core;

internal static class Epass2003AesChecks
{
    // Synthetic transcript independently calculated with Node/OpenSSL and Windows .NET; no device credentials.
    private static byte[] Bytes(string hex) => Convert.FromHexString(hex);
    private const string Init = "F0F1F2F3F4F5F6F7F8F901010123456789ABCDEF71FE9AD21D0F3F149000";
    private const string Reply = "871101AD622D6ED0B997172A5B00E7E3D066F0990290008E0838C40D0EA558339F9000";
    private static Epass2003AesSession Session(byte[]? response = null) => Epass2003AesSession.Create(
        Bytes("112233445566778899AABBCCDDEEFF00"), Bytes("89ABCDEF0123456776543210FEDCBA98"), Bytes("789ABCDEF00DBEEF"), response ?? Bytes(Init));
    public static void Run()
    {
        using (var session = Session())
        {
            session.AcceptAuthentication(Bytes("9000"));
            byte[] block = Enumerable.Range(0, 256).Select(value => (byte)value).ToArray();
            byte[] command = session.ProtectOperation(0x2A, 0x80, 0x86, block, 0);
            Check(command.Length == 298 && Convert.ToHexString(SHA256.HashData(command)) == "BDEF6B88D22FDFFFD27C22A02ED7C522FF6620D8898808EEEB6FC2BB55216CB9", "Extended RSA operation differs from independent Node/OpenSSL vector.");
            byte[] response = Bytes("878201110126A16BCCFB34F0EB0B90860559DF33955F7A41AA850ACA98124E602DC4589A2760020C83BF35BD7D2BF45EE64697543369EA7B2AC8AEF8B3C99C61D4ABC6F95EF9F5BDF192096A89AEA91442C2A81B983136BC6F046E633FFED7CFBC0209DA8ECE81934F9C1E9D52D7C7197517669796626FBCB1B0602545FFA2568D5FA1B512042D89FC3297F490D468EC95502CC34686EF865A8F7E30A667A640BAE3B431E7378B5C360DFB9A6D7D8CCADAF7022A71EA644230D456F4C387266A47447751A2538A49B873294CFEE95EDD2B965EC657DB09B70019194B538DD66640E1996AA272AE80F8B5B854C82820145FDE6EB84DFABB187B260FE88548D51658625BEC9C8FD2BB4142FCAC00BA8295DA2E37C814990290008E086622E149B1DC628F9000");
            Check(session.Unprotect(response).SequenceEqual(block), "Extended RSA response MAC/decryption failed.");
            Reject<ArgumentException>(() => session.ProtectOperation(0x24, 0, 0x81, new byte[8], null));
            Reject<ArgumentException>(() => session.ProtectOperation(0x82, 1, 0x82, new byte[8], null));
        }
        Check(Epass2003AesSession.InitializeUpdateCommand(Bytes("789ABCDEF00DBEEF")).SequenceEqual(Bytes("8050000008789ABCDEF00DBEEF1C")), "Initialization command differs from independent fixture.");
        using (var session = Session())
        {
            Check(session.ExternalAuthenticateCommand().SequenceEqual(Bytes("8482030010445CDE9392E17360DDDA359317A6BD38")), "Host proof or initial MAC differs from independent fixture.");
            Reject<InvalidOperationException>(() => session.ProtectReadOnly(Bytes("00B0000004")));
            session.AcceptAuthentication(Bytes("9000"));
            Reject<ArgumentException>(() => session.ProtectReadOnly(Bytes("0020000001")));
            Check(session.ProtectReadOnly(Bytes("00B0000004")).SequenceEqual(Bytes("0CB000000D9701048E08531F49690FD3DFFC04")), "Protected command or counter differs from independent fixture.");
            Reject<InvalidOperationException>(() => session.ProtectReadOnly(Bytes("00B0000004")));
            Check(session.Unprotect(Bytes(Reply)).SequenceEqual("TEST"u8.ToArray()), "Authenticated response did not decrypt to expected public data.");
            Reject<InvalidOperationException>(() => session.Unprotect(Bytes(Reply)));
            _ = session.ProtectReadOnly(Bytes("00B0000004"));
            Reject<CryptographicException>(() => session.Unprotect(Bytes(Reply)));
            Reject<ObjectDisposedException>(() => session.ProtectReadOnly(Bytes("00B0000004")));
        }
        using (var session = Session())
        {
            session.AcceptAuthentication(Bytes("9000"));
            Check(session.ProtectReadOnly(Bytes("00A40000022003")).SequenceEqual(Bytes("0CA4000020871101A99ECECA96A27EA97BD43013C0E3679E9701008E088C455303FE79315F00")), "SELECT omitted the requested file information or changed its MAC.");
            Check(session.Unprotect(Bytes("871101CD722BD00D82EC295D2B0CF124BB57F6990290008E08D0E58C917C83F1409000")).SequenceEqual(Bytes("6F048002003C")), "Protected file information failed independent response vector.");
        }
        using (var session = Session())
        {
            session.AcceptAuthentication(Bytes("9000")); _ = session.ProtectReadOnly(Bytes("00A40000022003"));
            Reject<CryptographicException>(() => session.Unprotect(Bytes("9000")));
        }
        byte[] badProof = Bytes(Init); badProof[20] ^= 1;
        Reject<CryptographicException>(() => Session(badProof).Dispose());
        Reject<CryptographicException>(() => Session([0, .. Bytes(Init)]).Dispose());
        using (var session = Session())
        {
            Reject<CryptographicException>(() => session.AcceptAuthentication(Bytes("6982")));
            Reject<ObjectDisposedException>(() => session.ExternalAuthenticateCommand());
        }
        foreach (int changed in new[] { 0, 2, 5, 19, 21, 25, 33, 34 })
        {
            using var session = Session(); session.AcceptAuthentication(Bytes("9000"));
            _ = session.ProtectReadOnly(Bytes("00B0000004"));
            byte[] tampered = Bytes(Reply); tampered[changed] ^= 1;
            Reject<CryptographicException>(() => session.Unprotect(tampered));
            Reject<ObjectDisposedException>(() => session.ExternalAuthenticateCommand());
        }
        using (var session = Session())
        {
            session.AcceptAuthentication(Bytes("9000")); _ = session.ProtectReadOnly(Bytes("00B0000004"));
            // Independently MACed ciphertext for all-zero plaintext: authentication succeeds, ISO padding must fail.
            Reject<CryptographicException>(() => session.Unprotect(Bytes("8711018AB6B3F6DC2D4025B802264C121BBAFF990290008E08BCEEEFA24999AD2E9000")));
        }
        // Status-only replies independently MACed with Node/OpenSSL and this fixture's synthetic keys.
        CheckFailureStatus("990269828E08DEC5ABC577105E986982", 0x6982);
        CheckFailureStatus("990263C28E0896A8D7D01EFCD90F63C2", 0x63C2);
        CheckFailureStatus("990269838E08BF153CD5059DDE4A6983", 0x6983);
        CheckFailureStatus("990263C08E082BAA7AC42244560C63C0", 0x63C0);
        CheckFailureStatus("990263C28E0896A8D7D01EFCD90E63C2", null); // Changed MAC
        CheckFailureStatus("990263C28E0896A8D7D01EFCD90F63C1", null); // Changed outer status
        CheckFailureStatus("63C2", null);
        Console.WriteLine("Independent AES transport checks passed: card/host proofs, command and response MACs, replay/tamper rejection, authentication gating and padding. Synthetic keys only; no native API called.");
    }
    private static void CheckFailureStatus(string reply, ushort? expectedStatus)
    {
        using var session = Session();
        session.AcceptAuthentication(Bytes("9000"));
        _ = session.ProtectReadOnly(Bytes("00B0000004"));
        try
        {
            session.Unprotect(Bytes(reply));
            throw new InvalidOperationException("Expected a failed card response.");
        }
        catch (CryptographicException ex)
        {
            Check((ex as Epass2003CardStatusException)?.StatusWord == expectedStatus,
                "Only matching, authenticated card status words may be reported.");
        }
        Reject<ObjectDisposedException>(() => session.ProtectReadOnly(Bytes("00B0000004")));
    }
    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name + " was not raised.");
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
