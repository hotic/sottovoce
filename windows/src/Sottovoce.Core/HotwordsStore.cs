namespace Sottovoce.Core;

/// <summary>
/// Reads and writes the local server's global `hotwords.txt` (`%APPDATA%\Sottovoce\hotwords.txt`).
/// Only editable in Local mode; in Remote mode hotwords belong to the remote server.
/// </summary>
public static class HotwordsStore
{
    public static string FilePath(string? configDir = null) =>
        Path.Combine(configDir ?? Preferences.DefaultConfigDir(), "hotwords.txt");

    public static string Load(string? configDir = null)
    {
        string path = FilePath(configDir);
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }

    public static void Save(string content, string? configDir = null)
    {
        string dir = configDir ?? Preferences.DefaultConfigDir();
        Directory.CreateDirectory(dir);
        Preferences.AtomicWrite(FilePath(dir), content);
    }
}

/// <summary>
/// Pure-logic dictation helpers shared by the Windows UI controller and unit tests.
/// </summary>
public static class DictationHelpers
{
    /// <summary>
    /// Filter single-word ASCII SenseVoice hallucinations on background noise ("Yeah.", "The.", "Oh."),
    /// matching `Controller.isNoiseHallucination` in Swift.
    /// </summary>
    public static bool IsNoiseHallucination(string text)
    {
        string trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            return true;
        }
        bool allAscii = true;
        int words = 0;
        bool inWord = false;
        foreach (char ch in trimmed)
        {
            if (ch > 0x7F)
            {
                allAscii = false;
            }
            bool isWordChar = char.IsLetterOrDigit(ch);
            if (isWordChar && !inWord)
            {
                words++;
                inWord = true;
            }
            else if (!isWordChar)
            {
                inWord = false;
            }
        }
        return allAscii && words <= 1;
    }

    /// <summary>
    /// Join incrementally transcribed segments cleanly: insert a space only between ASCII boundaries
    /// so Chinese prose stays seamless while English sentences do not glue together.
    /// </summary>
    public static string JoinSegments(IEnumerable<string> parts)
    {
        string acc = "";
        foreach (string raw in parts)
        {
            string s = raw.Trim();
            if (s.Length == 0)
            {
                continue;
            }
            if (acc.Length > 0 && acc[^1] <= 0x7F && s[0] <= 0x7F)
            {
                acc += " ";
            }
            acc += s;
        }
        return acc;
    }

    /// <summary>
    /// Asymptotic continuous progress bar fraction shared across transcription and smart summary handoff.
    /// </summary>
    public static double ProgressFraction(DateTimeOffset started, double expectedSeconds, double from, double ceiling, DateTimeOffset now)
    {
        double dt = Math.Max(0, (now - started).TotalSeconds);
        double rate = ceiling < 0.7 ? 2.7 : 2.4;
        return from + (ceiling - from) * (1.0 - Math.Exp(-rate * dt / Math.Max(expectedSeconds, 0.1)));
    }
}
