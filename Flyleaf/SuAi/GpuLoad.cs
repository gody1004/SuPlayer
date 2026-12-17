using System;
using System.Diagnostics;
using System.Linq;

namespace Flyleaf.SuAi;

/// <summary>
/// 그래픽카드를 많이 쓰는 게임이 켜져 있는지. 켜져 있으면 AI 자막은 빠른 모드로만 돌려서 게임·영상이 끊기지 않게 한다.
/// </summary>
public static class GpuLoad
{
    // 사용자가 영상과 같이 켜 두는 무거운 게임 (실행 파일 이름 앞부분)
    static readonly string[] Games = ["PathOfExile"];

    static bool busy;
    static DateTime checkedAt = DateTime.MinValue;
    static readonly object gate = new();

    /// <summary>시험용: 정하면 게임 확인 대신 이 값을 씀</summary>
    public static bool? Override;

    public static bool Busy
    {
        get
        {
            if (Override is { } forced) return forced;
            lock (gate)
            {
                if (DateTime.UtcNow - checkedAt < TimeSpan.FromSeconds(5)) return busy;
                checkedAt = DateTime.UtcNow;
                try
                {
                    var procs = Process.GetProcesses();
                    busy = procs.Any(p => { try { return Games.Any(g => p.ProcessName.StartsWith(g, StringComparison.OrdinalIgnoreCase)); } catch { return false; } });
                    foreach (var p in procs) p.Dispose();
                }
                catch { busy = false; }
                return busy;
            }
        }
    }
}
