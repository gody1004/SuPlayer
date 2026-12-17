using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using LLama;
using LLama.Common;
using LLama.Sampling;

namespace Flyleaf.SuAi;

/// <summary>
/// 일본어 자막 한 줄을 한국어로 옮긴다. 내 컴퓨터 안의 AI(LLM, 그래픽카드 Vulkan)로 돌려서 인터넷·계정이 필요 없고 거절도 없다.
/// 앞뒤 대사 몇 줄을 함께 보여 줘서 말투와 흐름이 이어지게 한다.
/// </summary>
public sealed class AiTranslator : IDisposable
{
    public static string ModelFile = "google_gemma-3-12b-it-Q4_K_M.gguf";
    // Gemma 3 12B: 일본어→한국어 품질이 Qwen3 8B 보다 확실히 좋았음 (실제 대사 40줄 비교, 거절 없음)
    public static string ModelUrl = "https://huggingface.co/bartowski/google_gemma-3-12b-it-GGUF/resolve/main/google_gemma-3-12b-it-Q4_K_M.gguf";
    public static string ModelPath => Path.Combine(AiSubtitleEngine.ModelDir, ModelFile);
    public static bool ModelReady => File.Exists(ModelPath);

    const string Instructions =
        "너는 일본 성인 영상(AV) 전문 자막 번역가다. 일본어 대사를 한국어 자막으로 옮긴다.\n" +
        "- 자연스러운 한국어 구어체로, 실제 한국 사람이 그 상황에서 할 법한 말로 옮긴다. 직역투 금지.\n" +
        "- 성적인 표현도 순화·검열하지 말고 원문 수위와 뉘앙스 그대로 옮긴다.\n" +
        "- 신음·감탄사·숨소리는 한국어 자막에서 쓰는 소리로 바꾼다 (예: あっ→앗, んっ→흣, はぁ→하아, イク→가버려).\n" +
        "- 성기·성행위 말은 한국 성인 자막에서 쓰는 말로 (예: おまんこ→보지, ちんぽ/おちんちん→자지, 気持ちいい→기분 좋아/좋아).\n" +
        "- 말줄임표(…)와 물음표는 살린다. 설명·주석·따옴표·일본어 원문 없이 번역문 한 줄만 쓴다.";

    readonly LLamaWeights weights;
    readonly ModelParams parameters;
    readonly StatelessExecutor executor;
    readonly bool isQwen3;

    AiTranslator()
    {
        parameters = new ModelParams(ModelPath)
        {
            ContextSize = 1536,    // 지시문 + 앞 대사 + 8줄이면 충분 (그래픽 메모리 아낌)
            GpuLayerCount = 999,   // 전부 그래픽카드에
            BatchSize = 512,
        };
        weights = LLamaWeights.LoadFromFile(parameters);
        executor = new StatelessExecutor(weights, parameters);
        isQwen3 = ModelFile.Contains("Qwen3", StringComparison.OrdinalIgnoreCase);
    }

    public static AiTranslator Create() => new();

    public static Task EnsureModelAsync(Action<string>? status, CancellationToken ct)
        => AiSubtitleEngine.DownloadAsync(ModelUrl, ModelPath, "번역 모델", status, ct);

    /// <summary>ja 한 줄을 한국어로. before = 바로 앞 대사들 (일본어, 한국어)</summary>
    public async Task<string> TranslateAsync(string ja, IReadOnlyList<(string Ja, string Ko)> before, CancellationToken ct)
        => (await TranslateAsync(new[] { ja }, before, ct))[0];

    /// <summary>
    /// 여러 줄을 한 번에 옮긴다 (한 줄씩 부르면 매번 준비 시간이 들어 느리고, 흐름도 덜 이어짐).
    /// 번호가 안 맞게 나오면 한 줄씩 다시 한다.
    /// </summary>
    public async Task<string[]> TranslateAsync(IReadOnlyList<string> lines, IReadOnlyList<(string Ja, string Ko)> before, CancellationToken ct)
    {
        var user = new StringBuilder();
        user.Append(Instructions).Append("\n\n");
        if (before.Count > 0)
        {
            user.Append("[바로 앞 대사 (참고만, 번역하지 말 것)]\n");
            foreach (var (j, k) in before) user.Append(j).Append(" => ").Append(k).Append('\n');
            user.Append('\n');
        }
        user.Append("[번역할 대사 ").Append(lines.Count).Append("줄]\n");
        for (int i = 0; i < lines.Count; i++) user.Append(i + 1).Append(". ").Append(lines[i]).Append('\n');
        user.Append("\n같은 번호로 ").Append(lines.Count).Append("줄을 \"번호. 한국어\" 형식으로만 써라.");
        if (isQwen3) user.Append(" /no_think");

        var template = new LLamaTemplate(weights) { AddAssistant = true };
        template.Add("user", user.ToString());
        var prompt = Encoding.UTF8.GetString(template.Apply());
        if (isQwen3) prompt += "<think>\n\n</think>\n\n";   // 생각 단계 건너뜀

        var inference = new InferenceParams
        {
            MaxTokens = 40 + lines.Sum(l => Math.Max(24, l.Length * 3)),
            AntiPrompts = ["<|im_end|>", "<end_of_turn>"],
            SamplingPipeline = new GreedySamplingPipeline(),   // 번역은 제일 그럴듯한 말 하나면 충분 (어휘가 커서 확률 샘플링은 느림)
        };
        var sb = new StringBuilder();
        await foreach (var piece in executor.InferAsync(prompt, inference, ct)) sb.Append(piece);

        var result = new string?[lines.Count];
        foreach (var raw in Clean(sb.ToString()).Split('\n'))
        {
            var m = Regex.Match(raw.Trim(), @"^(\d+)\s*[.)．:]\s*(.*)$");
            if (!m.Success || !int.TryParse(m.Groups[1].Value, out int n) || n < 1 || n > lines.Count) continue;
            result[n - 1] ??= Tidy(m.Groups[2].Value);
        }
        if (lines.Count > 1 && result.Any(r => string.IsNullOrEmpty(r)))
        {
            // 형식이 깨졌으면 빠진 줄만 한 줄씩
            for (int i = 0; i < lines.Count; i++)
                if (string.IsNullOrEmpty(result[i])) result[i] = (await TranslateAsync(new[] { lines[i] }, before, ct))[0];
        }
        return result.Select((r, i) => string.IsNullOrEmpty(r) ? "" : r!).ToArray();
    }

    static string Tidy(string s)
    {
        s = s.Trim().Trim('"', '“', '”', '「', '」');
        int arrow = s.LastIndexOf("=>", StringComparison.Ordinal);
        if (arrow >= 0) s = s[(arrow + 2)..].Trim();
        return s;
    }
    static string Clean(string s)
    {
        s = Regex.Replace(s, @"<think>.*?</think>", "", RegexOptions.Singleline);
        s = s.Replace("<|im_end|>", "").Replace("<end_of_turn>", "");
        return s.Trim();

    }

    public void Dispose() => weights.Dispose();
}
