using System.Runtime.InteropServices;

namespace BetterMoldSign.Core;

public sealed record SmartCardReaderInfo(string ReaderName, bool Present, string AtrHex, uint EventCounter = 0);
public sealed record SmartCardDiscoveryResult(IReadOnlyList<SmartCardReaderInfo> Readers, IReadOnlyList<string> Errors);

public static class SmartCardDiscovery
{
    private const int NoReaders = unchecked((int)0x8010002E);

    public static SmartCardDiscoveryResult Discover()
    {
        if (!OperatingSystem.IsWindows()) return new([], ["Smart-card reader discovery requires Windows."]);
        try
        {
            int status = SCardEstablishContext(0, 0, 0, out nint context);
            if (status != 0) return Error(status);
            try
            {
                uint count = 0;
                status = SCardListReaders(context, 0, null, ref count);
                if (status == NoReaders || status == 0 && count == 0) return new([], []);
                if (status != 0) return Error(status);
                if (count > 65536) return new([], ["Smart-card reader list exceeds the supported size."]);
                var buffer = new char[count];
                status = SCardListReaders(context, 0, buffer, ref count);
                if (status == NoReaders) return new([], []);
                if (status != 0) return Error(status);
                List<string> names;
                try { names = ParseReaderNames(buffer, count); }
                catch (ArgumentException) { return new([], ["Smart-card reader list is malformed or too large."]); }
                if (names.Count == 0) return new([], []);
                var states = names.Select(name => new ReaderState { ReaderName = name, UserData = 0, CurrentState = 0, EventState = 0, AtrLength = 0, Atr = new byte[36] }).ToArray();
                status = SCardGetStatusChange(context, 0, states, (uint)states.Length);
                if (status != 0) return Error(status);
                var readers = new List<SmartCardReaderInfo>();
                var errors = new List<string>();
                foreach (var state in states)
                {
                    try { readers.Add(DescribeReader(state.ReaderName, state.EventState, state.Atr, state.AtrLength)); }
                    catch (ArgumentException) { readers.Add(new(state.ReaderName, false, "")); errors.Add("Smart-card service returned an invalid ATR length."); }
                }
                return new(readers, errors);
            }
            finally { _ = SCardReleaseContext(context); }
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException)
        {
            return new([], [$"Windows smart-card discovery is unavailable ({error.GetType().Name})."]);
        }
    }

    private static SmartCardDiscoveryResult Error(int status) => new([], [$"Windows smart-card discovery failed (0x{unchecked((uint)status):X8})."]);

    private static List<string> ParseReaderNames(char[] buffer, uint count)
    {
        if (count == 0 || count > 65536 || count > buffer.Length) throw new ArgumentException("Invalid reader-list length.");
        int length = (int)count;
        var names = new List<string>();
        for (int offset = 0; offset < length;)
        {
            int end = Array.IndexOf(buffer, '\0', offset, length - offset);
            if (end < 0) throw new ArgumentException("Missing reader-list terminator.");
            if (end == offset)
            {
                if (buffer.AsSpan(offset, length - offset).IndexOfAnyExcept('\0') >= 0) throw new ArgumentException("Data follows the reader-list terminator.");
                return names;
            }
            names.Add(new string(buffer, offset, end - offset));
            if (names.Count > 64) throw new ArgumentException("Too many smart-card readers.");
            offset = end + 1;
        }
        throw new ArgumentException("Missing final reader-list terminator.");
    }

    private static SmartCardReaderInfo DescribeReader(string name, uint state, byte[] atr, uint count)
    {
        if (count > 36 || count > atr.Length) throw new ArgumentException("Invalid ATR length.");
        // Presence is hardware inventory only; unavailable/empty states override the present bits.
        bool present = (state & 0x1D) == 0 && (state & 0x20) != 0;
        return new(name, present, present ? Convert.ToHexString(atr.AsSpan(0, (int)count)) : "", state >> 16);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ReaderState
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string ReaderName;
        public nint UserData;
        public uint CurrentState;
        public uint EventState;
        public uint AtrLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 36)] public byte[] Atr;
    }

    [DllImport("winscard.dll", ExactSpelling = true)]
    private static extern int SCardEstablishContext(uint scope, nint reserved1, nint reserved2, out nint context);
    [DllImport("winscard.dll", ExactSpelling = true)]
    private static extern int SCardReleaseContext(nint context);
    [DllImport("winscard.dll", EntryPoint = "SCardListReadersW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SCardListReaders(nint context, nint groups, [Out] char[]? readers, ref uint count);
    [DllImport("winscard.dll", EntryPoint = "SCardGetStatusChangeW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SCardGetStatusChange(nint context, uint timeout, [In, Out] ReaderState[] states, uint count);
}
