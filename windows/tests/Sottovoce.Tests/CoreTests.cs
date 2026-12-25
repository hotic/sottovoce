using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Sottovoce.Core;

namespace Sottovoce.Tests;

public sealed class CoreTests
{
    [Fact]
    public void PunctuationModesMatchSwiftBehavior()
    {
        Assert.Equal("你好世界。", Punctuation.Apply("你好世界。", PunctuationMode.Smart));
        Assert.Equal("你好世界", Punctuation.Apply("你好世界。！？", PunctuationMode.DropTrailing));
        Assert.Equal("你好世界。", Punctuation.Apply("你好世界", PunctuationMode.Full));
        Assert.Equal("Hello world.", Punctuation.Apply("Hello world", PunctuationMode.Full));
        Assert.Equal("don't stop now", Punctuation.Apply("don't, stop! now?", PunctuationMode.Spaces));
    }

    [Fact]
    public void WavEncoderEmitsValid16kMonoPcm16Header()
    {
        short[] pcm = [0, 16384, -16384, 32767];
        byte[] wav = WavEncoder.EncodePcm16(pcm);

        Assert.Equal(44 + pcm.Length * 2, wav.Length);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));
        Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(20, 2)));
        Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(22, 2)));
        Assert.Equal(16000, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(24, 4)));
        Assert.Equal(16, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(34, 2)));
        Assert.Equal(pcm.Length * 2, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(40, 4)));
        Assert.Equal(16384, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(46, 2)));
    }

    [Fact]
    public void ResampleToMono16kDownsamplesStereo48k()
    {
        // 48 kHz stereo for 0.1 s = 4800 frames -> 1600 mono frames at 16 kHz.
        float[] stereo = new float[4800 * 2];
        for (int i = 0; i < 4800; i++)
        {
            stereo[i * 2] = 0.5f;
            stereo[i * 2 + 1] = 0.5f;
        }
        short[] mono = WavEncoder.ResampleToMono16k(stereo, 48000, 2);
        Assert.Equal(1600, mono.Length);
        Assert.InRange(mono[800], (short)16000, (short)16600);
    }

    [Fact]
    public void VadChunkerEmitsSegmentAfterSpeechAndPause()
    {
        var vad = new VadChunker();
        short[] speech = new short[1600]; // 100 ms loud
        Array.Fill(speech, (short)4000);
        short[] silence = new short[1600]; // 100 ms silent

        byte[]? emitted = null;
        for (int i = 0; i < 22; i++)
        {
            Assert.Null(vad.Append(speech, enableVad: true, out _, out _));
        }
        for (int i = 0; i < 8 && emitted == null; i++)
        {
            emitted = vad.Append(silence, enableVad: true, out _, out _);
        }
        Assert.NotNull(emitted);
        Assert.True(vad.HadBackgroundSegments);

        StopCaptureResult stop = vad.Finish();
        Assert.True(stop.TotalSeconds >= 2.8);
        Assert.True(stop.FullWav.Length > 44);
    }

    [Fact]
    public void PreferencesIsolatesPolishJsonInRemoteMode()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "sottovoce-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var prefs = new Preferences
            {
                Connection = ConnectionMode.Remote,
                RemoteUrl = "100.64.0.10:8008",
                RemoteToken = "secret-token",
                SmartSummaryEnabled = true,
                SmartSummaryMode = PolishMode.Local,
                SmartSummaryUrl = "https://api.example.com/v1",
                SmartSummaryModel = "fast-model",
            };
            prefs.Save(tmp);

            Assert.Equal("http://100.64.0.10:8008", prefs.EffectiveServerUrl);
            Assert.Equal("secret-token", prefs.EffectiveToken);
            // Remote mode must never overwrite local server's polish.json.
            Assert.False(File.Exists(Preferences.PolishConfigPath(tmp)));

            prefs.Connection = ConnectionMode.Local;
            prefs.Save(tmp);
            Assert.True(File.Exists(Preferences.PolishConfigPath(tmp)));
            using var doc = JsonDocument.Parse(File.ReadAllText(Preferences.PolishConfigPath(tmp)));
            Assert.True(doc.RootElement.GetProperty("enabled").GetBoolean());
            Assert.Equal("fast-model", doc.RootElement.GetProperty("model").GetString());

            var reloaded = Preferences.Load(tmp);
            Assert.Equal(ConnectionMode.Local, reloaded.Connection);
            Assert.Equal(TriggerKeyOption.RightCtrl, reloaded.TriggerKey);
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void DictationHelpersFilterNoiseAndJoinSegments()
    {
        Assert.True(DictationHelpers.IsNoiseHallucination("Yeah."));
        Assert.True(DictationHelpers.IsNoiseHallucination("The"));
        Assert.False(DictationHelpers.IsNoiseHallucination("你好"));
        Assert.False(DictationHelpers.IsNoiseHallucination("hello world"));

        Assert.Equal("你好世界", DictationHelpers.JoinSegments(["你好", "世界"]));
        Assert.Equal("hello world", DictationHelpers.JoinSegments(["hello", "world"]));
        Assert.Equal("测试API接口", DictationHelpers.JoinSegments(["测试", "API", "接口"]));

        Assert.Equal("hello world", DictationHelpers.FormatLivePreview("  hello\r\n\tworld  ", maxColumns: 20));
        string trimmed = DictationHelpers.FormatLivePreview("一二三四五六七八九十", maxColumns: 10);
        Assert.StartsWith("…", trimmed);
        Assert.EndsWith("七八九十", trimmed);
    }

    [Fact]
    public void TranscriberAndPolisherUrlHelpersHandlePrivateHosts()
    {
        string cgnatHost = string.Join('.', 100, 64, 0, 10);
        string lanHost = string.Join('.', 10, 0, 0, 5);
        Assert.True(Transcriber.IsPrivateHost("127.0.0.1"));
        Assert.True(Transcriber.IsPrivateHost("my-mac.local"));
        Assert.True(Transcriber.IsPrivateHost(cgnatHost));
        Assert.True(Transcriber.IsPrivateHost(lanHost));
        Assert.False(Transcriber.IsPrivateHost("api.openai.com"));

        Assert.True(TextPolisher.TryBuildChatEndpoint($"{lanHost}:8000", out Uri? lanUri));
        Assert.Equal($"http://{lanHost}:8000/v1/chat/completions", lanUri!.ToString());

        Assert.True(TextPolisher.TryBuildChatEndpoint("api.openai.com/v1", out Uri? cloudUri));
        Assert.Equal("https://api.openai.com/v1/chat/completions", cloudUri!.ToString());

        Assert.Equal("Cleaned text.", TextPolisher.CleanOutput("<think>hmm</think>\n<transcript>Cleaned text.</transcript>"));
    }

    [Fact]
    public void PolishBudgetScalesWithUtf8LengthAndCaps()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(2000), TextPolisher.ComputePolishBudget("hello world"));
        Assert.Equal(TimeSpan.FromMilliseconds(650), TextPolisher.ComputeFastBudget("hello world"));
        Assert.Equal(TimeSpan.FromMilliseconds(2000), TextPolisher.ComputePolishBudget(new string('a', 200)));
        Assert.Equal(TimeSpan.FromMilliseconds(2000), TextPolisher.ComputePolishBudget("   " + new string('a', 200) + "   "));

        string longEn = new('a', 900);
        string longZh = new('你', 300);
        Assert.Equal(TimeSpan.FromMilliseconds(5500), TextPolisher.ComputePolishBudget(longEn));
        Assert.Equal(TimeSpan.FromMilliseconds(5500), TextPolisher.ComputePolishBudget(longZh));
        Assert.Equal(TimeSpan.FromMilliseconds(2050), TextPolisher.ComputeFastBudget(longEn));

        string huge = new('a', 10000);
        Assert.Equal(TimeSpan.FromMilliseconds(10000), TextPolisher.ComputePolishBudget(huge));
        Assert.Equal(TimeSpan.FromMilliseconds(2500), TextPolisher.ComputeFastBudget(huge));
    }
}
