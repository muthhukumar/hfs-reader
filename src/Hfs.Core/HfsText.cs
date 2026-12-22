using System.Globalization;
using System.Text;

namespace Hfs.Core;

/// <summary>Filename rules: Apple's case folding and ordering, its decomposition variant, and Windows-safe names.</summary>
public static class HfsText
{
    public const int MaxNameLength = 255;
    private static readonly char[] Fold = BuildFold();

    // Differences from identity in Apple's published HFS+ case-folding table (TN1150).
    // A fold to zero marks a character ignored in comparisons; NUL folds to U+FFFF.
    private static char[] BuildFold()
    {
        var t = new char[65536];
        for (int i = 0; i < t.Length; i++) t[i] = (char)i;
        void R(int a, int b, int d) { for (int c = a; c <= b; c++) t[c] = (char)(c + d); }
        void Each(int d, params int[] cs) { foreach (int c in cs) t[c] = (char)(c + d); }
        void Step(int a, int b) { for (int c = a; c <= b; c += 2) t[c] = (char)(c + 1); }
        t[0] = '\uFFFF';
        R(0x41, 0x5A, 32); Each(32, 0xC6, 0xD0, 0xD8, 0xDE);
        Each(1, 0x110, 0x126, 0x132, 0x13F, 0x141, 0x14A, 0x152, 0x166, 0x182, 0x184, 0x187, 0x18B, 0x191, 0x198,
            0x1A2, 0x1A4, 0x1A7, 0x1AC, 0x1B3, 0x1B5, 0x1B8, 0x1BC, 0x1C5, 0x1C8, 0x1CB, 0x1E4, 0x1F2);
        Each(2, 0x1C4, 0x1C7, 0x1CA, 0x1F1);
        t[0x181] = '\u0253'; t[0x186] = '\u0254'; t[0x189] = '\u0256'; t[0x18A] = '\u0257'; t[0x18E] = '\u01DD';
        t[0x18F] = '\u0259'; t[0x190] = '\u025B'; t[0x193] = '\u0260'; t[0x194] = '\u0263'; t[0x196] = '\u0269';
        t[0x197] = '\u0268'; t[0x19C] = '\u026F'; t[0x19D] = '\u0272'; t[0x19F] = '\u0275'; t[0x1A9] = '\u0283';
        t[0x1AE] = '\u0288'; t[0x1B1] = '\u028A'; t[0x1B2] = '\u028B'; t[0x1B7] = '\u0292';
        R(0x391, 0x3A1, 32); R(0x3A3, 0x3A9, 32); Step(0x3E2, 0x3EE);
        Each(80, 0x402, 0x404, 0x405, 0x406, 0x408, 0x409, 0x40A, 0x40B, 0x40F);
        R(0x410, 0x418, 32); R(0x41A, 0x42F, 32);
        Step(0x460, 0x474); Step(0x478, 0x480); Step(0x490, 0x4BE); Each(1, 0x4C3, 0x4C7, 0x4CB);
        R(0x531, 0x556, 48); R(0x10A0, 0x10C5, 48);
        for (int c = 0x200C; c <= 0x200F; c++) t[c] = '\0';
        for (int c = 0x202A; c <= 0x202E; c++) t[c] = '\0';
        for (int c = 0x206A; c <= 0x206F; c++) t[c] = '\0';
        R(0x2160, 0x216F, 16); t[0xFEFF] = '\0'; R(0xFF21, 0xFF3A, 32);
        return t;
    }

    public static char FoldChar(char c) => Fold[c];

    /// <summary>Case-insensitive order over big-endian UTF-16, exactly as macOS orders catalog names.</summary>
    public static int CompareFolded(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int i = 0, j = 0;
        while (true)
        {
            int c = 0, d = 0;
            while (i < a.Length && c == 0) { c = Fold[a[i] << 8 | a[i + 1]]; i += 2; }
            while (j < b.Length && d == 0) { d = Fold[b[j] << 8 | b[j + 1]]; j += 2; }
            if (c != d) return c < d ? -1 : 1;
            if (c == 0) return 0;
        }
    }

    public static int CompareBinary(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) => a.SequenceCompareTo(b);

    // Apple's decomposition leaves these ranges alone, and predates later Unicode additions.
    private static bool Decomposes(int cp) => cp >= 0xC0
        && cp is not (>= 0x1B00 and <= 0x1BFF) and not (>= 0x2000 and <= 0x2FFF)
        && cp is not (>= 0xF900 and <= 0xFAFF) and not (>= 0x10000 and <= 0x1D15D) and not (>= 0x1D1C1 and <= 0x10FFFF);

    /// <summary>Converts a name to the decomposed form HFS+ stores.</summary>
    public static string ToDisk(string name)
    {
        var sb = new StringBuilder(name.Length + 8);
        var run = new StringBuilder();
        foreach (Rune r in name.EnumerateRunes())
        {
            // Combining marks travel with their base so canonical ordering is applied across the run.
            if (Decomposes(r.Value) || r.Value < 0xC0) run.Append(r.ToString());
            else { Flush(); sb.Append(r.ToString()); }
        }
        Flush();
        return sb.ToString();
        void Flush() { if (run.Length > 0) { sb.Append(run.ToString().Normalize(NormalizationForm.FormD)); run.Clear(); } }
    }

    /// <summary>Converts an on-disk name to the composed form Windows programs expect. Never throws.</summary>
    public static string ToDisplay(string disk)
    {
        try { return disk.Normalize(NormalizationForm.FormC); } catch (ArgumentException) { return disk; }
    }

    public static string? ValidateNewName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Enter a name.";
        if (name is "." or "..") return "That name is reserved.";
        if (name.Contains(':')) return "Names on a Mac drive can't contain a colon.";
        if (name.Contains('\0')) return "That name contains an invalid character.";
        foreach (Rune r in name.EnumerateRunes()) if (r == Rune.ReplacementChar && !name.Contains('\uFFFD')) return "That name contains an invalid character.";
        if (ToDisk(name).Length > MaxNameLength) return "That name is too long. The limit is 255 characters.";
        return null;
    }

    /// <summary>Makes a Mac name usable as a Windows filename.</summary>
    public static string ToWindowsName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (char c in ToDisplay(name)) sb.Append(c < 32 || "<>:\"/\\|?*".Contains(c) ? '_' : c);
        string s = sb.ToString().TrimEnd(' ', '.');
        if (s.Length == 0) s = "_";
        string stem = s.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && (char.IsAsciiDigit(stem[3]) || stem[3] is '¹' or '²' or '³'))) s = "_" + s;
        if (s.Length > 240) { string ext = Path.GetExtension(s); if (ext.Length > 20) ext = ""; s = s[..(240 - ext.Length)].TrimEnd() + ext; }
        return s;
    }
}
