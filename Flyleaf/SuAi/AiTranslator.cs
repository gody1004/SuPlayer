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

    // 게임 중(그래픽 메모리 부족)에 쓰는 작은 모델: Gemma 3 4B (2.5GB). 12B 는 게임과 같이 돌면 한 줄에 10초씩 걸려 자막이 일본어로 밀림
    public static string SmallModelFile = "google_gemma-3-4b-it-Q4_K_M.gguf";
    public static string SmallModelUrl = "https://huggingface.co/bartowski/google_gemma-3-4b-it-GGUF/resolve/main/google_gemma-3-4b-it-Q4_K_M.gguf";
    public static string SmallModelPath => Path.Combine(AiSubtitleEngine.ModelDir, SmallModelFile);
    public static bool SmallModelReady => File.Exists(SmallModelPath);

    /// <summary>작은 모델로 돌고 있는지 (게임 중)</summary>
    public bool IsSmall { get; }

    const string Instructions =
        "너는 일본 성인 영상(AV) 전문 자막 번역가다. 일본어 대사를 한국어 자막으로 옮긴다.\n" +
        "- 자연스러운 한국어 구어체로, 실제 한국 사람이 그 상황에서 할 법한 말로 옮긴다. 직역투 금지.\n" +
        "- 성적인 표현도 순화·검열하지 말고 원문 수위와 뉘앙스 그대로 옮긴다.\n" +
        "- 신음·감탄사·숨소리는 한국어 자막에서 쓰는 소리로 바꾼다 (예: あっ→앗, んっ→흣, はぁ→하아, イク→가버려).\n" +
        "- 성기·성행위 말은 한국 성인 자막에서 쓰는 말로 (예: おまんこ→보지, ちんぽ/おちんちん→자지, 気持ちいい→기분 좋아/좋아).\n" +
        "- 신체 부위는 원문 그대로 정확히: お尻→엉덩이, お尻の穴→엉덩이 구멍, 胸/おっぱい→가슴, 乳首→젖꼭지, 口→입, 指→손가락. おまんこ가 아닌 말을 보지로 바꾸지 말 것.\n" +
        "- 말줄임표(…)와 물음표는 살린다. 설명·주석·따옴표·일본어 원문 없이 번역문 한 줄만 쓴다.";

    readonly LLamaWeights weights;
    readonly ModelParams parameters;
    readonly StatelessExecutor executor;
    readonly bool isQwen3;

    AiTranslator(string path)
    {
        IsSmall = path == SmallModelPath;
        parameters = new ModelParams(path)
        {
            ContextSize = 3072,    // 지시문 + 앞 10줄 + 8줄 + 뒤 15줄
            GpuLayerCount = 999,   // 전부 그래픽카드에
            BatchSize = 512,
        };
        weights = LLamaWeights.LoadFromFile(parameters);
        executor = new StatelessExecutor(weights, parameters);
        isQwen3 = path.Contains("Qwen3", StringComparison.OrdinalIgnoreCase);
    }

    public static AiTranslator Create() => new(ModelPath);
    public static AiTranslator CreateSmall() => new(SmallModelPath);

    public static Task EnsureSmallModelAsync(Action<string>? status, CancellationToken ct)
        => AiSubtitleEngine.DownloadAsync(SmallModelUrl, SmallModelPath, "게임 중 번역 모델", status, ct);

    public static Task EnsureModelAsync(Action<string>? status, CancellationToken ct)
        => AiSubtitleEngine.DownloadAsync(ModelUrl, ModelPath, "번역 모델", status, ct);

    /// <summary>번역할 때 같이 보여 주는 것들</summary>
    public sealed record Context(
        IReadOnlyList<(string Ja, string Ko)> Before,   // 바로 앞 대사 (이미 번역됨)
        IReadOnlyList<string> After,                    // 바로 뒤 대사 (일본어, 흐름 파악용)
        string? Names);                                 // 출연자 이름 (파일 이름에서)

    /// <summary>
    /// 여러 줄을 한 번에 옮긴다 (한 줄씩 부르면 매번 준비 시간이 들어 느리고, 흐름도 덜 이어짐).
    /// 번호가 안 맞게 나오면 한 줄씩 다시 한다.
    /// </summary>
    public async Task<string[]> TranslateAsync(IReadOnlyList<string> lines, Context ctx, CancellationToken ct)
    {
        var user = new StringBuilder();
        user.Append(Instructions).Append("\n\n");
        AppendContext(user, ctx, beforeLabel: "[바로 앞 대사 (이미 번역됨, 말투·호칭을 이어 갈 것)]");
        user.Append("[번역할 대사 ").Append(lines.Count).Append("줄]\n");
        for (int i = 0; i < lines.Count; i++) user.Append(i + 1).Append(". ").Append(lines[i]).Append('\n');
        AppendAfter(user, ctx);
        user.Append("\n앞뒤 흐름(누가 누구에게 하는 말인지, 존댓말·반말)을 맞춰서, 같은 번호로 ").Append(lines.Count).Append("줄을 \"번호. 한국어\" 형식으로만 써라.");

        var result = Parse(await RunAsync(user.ToString(), 40 + lines.Sum(l => Math.Max(24, l.Length * 3)), ct), lines.Count);
        if (lines.Count > 1 && result.Any(string.IsNullOrEmpty))
        {
            // 형식이 깨졌으면 빠진 줄만 한 줄씩
            for (int i = 0; i < lines.Count; i++)
                if (string.IsNullOrEmpty(result[i])) result[i] = (await TranslateAsync(new[] { lines[i] }, ctx, ct))[0];
        }
        return result;
    }

    /// <summary>
    /// 먼저 만든 번역을 앞뒤 문맥을 보고 한 번 더 다듬는다 (오역·어색한 직역·남은 일본어·앞뒤 안 맞는 호칭).
    /// 형식이 깨지면 원래 번역을 그대로 둔다.
    /// </summary>
    public async Task<string[]> RefineAsync(IReadOnlyList<(string Ja, string Ko)> lines, Context ctx, CancellationToken ct)
    {
        var user = new StringBuilder();
        user.Append(Instructions).Append("\n\n");
        AppendContext(user, ctx, beforeLabel: "[바로 앞 대사]");
        user.Append("[검수할 대사 ").Append(lines.Count).Append("줄: 일본어 => 초벌 번역]\n");
        for (int i = 0; i < lines.Count; i++) user.Append(i + 1).Append(". ").Append(lines[i].Ja).Append(" => ").Append(lines[i].Ko).Append('\n');
        AppendAfter(user, ctx);
        user.Append("\n너는 검수자다. 초벌 번역에서 오역, 어색한 직역, 남은 일본어, 앞뒤와 안 맞는 말투·호칭을 고쳐라. ")
            .Append("고칠 게 없으면 초벌 그대로 쓴다. 같은 번호로 ").Append(lines.Count).Append("줄을 \"번호. 한국어\" 형식으로만 써라.");

        var result = Parse(await RunAsync(user.ToString(), 40 + lines.Sum(l => Math.Max(24, l.Ja.Length * 3)), ct), lines.Count);
        return result.Select((r, i) => string.IsNullOrEmpty(r) ? lines[i].Ko : r).ToArray();
    }

    static void AppendContext(StringBuilder user, Context ctx, string beforeLabel)
    {
        if (!string.IsNullOrWhiteSpace(ctx.Names))
            user.Append("[영상 정보 (출연자 이름이 들어 있을 수 있음. 대사에 그 이름이 소리로 나올 때만 이 한글 표기를 쓰고, 대사에 없는 이름을 넣거나 다른 이름을 이걸로 바꾸지 말 것)]\n").Append(ctx.Names).Append("\n\n");
        if (ctx.Before.Count > 0)
        {
            user.Append(beforeLabel).Append('\n');
            foreach (var (j, k) in ctx.Before) user.Append(j).Append(" => ").Append(k).Append('\n');
            user.Append('\n');
        }
    }

    static void AppendAfter(StringBuilder user, Context ctx)
    {
        if (ctx.After.Count == 0) return;
        user.Append("\n[바로 뒤에 나올 대사 (참고만, 번역하지 말 것)]\n");
        foreach (var j in ctx.After) user.Append(j).Append('\n');
    }

    async Task<string> RunAsync(string userText, int maxTokens, CancellationToken ct)
    {
        var template = new LLamaTemplate(weights) { AddAssistant = true };
        template.Add("user", isQwen3 ? userText + " /no_think" : userText);
        var prompt = Encoding.UTF8.GetString(template.Apply());
        if (isQwen3) prompt += "<think>\n\n</think>\n\n";   // 생각 단계 건너뜀

        var inference = new InferenceParams
        {
            MaxTokens = maxTokens,
            AntiPrompts = ["<|im_end|>", "<end_of_turn>"],
            SamplingPipeline = new GreedySamplingPipeline(),   // 번역은 제일 그럴듯한 말 하나면 충분
        };
        var sb = new StringBuilder();
        await foreach (var piece in executor.InferAsync(prompt, inference, ct)) sb.Append(piece);
        return Clean(sb.ToString());
    }

    static string[] Parse(string output, int count)
    {
        var result = new string?[count];
        foreach (var raw in output.Split('\n'))
        {
            var m = Regex.Match(raw.Trim(), @"^(\d+)\s*[.)．:]\s*(.*)$");
            if (!m.Success || !int.TryParse(m.Groups[1].Value, out int n) || n < 1 || n > count) continue;
            result[n - 1] ??= Tidy(m.Groups[2].Value);
        }
        return result.Select(r => r ?? "").ToArray();
    }
    static string Tidy(string s)
    {
        s = s.Trim().Trim('"', '“', '”', '「', '」');
        int arrow = s.LastIndexOf("=>", StringComparison.Ordinal);
        if (arrow >= 0) s = s[(arrow + 2)..].Trim();
        // 다듬기에서 "초벌 → 1. 고친 문장" 처럼 나오면 고친 쪽만
        var fixedPart = Regex.Match(s, @"→\s*\d+\s*[.)．:]\s*(.+)$");
        if (fixedPart.Success) s = fixedPart.Groups[1].Value.Trim();
        else if (s.StartsWith("→")) s = s[1..].Trim();
        s = Regex.Replace(s, @"^(한국어|번역|수정|검수|초벌)\s*[:：]\s*", "");   // "한국어: …" 같은 머리말
        s = s.Replace('ー', '-').Replace('～', '~');   // 장음 부호는 한국어 자막식으로
        // 한국어 사이에 남은 일본어 꼬리(…만나요ね, 근데なのに)는 지움
        if (Regex.IsMatch(s, @"\p{IsHangulSyllables}"))
            s = Regex.Replace(Regex.Replace(s, @"[\p{IsHiragana}\p{IsKatakana}]+", ""), @"\s{2,}", " ").Trim();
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
