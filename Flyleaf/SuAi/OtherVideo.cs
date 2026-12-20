using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Flyleaf.SuAi;

/// <summary>
/// 다른 프로그램(브라우저의 유튜브 등)이 영상을 재생하는 중인지. 그래픽카드의 영상 풀기(Video Decode) 사용률로 안다.
/// AI 자막이 그래픽 메모리를 다 차지하면 그 영상이 깨지거나 끊기므로, 재생 중에는 자막 작업이 모델을 내리고 쉰다.
/// </summary>
public static class OtherVideo
{
    static readonly TimeSpan Every = TimeSpan.FromSeconds(3), ResumeAfter = TimeSpan.FromSeconds(30);
    const double MinPercent = 0.3;   // 작은 영상은 1% 안팎, 재생하는 영상이 없으면 0

    /// <summary>시험용: 정하면 실제로 재는 대신 이 값을 씀</summary>
    public static bool? Override;

    static volatile bool playing;
    static int checking, hits;
    static long checkedAt = long.MinValue / 2, seenAt = long.MinValue / 2;

    /// <summary>바로 돌아온다. 재는 일은 뒤에서 3초마다 하고, 묻지 않으면 재지도 않는다.</summary>
    public static bool Playing
    {
        get
        {
            if (Override is { } forced) return forced;
            if (Environment.TickCount64 - Interlocked.Read(ref checkedAt) >= Every.TotalMilliseconds && Interlocked.Exchange(ref checking, 1) == 0)
                Task.Run(() =>
                {
                    try { Update(Measure()); }
                    catch { Update(0); }   // 잴 수 없는 컴퓨터에서는 쉬지 않고 전처럼 만든다
                    finally { Interlocked.Exchange(ref checkedAt, Environment.TickCount64); Interlocked.Exchange(ref checking, 0); }
                });
            return playing;
        }
    }

    static void Update(double percent)
    {
        long now = Environment.TickCount64;
        if (percent >= MinPercent)
        {
            seenAt = now;
            if (++hits >= 2) playing = true;   // 미리 보기처럼 잠깐 스치는 영상에는 멈추지 않음
        }
        else
        {
            hits = 0;
            if (now - seenAt >= ResumeAfter.TotalMilliseconds) playing = false;   // 다음 영상으로 넘어가는 틈에 모델을 다시 올리지 않게
        }
    }

    /// <summary>우리 말고 영상 풀기를 가장 많이 쓰는 프로그램의 사용률(%). 1초 동안 잰다.</summary>
    public static double Measure()
    {
        Check(PdhOpenQuery(null, 0, out var query));
        try
        {
            Check(PdhAddEnglishCounter(query, @"\GPU Engine(*)\Utilization Percentage", 0, out var counter));
            Check(PdhCollectQueryData(query));
            Thread.Sleep(1000);
            Check(PdhCollectQueryData(query));

            uint size = 0;
            uint r = PdhGetFormattedCounterArray(counter, FmtDouble, ref size, out _, 0);
            if (r != MoreData) { Check(r); return 0; }
            var buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                Check(PdhGetFormattedCounterArray(counter, FmtDouble, ref size, out var count, buffer));
                var byProcess = new Dictionary<int, double>();
                for (int i = 0; i < count; i++)
                {
                    var item = Marshal.PtrToStructure<Item>(buffer + i * Marshal.SizeOf<Item>());
                    if (item.Status > 1) continue;   // 0·1 = 올바른 값
                    var m = Regex.Match(Marshal.PtrToStringUni(item.Name) ?? "", @"^pid_(\d+)_.*engtype_video\s*decode", RegexOptions.IgnoreCase);
                    if (!m.Success || !int.TryParse(m.Groups[1].Value, out int pid) || pid == Environment.ProcessId) continue;
                    byProcess[pid] = byProcess.GetValueOrDefault(pid) + item.Value;
                }
                double max = 0;
                foreach (var v in byProcess.Values) max = Math.Max(max, v);
                return max;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { PdhCloseQuery(query); }
    }

    static void Check(uint result) { if (result != 0) throw new InvalidOperationException($"PDH 0x{result:X8}"); }

    const uint FmtDouble = 0x200, MoreData = 0x800007D2;

    [StructLayout(LayoutKind.Sequential)]
    struct Item { public nint Name; public uint Status; public double Value; }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhOpenQueryW")] static extern uint PdhOpenQuery(string? source, nint user, out nint query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhAddEnglishCounterW")] static extern uint PdhAddEnglishCounter(nint query, string path, nint user, out nint counter);
    [DllImport("pdh.dll")] static extern uint PdhCollectQueryData(nint query);
    [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW")] static extern uint PdhGetFormattedCounterArray(nint counter, uint format, ref uint size, out uint count, nint items);
    [DllImport("pdh.dll")] static extern uint PdhCloseQuery(nint query);
}
