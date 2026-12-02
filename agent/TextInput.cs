namespace Kraft;

/// Platform-independent text helpers for background input (unit-tested).
static class TextInput
{
    /// Splits text for "set_value with notification": head via WM_SETTEXT, tail as WM_CHAR keystroke(s).
    /// tail is the last character (both halves of a surrogate pair), or null when the text is empty or ends with a
    /// control character (then the whole text goes via WM_SETTEXT).
    public static (string head, string tail) SplitLast(string text)
    {
        if (string.IsNullOrEmpty(text)) return (text ?? "", null);
        int n = text.Length >= 2 && char.IsLowSurrogate(text[^1]) && char.IsHighSurrogate(text[^2]) ? 2 : 1;
        if (n == 1 && char.IsControl(text[^1])) return (text, null);
        return (text[..^n], text[^n..]);
    }

    /// UTF-16 units to send as WM_CHAR for typed text: line breaks (\r\n, \n, \r) become one '\r' (Enter in an edit control).
    public static List<char> Chars(string text)
    {
        var l = new List<char>(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') continue;
            l.Add(c == '\n' ? '\r' : c);
        }
        return l;
    }
}
