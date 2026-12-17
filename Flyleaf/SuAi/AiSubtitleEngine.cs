using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Whisper.net;

namespace Flyleaf.SuAi;

/// <summary>AI 자막 한 줄</summary>
public sealed record AiCue(TimeSpan Start, TimeSpan End, string Text);

/// <summary>
/// 일본어 AI 자막 엔진. anime-whisper(일본어 연기·성인 음성에 특화된 Whisper) + Silero 음성 구간 검출.
/// 말소리 구간만 잘라 하나씩 받아쓴다 (이 모델은 시각 정보를 배우지 않아서, 시각은 구간 검출이 정함).
/// 그래픽카드(Vulkan)가 있으면 그걸로, 없으면 CPU로 돈다.
/// </summary>
public sealed class AiSubtitleEngine : IDisposable
{
    public static string ModelDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SuPlayer", "AI");
    public static string WhisperModelPath => Path.Combine(ModelDir, "ggml-anime-whisper.bin");
    public static string VadModelPath => Path.Combine(ModelDir, "ggml-silero-v5.1.2.bin");

    // anime-whisper (MIT, litagin) 를 whisper.cpp 형식으로 바꾼 것 · 원본 정밀도(가장 좋은 품질)
    const string WhisperUrl = "https://huggingface.co/Aratako/anime-whisper-ggml/resolve/main/ggml-anime-whisper.bin";
    const string VadUrl = "https://huggingface.co/ggml-org/whisper-vad/resolve/main/ggml-silero-v5.1.2.bin";

    public static bool ModelsReady => File.Exists(WhisperModelPath) && File.Exists(VadModelPath);

    /// <summary>처음 쓸 때 모델을 내려받는다 (약 1.5GB, 한 번만)</summary>
    public static async Task EnsureModelsAsync(Action<string>? status, CancellationToken ct)
    {
        Directory.CreateDirectory(ModelDir);
        await DownloadAsync(VadUrl, VadModelPath, "음성 구간 모델", status, ct);
        await DownloadAsync(WhisperUrl, WhisperModelPath, "AI 자막 모델", status, ct);
    }

    internal static async Task DownloadAsync(string url, string path, string label, Action<string>? status, CancellationToken ct)
    {
        if (File.Exists(path)) return;
        var part = path + ".part";
        using var http = new HttpClient { Timeout = TimeSpan.FromHours(2) };
        using var res = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        res.EnsureSuccessStatusCode();
        long total = res.Content.Headers.ContentLength ?? 0;
        await using (var src = await res.Content.ReadAsStreamAsync(ct))
        await using (var dst = File.Create(part))
        {
            var buf = new byte[1 << 20];
            long done = 0; int lastPct = -1;
            int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                done += n;
                int pct = total > 0 ? (int)(done * 100 / total) : -1;
                if (pct != lastPct) { lastPct = pct; status?.Invoke(total > 0 ? $"{label} 받는 중 {pct}% ({done / 1048576} / {total / 1048576} MB)" : $"{label} 받는 중 {done / 1048576} MB"); }
            }
        }
        File.Move(part, path, true);
    }

    readonly WhisperFactory factory;
    readonly WhisperProcessor whisper, whisperBeam;
    readonly WhisperVadFactory vadFactory;
    readonly WhisperVadProcessor vad;

    AiSubtitleEngine()
    {
        factory = WhisperFactory.FromPath(WhisperModelPath, new WhisperFactoryOptions { UseGpu = true, UseFlashAttention = true });
        // 이 모델은 초기 프롬프트를 넣으면 품질이 크게 떨어진다 → 프롬프트·앞 문맥 없이
        whisper = factory.CreateBuilder()
            .WithLanguage("ja")
            .WithNoContext()
            .WithSingleSegment()
            .WithTemperature(0f)
            .Build();
        DisableTimestamps(whisper);
        // 정밀 모드: 후보 5개를 놓고 비교 (잘못 듣거나 지어내는 말이 줄어듦, 2~3배 느리지만 재생보다 훨씬 빠름)
        whisperBeam = factory.CreateBuilder()
            .WithLanguage("ja")
            .WithNoContext()
            .WithSingleSegment()
            .WithTemperature(0f)
            .WithBeamSearchSamplingStrategy(b => b.WithBeamSize(5))
            .Build();
        DisableTimestamps(whisperBeam);
        vadFactory = WhisperVadFactory.FromPath(VadModelPath);
        vad = vadFactory.CreateBuilder()
            .WithThreshold(0.45f)
            .WithMinSpeechDuration(TimeSpan.FromMilliseconds(200))
            .WithMinSilenceDuration(TimeSpan.FromMilliseconds(350))
            .WithMaxSpeechDuration(TimeSpan.FromSeconds(12))
            .WithSpeechPadding(TimeSpan.FromMilliseconds(150))
            .Build();
    }

    public static AiSubtitleEngine Create() => new();

    /// <summary>
    /// anime-whisper 는 시각 토큰 없이(no_timestamps) 학습돼서, 시각 모드로 돌리면 첫 글자가 깨진다 ("S", "Sexfont" 등).
    /// Whisper.net 1.9 은 이 설정을 밖으로 안 내줘서 내부 값을 직접 켠다.
    /// </summary>
    internal static void DisableTimestamps(WhisperProcessor p)
    {
        var field = typeof(WhisperProcessor).GetField("whisperParams", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        if (field?.GetValue(p) is not { } boxed) return;
        boxed.GetType().GetField("NoTimestamps")?.SetValue(boxed, (byte)1);
        field.SetValue(p, boxed);
    }

    const int Rate = AudioExtractor.Rate;
    static readonly TimeSpan Block = TimeSpan.FromSeconds(30);
    const double MergeGap = 0.45, MergeMax = 9.0;

    // 말이 없는 곳에서 Whisper 계열이 지어내곤 하는 문장
    static readonly string[] Hallucinations = ["ご視聴ありがとうございました", "チャンネル登録"];

    /// <summary>
    /// path 의 from ~ to(없으면 끝) 구간을 받아써서 한 줄씩 onCue 로 넘긴다. onProgress 는 어디까지 했는지.
    /// </summary>
    public async Task TranscribeAsync(string path, TimeSpan from, TimeSpan? to, Action<AiCue> onCue, Action<TimeSpan>? onProgress, CancellationToken ct)
    {
        using var audio = AudioExtractor.Open(path);
        audio.Seek(from);
        var buf = new List<float>(Rate * 60);
        var bufStart = from;
        bool started = false, end = false;

        while (!end)
        {
            ct.ThrowIfCancellationRequested();
            if (audio.NextBlock(Block, out var blockStart, out var samples))
            {
                if (!started) { bufStart = blockStart; started = true; }
                buf.AddRange(samples);
            }
            else end = true;
            if (to is { } stop && bufStart + TimeSpan.FromSeconds(buf.Count / (double)Rate) >= stop) end = true;
            if (buf.Count == 0) continue;

            var all = buf.ToArray();
            double bufLen = all.Length / (double)Rate;
            int consumed = all.Length;
            foreach (var (s, e) in Merge(vad.DetectSpeech(all)))
            {
                // 덩어리 끝에 걸친 말은 다음 덩어리와 이어서 받아쓴다
                if (!end && e > bufLen - 1.0) { consumed = (int)(s * Rate); break; }
                int a = Math.Max(0, (int)((s - 0.1) * Rate)), b = Math.Min(all.Length, (int)((e + 0.2) * Rate));
                if (b - a < Rate / 5) continue;
                var text = await Recognize(all.AsMemory(a, b - a), ct);
                if (text.Length > 0) onCue(new AiCue(bufStart + TimeSpan.FromSeconds(s), bufStart + TimeSpan.FromSeconds(e), text));
            }
            // 말이 너무 길게 이어져도 버퍼가 끝없이 커지지 않게
            if (consumed == 0 && bufLen > 45) consumed = all.Length - Rate * 15;
            buf.RemoveRange(0, consumed);
            bufStart += TimeSpan.FromSeconds(consumed / (double)Rate);
            onProgress?.Invoke(bufStart);
        }
        onProgress?.Invoke(to ?? audio.Duration);
    }

    /// <summary>가까운 말소리 구간을 묶는다 (짧은 조각마다 따로 하면 느리고 문장이 끊김)</summary>
    static IEnumerable<(double S, double E)> Merge(IReadOnlyList<VadSegmentData> segs)
    {
        double? s = null, e = null;
        foreach (var seg in segs)
        {
            double ss = seg.Start.TotalSeconds, ee = seg.End.TotalSeconds;
            if (s == null) { s = ss; e = ee; continue; }
            if (ss - e!.Value <= MergeGap && ee - s.Value <= MergeMax) { e = ee; continue; }
            yield return (s.Value, e.Value);
            s = ss; e = ee;
        }
        if (s != null) yield return (s.Value, e!.Value);
    }

    async Task<string> Recognize(ReadOnlyMemory<float> samples, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var processor = GpuLoad.Busy ? whisper : whisperBeam;   // 게임 중엔 빠른 모드
        await foreach (var r in processor.ProcessAsync(samples, ct))
            sb.Append(r.Text);
        var text = sb.ToString().Trim();
        foreach (var h in Hallucinations) if (text.Contains(h)) return "";
        if (!text.Any(char.IsLetterOrDigit)) return "";   // "…" 같은 부호만 나온 줄은 안 띄움
        return text;
    }

    public void Dispose()
    {
        vad.Dispose();
        vadFactory.Dispose();
        whisper.Dispose();
        whisperBeam.Dispose();
        factory.Dispose();
    }
}
