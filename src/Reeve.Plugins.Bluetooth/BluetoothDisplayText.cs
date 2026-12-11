using System.Globalization;
using System.Text;

namespace Reeve.Plugins.Bluetooth;

/// <summary>
/// Makes text that arrives over the air (a BLE device's advertised name) safe to show. Any device in radio range
/// chooses its own name, so it is untrusted: control, formatting and other invisible code points (line breaks,
/// bidirectional overrides, tag characters) are dropped, the length is capped in code points, and Markdown output
/// escapes every ASCII punctuation character, which also keeps GFM from autolinking a URL or an e-mail address.
/// </summary>
internal static class BluetoothDisplayText
{
    internal const int MaxLength = 64;

    public static string Plain(string? value, int maxLength = MaxLength)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var sb = new StringBuilder(Math.Min(value.Length, maxLength * 2));
        var pendingSpace = false;
        var length = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (length >= maxLength)
                break;

            var category = Rune.GetUnicodeCategory(rune);
            if (IsSeparator(rune, category))
            {
                pendingSpace = sb.Length > 0;
                continue;
            }

            if (IsInvisible(category))
                continue;

            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
                if (++length >= maxLength)
                    break;
            }

            sb.Append(rune);
            length++;
        }

        return sb.ToString();
    }

    private static bool IsSeparator(Rune rune, UnicodeCategory category) =>
        Rune.IsWhiteSpace(rune) || category is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    private static bool IsInvisible(UnicodeCategory category) =>
        category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate
            or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned;

    public static string Markdown(string? value, int maxLength = MaxLength)
    {
        var plain = Plain(value, maxLength);
        var sb = new StringBuilder(plain.Length * 2);
        foreach (var c in plain)
        {
            if (c < 0x80 && (char.IsPunctuation(c) || char.IsSymbol(c)))
                sb.Append('\\');
            sb.Append(c);
        }

        return sb.ToString();
    }

    public static string MarkdownCode(string? value, int maxLength = MaxLength)
    {
        var plain = Plain(value, maxLength).Replace("`", string.Empty).Replace("|", string.Empty);
        return plain.Length == 0 ? string.Empty : $"`{plain}`";
    }
}
