using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Flyleaf.SuAi;

/// <summary>
/// 영상 하나의 AI 자막. 보는 위치부터 앞쪽으로 만들어 가고, 끝까지 가면 처음부터 남은 곳을 채운다.
/// 멀리 건너뛰면 그 위치부터 다시 만든다. 만든 자막은 캐시에 저장해서 다음에 열면 바로 쓴다.
/// </summary>
public sealed class AiSubtitleSession : IDisposable
{
    public string Input { get; }
    public TimeSpan Duration { get; }
    public bool Done { get; private set; }

    /// <summary>진행 안내 (다른 스레드에서 불림)</summary>
    event Action<string>? status;
    public event Action<string>? Status { add => status += value; remove => status -= value; }

    /// <summary>진행 기록 (%LOCALAPPDATA%\SuPlayer\AI\ai.log) — 문제 생겼을 때 볼 수 있게</summary>
    public static void Log(string line)
    {
        try
        {
            Directory.CreateDirectory(AiSubtitleEngine.ModelDir);
            var path = Path.Combine(AiSubtitleEngine.ModelDir, "ai.log");
            if (File.Exists(path) && new FileInfo(path).Length > 1_000_000) File.Delete(path);
            File.AppendAllText(path, $"{DateTime.Now:MM-dd HH:mm:ss} {line}\r\n");
        }
        catch { }
    }

    void Report(string message) { Log(Path.GetFileName(Input) + ": " + message); status?.Invoke(message); }

    readonly object gate = new();
    readonly List<AiCue> cues = new();                         // 시작 시각 순
    readonly List<(TimeSpan A, TimeSpan B)> covered = new();   // 만든 구간 (겹치지 않게 합쳐 둠)
    readonly Dictionary<long, string> korean = new();          // 시작 시각(Ticks) → 한국어 번역
    readonly HashSet<long> refined = new();                    // 한 번 더 다듬은 줄
    TimeSpan lastPosition;
    Task? translateWorker;

    /// <summary>창이 트레이로 숨어 있음: 보는 위치와 상관없이 끝까지 만든다</summary>
    public bool Background { get => background; set => background = value; }
    volatile bool background;

    /// <summary>게임을 하면서 보는 중일 때만 보는 위치 조금 앞까지로 제한 (그래픽카드를 나눠 쓰려고). 그 밖에는 끝까지 쭉 만든다.</summary>
    bool NearOnly => GpuLoad.Busy && !background;

    /// <summary>창을 띄워 이 영상을 재생하며 보는 중. 이때는 다른 영상이 돌고 있어도 자막을 계속 만든다</summary>
    public bool Watching { get => watching; set => watching = value; }
    volatile bool watching;

    /// <summary>다른 프로그램에서 영상을 보는 중이라 모델을 내리고 쉬는 중</summary>
    public bool Paused => paused;
    volatile bool paused;
    volatile CancellationTokenSource pauseCts = new();

    /// <summary>
    /// 트레이에서 만들 때는 받아쓰기를 먼저 다 하고 번역한다. 두 모델이 같이 올라가지 않아 그래픽 메모리가 넘치지 않고,
    /// 번역도 여러 줄씩 모아서 하게 된다 (1줄이나 8줄이나 걸리는 시간이 비슷함). 받아쓰기가 실패했으면 된 데까지 번역.
    /// </summary>
    bool TranscribeFirst => background && !Done && !transcribeFailed;
    volatile bool transcribeFailed;
    readonly CancellationTokenSource life = new();

    static AiTranslator? translator;
    static Task? smallDownload;

    /// <summary>
    /// 게임 중이면 작은 모델(4B), 아니면 큰 모델(12B). 둘을 같이 올리면 그래픽 메모리가 더 모자라서 하나만 올린다.
    /// 작은 모델이 아직 없으면 뒤에서 받고, 받는 동안은 큰 모델로.
    /// </summary>
    async Task EnsureTranslatorAsync(bool busy, CancellationToken ct)
    {
        if (busy && !AiTranslator.SmallModelReady && smallDownload == null)
            smallDownload = Task.Run(async () =>
            {
                try { await AiTranslator.EnsureSmallModelAsync(s => Report("AI 자막: " + s), CancellationToken.None); }
                catch (Exception e) { Log(e.ToString()); smallDownload = null; }
            });
        bool wantSmall = busy && AiTranslator.SmallModelReady;
        if (!wantSmall && !AiTranslator.ModelReady)
        {
            Report("AI 자막: 처음 한 번 번역 모델을 받아요 (약 7GB)");
            await AiTranslator.EnsureModelAsync(s => Report("AI 자막: " + s), ct);
        }
        if (translator != null && translator.IsSmall != wantSmall) { var old = translator; translator = null; old.Dispose(); }
        if (translator == null)
        {
            Report(wantSmall ? "AI 자막: 게임 중이라 가벼운 번역 모델로 바꾸는 중…" : "AI 자막: 번역 모델 불러오는 중…");
            var w = System.Diagnostics.Stopwatch.StartNew();
            translator = await Task.Run(() => wantSmall ? AiTranslator.CreateSmall() : AiTranslator.Create(), ct);
            Log($"번역 모델 {(wantSmall ? "4B" : "12B")} 불러옴 {w.Elapsed.TotalSeconds:0.0}초");
        }
    }
    static readonly SemaphoreSlim translatorGate = new(1, 1);

    /// <summary>다 만들었으면 번역 모델(약 7GB)을 내려서 그래픽 메모리를 돌려준다</summary>
    static async Task ReleaseTranslatorAsync(CancellationToken ct)
    {
        await translatorGate.WaitAsync(ct);
        try { var old = translator; translator = null; old?.Dispose(); }
        finally { translatorGate.Release(); }
    }

    /// <summary>받아쓰기·번역·다듬기까지 모두 끝남</summary>
    public bool Finished { get { lock (gate) return Done && cues.All(c => korean.ContainsKey(c.Start.Ticks) && refined.Contains(c.Start.Ticks)); } }

    CancellationTokenSource? cts;
    Task? worker;
    TimeSpan workFrom, frontier;
    DateTime lastSave = DateTime.UtcNow, retryAfter;
    bool disposed;

    // 엔진(모델)은 무거워서 하나만 띄워 두고 여러 영상이 차례로 쓴다
    static AiSubtitleEngine? engine;
    static readonly SemaphoreSlim engineGate = new(1, 1);

    /// <summary>
    /// 엔진을 정리한다 (engineGate 안에서 부름). 먼저 떼어 내서, 정리하다 실패해도 반쯤 닫힌 엔진을 다음 영상이 다시 쓰지 않게 한다.
    /// </summary>
    static async Task ReleaseEngineAsync()
    {
        if (engine is not { } old) return;
        engine = null;
        try { await old.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30)); }
        catch (Exception e) { Log("받아쓰기 엔진 정리 실패: " + e); }
    }

    public AiSubtitleSession(string input, TimeSpan duration)
    {
        Input = input;
        Duration = duration;
        Load();
    }

    // ───────── 보여 주기 ─────────

    /// <summary>t 에 띄울 자막 (없으면 null)</summary>
    public string? TextAt(TimeSpan t)
    {
        lock (gate)
        {
            int lo = 0, hi = cues.Count - 1, found = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (cues[mid].Start <= t) { found = mid; lo = mid + 1; } else hi = mid - 1;
            }
            if (found < 0) return null;
            var c = cues[found];
            // 짧은 말도 읽을 수 있게 조금 더 띄워 둔다 (다음 줄이 나오기 전까지)
            var until = c.End + TimeSpan.FromMilliseconds(700);
            if (found + 1 < cues.Count && cues[found + 1].Start < until) until = cues[found + 1].Start;
            if (t > until) return null;
            // 번역이 아직이면 일본어 원문을 잠깐 보여 주고, 번역되면 한국어로 바뀜
            return korean.TryGetValue(c.Start.Ticks, out var ko) && ko.Length > 0 ? ko : c.Text;
        }
    }

    /// <summary>만든 비율 (0~1)</summary>
    public double Progress
    {
        get
        {
            if (Duration <= TimeSpan.Zero) return Done ? 1 : 0;
            lock (gate) return Math.Min(1, covered.Sum(c => (c.B - c.A).TotalSeconds) / Duration.TotalSeconds);
        }
    }

    public int CueCount { get { lock (gate) return cues.Count; } }
    public int TranslatedCount { get { lock (gate) return korean.Count; } }

    // ───────── 만들기 ─────────

    /// <summary>재생 위치를 알려 준다. 만드는 곳과 멀리 떨어졌으면 그 위치부터 다시 만든다.</summary>
    public void EnsureWorking(TimeSpan position)
    {
        if (disposed) return;
        lastPosition = position;
        // 모델을 내려받는 중에는 멈추지 않음 (멈추면 처음부터 다시 받아야 함)
        bool hold = OtherVideo.Playing && !watching && AiSubtitleEngine.ModelsReady;
        if (hold && !paused) Pause();
        else if (!hold && paused) Resume();
        translateWorker ??= Task.Run(() => TranslateLoop(life.Token));
        if (Done || paused) return;
        bool running = worker is { IsCompleted: false };
        if (running)
        {
            var (from, front) = (workFrom, frontier);
            if (position >= from - TimeSpan.FromSeconds(3) && position <= front + TimeSpan.FromSeconds(120)) return;
            if (IsCovered(position)) return;   // 이미 만든 곳을 보는 중이면 하던 것 계속
        }
        else if (DateTime.UtcNow < retryAfter) return;   // 실패했으면 잠시 쉬었다가
        Restart(position);
    }

    /// <summary>하던 일을 멈추고 모델을 모두 내려서 그래픽 메모리를 비운다. 만든 데까지는 저장돼 있어서 이어서 할 수 있다.</summary>
    void Pause()
    {
        paused = true;
        pauseCts.Cancel();
        cts?.Cancel();
        if (!Finished) Report("AI 자막: 다른 영상을 보는 동안 쉬어요");
        var running = worker;
        Task.Run(async () =>
        {
            try
            {
                if (running != null) try { await running; } catch { }
                await engineGate.WaitAsync();
                try { if (paused) await ReleaseEngineAsync(); }
                finally { engineGate.Release(); }
                await translatorGate.WaitAsync();
                try { if (paused) { var old = translator; translator = null; old?.Dispose(); } }
                finally { translatorGate.Release(); }
            }
            catch (Exception e) { Log(e.ToString()); }
        });
    }

    void Resume()
    {
        pauseCts = new CancellationTokenSource();
        paused = false;
        if (!Finished) Report("AI 자막: 이어서 만들어요");
    }

    void Restart(TimeSpan position)
    {
        cts?.Cancel();
        var previous = worker;
        var token = (cts = new CancellationTokenSource()).Token;
        workFrom = frontier = position;
        worker = Task.Run(async () =>
        {
            if (previous != null) try { await previous; } catch { }
            await Run(position, token);
        });
    }

    async Task Run(TimeSpan position, CancellationToken ct)
    {
        try
        {
            await engineGate.WaitAsync(ct);
            try
            {
                if (!AiSubtitleEngine.ModelsReady)
                {
                    Report("AI 자막: 처음 한 번 모델을 받아요 (약 1.5GB)");
                    await AiSubtitleEngine.EnsureModelsAsync(s => Report("AI 자막: " + s), ct);
                }
                if (engine == null)
                {
                    Report("AI 자막: 모델 불러오는 중…");
                    engine = await Task.Run(AiSubtitleEngine.Create, ct);
                }
                Report("AI 자막 만드는 중…");

                var pos = position;
                while (NextGap(pos) is { } gap)
                {
                    ct.ThrowIfCancellationRequested();
                    workFrom = frontier = gap.A;
                    var start = gap.A;
                    await engine.TranscribeAsync(Input, gap.A, gap.B, AddCue, p =>
                    {
                        frontier = p;
                        transcribeFailed = false;
                        // 받아쓰기는 번역보다 훨씬 빠르다. 보는 위치 뒤로 번역 안 된 줄이 쌓이면 그래픽카드를 번역에 양보
                        // 게임하면서 보는 중이면 보는 위치보다 3분 넘게 앞섰을 때 쉼
                        // 게임 중엔 그래픽카드가 모자라서, 보는 위치보다 30초 넘게 앞섰고 번역 안 된 줄이 6줄 넘으면 번역이 따라올 때까지 쉼
                        // 받아쓰기부터 다 하는 중(트레이)이면 번역을 기다리지 않음
                        while (!ct.IsCancellationRequested && !TranscribeFirst &&
                               (UntranslatedAhead() > 36 || (NearOnly && p > lastPosition + LookAhead) ||
                                (GpuLoad.Busy && p > lastPosition + TimeSpan.FromSeconds(30) && UntranslatedAhead() > 6)))
                            Thread.Sleep(250);
                        MarkCovered(start, p < gap.B ? p : gap.B);
                        if (DateTime.UtcNow - lastSave > TimeSpan.FromSeconds(20)) Save();
                    }, ct);
                    MarkCovered(gap.A, gap.B);
                    pos = gap.B;
                }
                Done = true;
                Save();
                // 받아쓰기가 끝났으면 그래픽 메모리를 번역에 양보
                await ReleaseEngineAsync();
            }
            finally { engineGate.Release(); }
        }
        catch (OperationCanceledException) { Save(); }
        catch (Exception e)
        {
            retryAfter = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            transcribeFailed = true;
            Save();
            Log(e.ToString()); Report("AI 자막을 만들 수 없어요: " + e.Message);
        }
    }

    // ───────── 번역 ─────────

    /// <summary>받아쓴 일본어 줄을 보는 위치에 가까운 것부터 한국어로 옮긴다</summary>
    async Task TranslateLoop(CancellationToken ct)
    {
        bool announced = false;
        // 번역 모델은 무거워서(7GB) 불러오는 데 시간이 걸린다. 첫 줄을 기다리지 말고 영상 열자마자 미리 불러 둠
        try
        {
            if (!Finished && !paused && !TranscribeFirst)   // 이미 다 만든 영상이면 무거운 모델을 부를 필요 없음
            {
            await translatorGate.WaitAsync(ct);
            try
            {
                if (AiTranslator.ModelReady || AiTranslator.SmallModelReady) { await EnsureTranslatorAsync(GpuLoad.Busy, ct); Report("AI 자막: 번역 준비 끝"); }
            }
            finally { translatorGate.Release(); }
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception e) { Log(e.ToString()); }
        while (!ct.IsCancellationRequested)
        {
            var pause = pauseCts.Token;
            try
            {
                if ((paused && !Finished) || TranscribeFirst)
                {
                    if (!paused && translator != null) await ReleaseTranslatorAsync(ct);   // 받아쓰기에 그래픽 메모리를 양보
                    await Task.Delay(300, ct);
                    continue;
                }
                bool busy = GpuLoad.Busy;   // 게임 중이면 문맥을 줄이고 다듬기는 쉼
                int beforeN = busy ? 3 : 10, afterN = busy ? 5 : 15;
                List<AiCue> batch; AiTranslator.Context context; bool refine = false, allDone;
                lock (gate)
                {
                    var pos = lastPosition - TimeSpan.FromSeconds(5);
                    var end = NearOnly ? lastPosition + LookAhead : TimeSpan.MaxValue;
                    // 신음·숨소리만 있는 줄은 번역 AI 없이 바로 한글 소리로
                    foreach (var c in cues)
                        if (!korean.ContainsKey(c.Start.Ticks) && Interjection.TryConvert(c.Text, out var sound))
                        { korean[c.Start.Ticks] = sound; refined.Add(c.Start.Ticks); }
                    var pending = cues.Where(c => !korean.ContainsKey(c.Start.Ticks)).ToList();
                    // 게임 중엔 다듬기를 안 하니 번역만 끝나도 다 된 것으로 봄
                    allDone = pending.Count == 0 && (busy || cues.All(c => refined.Contains(c.Start.Ticks)));
                    // 1) 아직 번역 안 된 줄 (보는 위치에서 가까운 것부터 8줄)
                    var next = pending.FirstOrDefault(c => c.Start >= pos && c.Start <= end)
                        ?? (NearOnly ? null : pending.FirstOrDefault());   // 앞쪽이 끝났으면 지나온 빈 곳도 채움
                    batch = next == null ? new() : TakeBatch(pending.Where(c => c.Start >= next.Start));
                    // 2) 다 번역돼 있으면, 뒤 문맥까지 갖춰진 줄을 한 번 더 다듬기
                    if (batch.Count == 0 && !busy)
                    {
                        var todo = TakeBatch(cues.Where(c => c.Start >= pos && c.Start <= end && korean.ContainsKey(c.Start.Ticks) && !refined.Contains(c.Start.Ticks)));
                        if (todo.Count == 0) todo = TakeBatch(cues.Where(c => korean.ContainsKey(c.Start.Ticks) && !refined.Contains(c.Start.Ticks)));
                        if (todo.Count > 0)
                        {
                            int lastIdx = cues.IndexOf(todo[^1]);
                            bool contextReady = Done || cues.Count - 1 - lastIdx >= 5;   // 뒤 대사가 아직 없으면 기다림
                            if (contextReady) { batch = todo; refine = true; }
                        }
                    }
                    if (batch.Count > 0)
                    {
                        var first = batch[0].Start; var last = batch[^1].Start;
                        var before = cues.Where(c => c.Start < first && korean.ContainsKey(c.Start.Ticks)).TakeLast(beforeN)
                            .Select(c => (c.Text, korean[c.Start.Ticks])).ToList();
                        var after = cues.Where(c => c.Start > last).Take(afterN).Select(c => c.Text).ToList();
                        context = new AiTranslator.Context(before, after, Names);
                    }
                    else context = new AiTranslator.Context([], [], Names);
                }
                if (batch.Count == 0)
                {
                    if (Done && allDone && !announced)
                    {
                        announced = true;
                        Save();
                        bool saved = WriteSrt();
                        Report($"AI 한글 자막을 다 만들었어요 ({CueCount}줄)" + (saved ? "" : " · 영상 폴더에 SRT를 저장하지 못했어요"));
                        await ReleaseTranslatorAsync(ct);
                    }
                    await Task.Delay(300, ct);
                    continue;
                }
                announced = false;

                string[] ko;
                var watch = System.Diagnostics.Stopwatch.StartNew();
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, pause);
                await translatorGate.WaitAsync(stop.Token);
                try
                {
                    await EnsureTranslatorAsync(busy, ct);
                    stop.Token.ThrowIfCancellationRequested();
                    if (refine)
                    {
                        List<(string, string)> draft;
                        lock (gate) draft = batch.Select(c => (c.Text, korean.GetValueOrDefault(c.Start.Ticks) ?? "")).ToList();
                        ko = await translator!.RefineAsync(draft, context, stop.Token);
                    }
                    else ko = await translator!.TranslateAsync(batch.Select(c => c.Text).ToList(), context, stop.Token);
                    stop.Token.ThrowIfCancellationRequested();   // 도중에 끊긴 번역은 버림
                }
                finally { translatorGate.Release(); }
                Log($@"{(refine ? "다듬기" : "번역")} {batch.Count}줄 {watch.Elapsed.TotalSeconds:0.0}초 (게임 {(busy ? "켜짐" : "꺼짐")}, {batch[0].Start:hh\:mm\:ss}부터, 보는 곳 {lastPosition:hh\:mm\:ss})");
                lock (gate)
                    for (int i = 0; i < batch.Count; i++)
                    {
                        if (!cues.Contains(batch[i])) continue;   // 그새 다시 받아쓴 줄은 건너뜀
                        long key = batch[i].Start.Ticks;
                        if (ko[i].Length > 0) korean[key] = ko[i];
                        else if (!korean.ContainsKey(key)) korean[key] = "";
                        if (refine) refined.Add(key);
                    }
                if (DateTime.UtcNow - lastSave > TimeSpan.FromSeconds(20)) Save();
            }
            catch (OperationCanceledException) when (pause.IsCancellationRequested && !ct.IsCancellationRequested) { Save(); }   // 쉬는 중
            catch (OperationCanceledException) { return; }
            catch (Exception e)
            {
                Log(e.ToString());
                Report("AI 자막을 번역할 수 없어요: " + e.Message);
                try { await Task.Delay(60_000, ct); } catch { return; }
            }
        }
    }

    /// <summary>
    /// 번역에 같이 넘길 출연자·제목 힌트. 품번·날짜·화질 같은 건 빼고 파일 이름과 폴더 이름을 넘긴다.
    /// </summary>
    string Names
    {
        get
        {
            var name = Path.GetFileNameWithoutExtension(Input);
            name = System.Text.RegularExpressions.Regex.Replace(name, @"^[A-Za-z]{2,6}-?\d{2,5}\s*", "");
            name = System.Text.RegularExpressions.Regex.Replace(name, @"\(\d{2}\.\d{2}\.\d{2}\)|\b\d{3,4}[pP]\b|\[[^\]]*\]", "").Trim(' ', ',', '.', '-');
            var folder = Path.GetFileName(Path.GetDirectoryName(Input) ?? "");
            var parts = new List<string>();
            if (name.Length > 0) parts.Add("파일 이름: " + name);
            if (folder.Length > 0 && folder.Length < 40) parts.Add("폴더 이름: " + folder);
            return string.Join("\n", parts);
        }
    }
    void AddCue(AiCue cue)
    {
        lock (gate)
        {
            // 이미 있는 줄과 거의 같은 시각이면 바꿔 끼운다 (구간 경계에서 겹칠 때)
            foreach (var old in cues.Where(c => Math.Abs((c.Start - cue.Start).TotalSeconds) < 0.3)) { korean.Remove(old.Start.Ticks); refined.Remove(old.Start.Ticks); }
            cues.RemoveAll(c => Math.Abs((c.Start - cue.Start).TotalSeconds) < 0.3);
            int i = cues.FindIndex(c => c.Start > cue.Start);
            if (i < 0) cues.Add(cue); else cues.Insert(i, cue);
        }
    }

    /// <summary>보는 위치에서 이만큼 앞까지만 미리 만든다</summary>
    static readonly TimeSpan LookAhead = TimeSpan.FromMinutes(3);

    /// <summary>한 번에 번역할 줄: 짧은 줄(신음·효과음)이 많으면 12줄까지, 길면 글자 수 160자쯤에서 끊음</summary>
    static List<AiCue> TakeBatch(IEnumerable<AiCue> source)
    {
        var batch = new List<AiCue>(); int chars = 0;
        foreach (var c in source)
        {
            if (batch.Count >= 12 || (batch.Count >= 4 && chars + c.Text.Length > 160)) break;
            batch.Add(c); chars += c.Text.Length;
        }
        return batch;
    }

    int UntranslatedAhead()
    {
        lock (gate)
        {
            var pos = lastPosition - TimeSpan.FromSeconds(5);
            return cues.Count(c => c.Start >= pos && !korean.ContainsKey(c.Start.Ticks));
        }
    }

    bool IsCovered(TimeSpan t) { lock (gate) return covered.Any(c => t >= c.A && t < c.B); }

    /// <summary>pos 부터 앞쪽으로 아직 안 만든 첫 구간 (끝까지 없으면 처음부터 다시 찾음)</summary>
    (TimeSpan A, TimeSpan B)? NextGap(TimeSpan pos)
    {
        var end = Duration > TimeSpan.Zero ? Duration : TimeSpan.MaxValue;
        var tail = TimeSpan.FromSeconds(1);
        lock (gate)
        {
            for (int pass = 0; pass < 2; pass++)
            {
                var p = pass == 0 ? pos : TimeSpan.Zero;
                foreach (var c in covered) if (p >= c.A && p < c.B) p = c.B;
                if (p < end - tail)
                {
                    var next = covered.Where(c => c.A > p).Select(c => c.A).DefaultIfEmpty(end).Min();
                    if (next - p > tail) return (p, next);
                }
            }
        }
        return null;
    }

    void MarkCovered(TimeSpan a, TimeSpan b)
    {
        if (b <= a) return;
        lock (gate)
        {
            covered.Add((a, b));
            covered.Sort((x, y) => x.A.CompareTo(y.A));
            var merged = new List<(TimeSpan A, TimeSpan B)>();
            foreach (var c in covered)
            {
                if (merged.Count > 0 && c.A <= merged[^1].B + TimeSpan.FromMilliseconds(50))
                    merged[^1] = (merged[^1].A, c.B > merged[^1].B ? c.B : merged[^1].B);
                else merged.Add(c);
            }
            covered.Clear();
            covered.AddRange(merged);
        }
    }

    // ───────── 저장 ─────────

    static string CacheDir => Path.Combine(AiSubtitleEngine.ModelDir, "subs");

    string CacheKey()
    {
        var fi = new FileInfo(Input);
        var key = Input.ToLowerInvariant() + "|" + (fi.Exists ? fi.Length + "|" + fi.LastWriteTimeUtc.Ticks : "");
        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant();
    }

    string CachePath => Path.Combine(CacheDir, CacheKey() + ".json");
    /// <summary>영상 옆에 같은 이름으로 두는 자막. 다음부터는 이 파일로 연다.</summary>
    public string SrtPath => Path.ChangeExtension(Input, ".srt");
    readonly object srtGate = new();
    bool wroteSrt;

    /// <summary>2 = 소리 크기로도 대사 구간을 찾는 방식 (1.5.4)</summary>
    const int CacheVersion = 2;

    sealed class CacheFile
    {
        public string Input { get; set; } = "";
        public bool Done { get; set; }
        public int Version { get; set; }
        public List<long[]> Covered { get; set; } = new();
        public List<CacheCue> Cues { get; set; } = new();
    }
    sealed class CacheCue { public long S { get; set; } public long E { get; set; } public string T { get; set; } = ""; public string? K { get; set; } public bool R { get; set; } }

    void Load()
    {
        try
        {
            if (!File.Exists(CachePath)) return;
            var c = JsonSerializer.Deserialize<CacheFile>(File.ReadAllText(CachePath));
            if (c == null) return;
            if (c.Version < CacheVersion) return;   // 예전 방식으로 만든 자막(대사가 많이 빠짐)은 새로 만듦
            lock (gate)
            {
                cues.AddRange(c.Cues.Select(x => new AiCue(TimeSpan.FromTicks(x.S), TimeSpan.FromTicks(x.E), x.T)).OrderBy(x => x.Start));
                foreach (var x in c.Cues) { if (!string.IsNullOrEmpty(x.K)) korean[x.S] = x.K; if (x.R) refined.Add(x.S); }
                covered.AddRange(c.Covered.Where(x => x.Length == 2).Select(x => (TimeSpan.FromTicks(x[0]), TimeSpan.FromTicks(x[1]))));
            }
            Done = c.Done;
        }
        catch { }
    }

    void Save()
    {
        lastSave = DateTime.UtcNow;
        try
        {
            CacheFile c;
            lock (gate)
                c = new CacheFile
                {
                    Input = Input, Done = Done, Version = CacheVersion,
                    Covered = covered.Select(x => new[] { x.A.Ticks, x.B.Ticks }).ToList(),
                    Cues = cues.Select(x => new CacheCue { S = x.Start.Ticks, E = x.End.Ticks, T = x.Text, K = korean.GetValueOrDefault(x.Start.Ticks), R = refined.Contains(x.Start.Ticks) }).ToList(),
                };
            Directory.CreateDirectory(CacheDir);
            var tmp = CachePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(c));
            File.Move(tmp, CachePath, true);
        }
        catch { }
    }

    /// <summary>다 만든 자막을 영상 옆에 .srt 로 저장. 이미 다른 자막 파일이 있으면 덮어쓰지 않는다. 저장하지 못하면 false.</summary>
    bool WriteSrt()
    {
        var sb = new StringBuilder();
        lock (gate)
            for (int i = 0; i < cues.Count; i++)
            {
                // 화면에 띄울 때처럼 짧은 말도 읽을 수 있게 조금 더 (다음 줄 전까지)
                var until = cues[i].End + TimeSpan.FromMilliseconds(700);
                if (i + 1 < cues.Count && cues[i + 1].Start < until) until = cues[i + 1].Start;
                var text = korean.GetValueOrDefault(cues[i].Start.Ticks);
                sb.Append(i + 1).Append("\r\n")
                  .Append(Srt(cues[i].Start)).Append(" --> ").Append(Srt(until)).Append("\r\n")
                  .Append(string.IsNullOrEmpty(text) ? cues[i].Text : text).Append("\r\n\r\n");
            }
        var tmp = SrtPath + ".tmp";
        lock (srtGate)
        {
            // 그새 다른 영상으로 넘어갔거나 영상을 옮기고 지웠으면 자막만 남기지 않음
            if (disposed || !File.Exists(Input)) return false;
            if (sb.Length == 0) return true;   // 대사가 없는 영상
            try
            {
                if (File.Exists(SrtPath) && !wroteSrt) return true;
                File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(true));
                File.Move(tmp, SrtPath, true);
                wroteSrt = true;
                return true;
            }
            catch (Exception e)
            {
                Log("SRT 저장 실패: " + e.Message);
                try { File.Delete(tmp); } catch { }
                return false;
            }
        }
        static string Srt(TimeSpan t) => $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00},{t.Milliseconds:000}";
    }

    public void Dispose()
    {
        lock (srtGate) { if (disposed) return; disposed = true; }
        life.Cancel();
        cts?.Cancel();
        Save();
    }
}
