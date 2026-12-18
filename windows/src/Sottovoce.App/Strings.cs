using System.Globalization;
using Sottovoce.Core;

namespace Sottovoce.App;

/// <summary>
/// Lightweight English / Simplified Chinese localization matching macOS `Localizable.strings`.
/// </summary>
internal static class Strings
{
    public static bool IsChinese { get; } =
        CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    public static string T(string en, string zh) => IsChinese ? zh : en;

    public static string TriggerName(TriggerKeyOption key) => key switch
    {
        TriggerKeyOption.RightCtrl => T("Right Ctrl", "右 Ctrl"),
        TriggerKeyOption.RightAlt => T("Right Alt", "右 Alt"),
        TriggerKeyOption.RightShift => T("Right Shift", "右 Shift"),
        TriggerKeyOption.CtrlWin => "Ctrl + Win",
        TriggerKeyOption.F13 => "F13",
        _ => T("Right Ctrl", "右 Ctrl"),
    };

    public static string PunctuationName(PunctuationMode mode) => mode switch
    {
        PunctuationMode.Smart => T("Smart punctuation", "智能标点"),
        PunctuationMode.Full => T("Add full punctuation", "添加完整标点"),
        PunctuationMode.DropTrailing => T("Drop trailing punctuation", "省略句末标点"),
        PunctuationMode.Spaces => T("Spaces instead of punctuation", "空格代替标点"),
        _ => T("Drop trailing punctuation", "省略句末标点"),
    };

    public static string ModelTitle(string repo) => repo switch
    {
        SpeechModels.Qwen17B => T("Qwen3-ASR 1.7B, most accurate (4.7 GB)", "Qwen3-ASR 1.7B，最准（4.7 GB）"),
        _ => T("Qwen3-ASR 0.6B, lighter & faster on CPU (1.9 GB)", "Qwen3-ASR 0.6B，更轻更快（1.9 GB）"),
    };
}
