using System.Text;

namespace Sottovoce.Core;

/// <summary>
/// Applies the punctuation setting to transcription results, matching macOS `Punctuation.swift`.
/// </summary>
public static class Punctuation
{
    private static readonly HashSet<char> Trailing = new("。．.！!？?，,、；;：:…");
    private static readonly HashSet<char> Terminal = new("。．.！!？?…");

    public static string Apply(string raw, PunctuationMode mode)
    {
        string text = raw.Trim();
        if (text.Length == 0)
        {
            return text;
        }

        return mode switch
        {
            PunctuationMode.Smart => text,
            PunctuationMode.Full => Terminal.Contains(text[^1]) ? text : text + (IsMostlyLatin(text) ? "." : "。"),
            PunctuationMode.DropTrailing => DropTrailing(text),
            PunctuationMode.Spaces => ReplaceWithSpaces(text),
            _ => text,
        };
    }

    private static string DropTrailing(string text)
    {
        int end = text.Length;
        while (end > 0 && Trailing.Contains(text[end - 1]))
        {
            end--;
        }
        return text[..end];
    }

    private static string ReplaceWithSpaces(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool lastWasSpace = true;
        foreach (char ch in text)
        {
            bool isSpaceOrPunct = char.IsWhiteSpace(ch) || (ch != '\'' && char.IsPunctuation(ch));
            if (isSpaceOrPunct)
            {
                if (!lastWasSpace)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                lastWasSpace = false;
            }
        }
        if (sb.Length > 0 && sb[^1] == ' ')
        {
            sb.Length--;
        }
        return sb.ToString();
    }

    private static bool IsMostlyLatin(string text)
    {
        int letters = 0;
        int latin = 0;
        foreach (char ch in text)
        {
            if (char.IsLetter(ch))
            {
                letters++;
                if (ch <= 0x7F)
                {
                    latin++;
                }
            }
        }
        return letters > 0 && latin * 2 > letters;
    }
}
