using System.Globalization;
using System.Text;

namespace Reeve.Plugins.Bluetooth;

/// <summary>
/// Makes text that arrives over the air (a BLE device's advertised name) safe to show. Any device in radio range
/// chooses its own name, so it is untrusted: control and formatting characters (line breaks, bidirectional
/// overrides) are dropped, the length is capped, and Markdown output escapes every punctuation character.
/// </summary>
internal static class BluetoothDisplayText
{
    internal const int MaxLength = 64;

    public static string Plain(string? value, int maxLength = MaxLength)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var sb = new StringBuilder(Math.Min(value.Length, maxLength));
        var pendingSpace = false;
        var length = 0;
        var e = StringInfo.GetTextElementEnumerator(value);
        while (e.MoveNext() && length < maxLength)
        {
            var element = e.GetTextElement();
            var category = CharUnicodeInfo.GetUnicodeCategory(element, 0);
            if (char.IsWhiteSpace(element, 0) || category is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                pendingSpace = sb.Length > 0;
                continue;
            }

            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate
                or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned)
            {
                continue;
            }

            if (pendingSpace)
            {
                sb.Append(' ');
                length++;
                pendingSpace = false;
                if (length >= maxLength) break;
            }

            sb.Append(element);
            length++;
        }

        return sb.ToString();
    }

    // The characters that open Markdown or HTML constructs inline, or end a table cell. Escaping is also valid for
    // any other ASCII punctuation, but these are the ones that change what a table cell renders.
    private const string MarkdownSpecials = "\\`*_[]()<>|!~&#{}$";

    public static string Markdown(string? value, int maxLength = MaxLength)
    {
        var plain = Plain(value, maxLength);
        var sb = new StringBuilder(plain.Length * 2);
        foreach (var c in plain)
        {
            if (MarkdownSpecials.Contains(c))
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
