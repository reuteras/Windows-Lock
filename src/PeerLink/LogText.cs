using System.Globalization;
using System.Text;

namespace PeerLink;

/// <summary>Text for the agent's log. Mirrors FileLog.oneLine in MacBook-lock.</summary>
public static class LogText
{
    /// <summary>
    /// The message on one line: line breaks and other control characters are written as escapes.
    /// Messages include text from the network, such as the Mac's name from pairing, which must not be
    /// able to add lines that look like the agent's own. Tabs and all printable characters are kept.
    /// </summary>
    public static string OneLine(string message)
    {
        StringBuilder? result = null;
        var index = 0;
        foreach (var rune in message.EnumerateRunes())
        {
            var escape = rune.Value switch
            {
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => null,
                _ => Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control
                    or UnicodeCategory.LineSeparator
                    or UnicodeCategory.ParagraphSeparator
                    ? $"\\u{{{rune.Value.ToString("x", CultureInfo.InvariantCulture)}}}"
                    : null,
            };
            if (escape is not null)
            {
                result ??= new StringBuilder(message, 0, index, message.Length + 16);
                result.Append(escape);
            }
            else
            {
                result?.Append(rune.ToString());
            }
            index += rune.Utf16SequenceLength;
        }
        return result?.ToString() ?? message;
    }
}
