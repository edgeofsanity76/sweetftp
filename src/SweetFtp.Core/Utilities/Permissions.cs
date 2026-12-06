namespace SweetFtp.Core.Utilities;

/// <summary>
/// Converts between Unix permission representations. The "octal digits" form is an integer
/// whose decimal digits are the octal permission digits, e.g. 755 (this is what CHMOD expects).
/// </summary>
public static class Permissions
{
    /// <summary>Converts a numeric mode (e.g. 0x1ED == 493) to octal digits (755).</summary>
    public static int ModeToOctalDigits(int mode) => int.Parse(Convert.ToString(mode & 0xFFF, 8), System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Converts octal digits (755) to a numeric mode (493).</summary>
    public static int OctalDigitsToMode(int octalDigits) => Convert.ToInt32(octalDigits.ToString(System.Globalization.CultureInfo.InvariantCulture), 8);

    /// <summary>Parses "rwxr-xr-x" or "drwxr-xr-x" (setuid/sticky letters understood) into a numeric mode.</summary>
    public static int? ParseSymbolic(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        text = text.Trim();
        if (text.Length == 10)
        {
            text = text[1..];
        }

        if (text.Length != 9)
        {
            return null;
        }

        var mode = 0;
        for (var group = 0; group < 3; group++)
        {
            var r = text[group * 3];
            var w = text[(group * 3) + 1];
            var x = text[(group * 3) + 2];
            var shift = (2 - group) * 3;
            if (r == 'r') mode |= 4 << shift;
            else if (r != '-') return null;
            if (w == 'w') mode |= 2 << shift;
            else if (w != '-') return null;

            switch (x)
            {
                case 'x': mode |= 1 << shift; break;
                case '-': break;
                case 's' when group < 2: mode |= (1 << shift) | (group == 0 ? 0x800 : 0x400); break;
                case 'S' when group < 2: mode |= group == 0 ? 0x800 : 0x400; break;
                case 't' when group == 2: mode |= 1 | 0x200; break;
                case 'T' when group == 2: mode |= 0x200; break;
                default: return null;
            }
        }

        return mode;
    }

    /// <summary>Formats a numeric mode as "rwxr-xr-x".</summary>
    public static string ToSymbolic(int mode)
    {
        Span<char> c = stackalloc char[9];
        for (var group = 0; group < 3; group++)
        {
            var shift = (2 - group) * 3;
            c[group * 3] = (mode & (4 << shift)) != 0 ? 'r' : '-';
            c[(group * 3) + 1] = (mode & (2 << shift)) != 0 ? 'w' : '-';
            c[(group * 3) + 2] = (mode & (1 << shift)) != 0 ? 'x' : '-';
        }

        if ((mode & 0x800) != 0) c[2] = c[2] == 'x' ? 's' : 'S';
        if ((mode & 0x400) != 0) c[5] = c[5] == 'x' ? 's' : 'S';
        if ((mode & 0x200) != 0) c[8] = c[8] == 'x' ? 't' : 'T';
        return new string(c);
    }
}
