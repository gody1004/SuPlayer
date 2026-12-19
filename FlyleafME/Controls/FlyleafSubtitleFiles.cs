using System.IO;

using FlyleafLib;

namespace Flyleaf.Controls.WPF;

/// <summary>Su플레이어: 영상 옆에 같은 이름으로 둔 .srt 자막 (영상.srt, 영상.ko.srt). 영상을 옮기거나 지울 때 같이 다룬다.</summary>
public static class FlyleafSubtitleFiles
{
    /// <summary>영상과 짝인 .srt 파일들. 이름이 똑같은 것(영상.srt)이 맨 앞.</summary>
    public static string[] Find(string? media)
    {
        if (!FlyleafFileDelete.IsLocalFilePath(media)) return [];
        try
        {
            var folder = Path.GetDirectoryName(media);
            var stem = Path.GetFileNameWithoutExtension(media)!;
            if (string.IsNullOrEmpty(folder) || stem.Length == 0) return [];
            return Directory.EnumerateFiles(folder, stem + "*.srt")
                .Where(file => IsPair(Path.GetFileName(file), stem))
                .OrderBy(file => file.Length).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return []; }
    }

    // "영상.srt" 이거나 "영상.ko.srt"처럼 사이에 언어 표시만 있는 것. "영상 2.srt"나 "영상.part2.srt"는 다른 영상의 자막
    static bool IsPair(string file, string stem)
    {
        if (!file.StartsWith(stem, StringComparison.OrdinalIgnoreCase) || !file.EndsWith(".srt", StringComparison.OrdinalIgnoreCase)) return false;
        var middle = file[stem.Length..^4];
        return middle.Length == 0 || middle.Length is 3 or 4 && middle[0] == '.' && middle.Skip(1).All(char.IsAsciiLetter);
    }

    /// <summary>같은 폴더에 이름이 같고 확장자만 다른 영상이 또 있으면, 자막을 같이 쓰는 것이라 지우면 안 됨</summary>
    public static bool IsShared(string media)
    {
        try
        {
            var stem = Path.GetFileNameWithoutExtension(media);
            return Directory.EnumerateFiles(Path.GetDirectoryName(media)!, stem + ".*").Any(file =>
                !string.Equals(file, media, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetFileNameWithoutExtension(file), stem, StringComparison.OrdinalIgnoreCase) &&
                Path.GetExtension(file) is { Length: > 1 } extension &&
                MediaExtensions.Video.Contains(extension[1..], StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return true; }
    }
}
