using System.IO;
using System.Runtime.InteropServices;

namespace Flyleaf.Controls.WPF;

/// <summary>Su플레이어: 미디어 파일을 휴지통으로 보내는 도우미 (Del 키·재생목록 삭제 공용)</summary>
public static class FlyleafFileDelete
{
    /// <summary>내 컴퓨터에 있는 실제 파일인지 (주소·디스크 폴더 등은 제외)</summary>
    public static bool IsLocalFile(string? input)
        => IsLocalFilePath(input) && File.Exists(input);

    /// <summary>내 컴퓨터의 파일 경로 모양인지만 봄 (디스크를 읽지 않아 자주 불러도 됨)</summary>
    public static bool IsLocalFilePath(string? input)
        => !string.IsNullOrWhiteSpace(input) && !input.Contains("://", StringComparison.Ordinal) && Path.IsPathFullyQualified(input);

    /// <summary>파일을 지우기 바로 전에 알림 (그 파일로 자막을 만들던 중이면 멈추게)</summary>
    public static event Action<string>? Deleting;

    /// <summary>영상과, 같은 이름의 .srt 자막을 함께 휴지통으로 보냄. 성공하면 null.</summary>
    public static async Task<string?> SendToRecycleBinWithSubtitlesAsync(string path)
    {
        Deleting?.Invoke(path);
        if (await SendToRecycleBinAsync(path) is { } error) return error;
        if (FlyleafSubtitleFiles.IsShared(path)) return null;
        var failed = new List<string>();
        foreach (var subtitle in FlyleafSubtitleFiles.Find(path))
            if (await SendToRecycleBinAsync(subtitle) is { } subtitleError) failed.Add($"영상은 삭제했지만 자막이 남았습니다: {Path.GetFileName(subtitle)} ({subtitleError})");
        return failed.Count == 0 ? null : string.Join("\n", failed);
    }

    /// <summary>재생기가 파일을 놓을 때까지 잠깐씩 기다리며 휴지통으로 보냄. 실패하면 오류 문구, 성공하면 null.</summary>
    public static async Task<string?> SendToRecycleBinAsync(string path, int attempts = 25)
    {
        string? error = null;
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            error = SendToRecycleBin(path);
            if (error == null || !File.Exists(path)) return null;
            await Task.Delay(200);
        }
        return error;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ShFileOperation
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHFileOperation(ref ShFileOperation operation);

    public static string? SendToRecycleBin(string path) => SendToRecycleBin(path, automatic: false);

    internal static string? SendToRecycleBin(string path, bool automatic)
    {
        const uint FO_DELETE = 3;
        const ushort FOF_SILENT = 0x4, FOF_NOCONFIRMATION = 0x10, FOF_ALLOWUNDO = 0x40, FOF_NOERRORUI = 0x400;
        var operation = new ShFileOperation
        {
            wFunc = FO_DELETE,
            pFrom = path + "\0\0",
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI
        };
        // 자동 처리 중에는 휴지통을 사용할 수 없는 파일의 영구 삭제를 묵인하지 않는다.
        const ushort FOF_WANTNUKEWARNING = 0x4000;
        if (automatic) operation.fFlags |= FOF_WANTNUKEWARNING;
        int result = SHFileOperation(ref operation);
        if (result != 0) return $"오류 코드 0x{result:X} (다른 프로그램이 파일을 쓰고 있을 수 있습니다)";
        return operation.fAnyOperationsAborted ? "삭제가 취소되었습니다" : null;
    }
}
