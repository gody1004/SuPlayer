using System.IO;
using FlyleafLib;

namespace Flyleaf.Controls.WPF;

// Capture only the requested file, never the other entries found by a folder scan.
internal sealed record FlyleafAutoRecycle(string Path, long Length, DateTime Written, DateTime Created)
{
    public bool Small => Length <= 1024 * 1024;

    public static FlyleafAutoRecycle? Inspect(string input)
    {
        if (!FlyleafFileDelete.IsLocalFilePath(input) || input.StartsWith(@"\\") ||
            input.AsSpan(2).Contains(':')) return null;
        try
        {
            var file = new FileInfo(input);
            string ext = file.Extension.TrimStart('.');
            if (!MediaExtensions.Video.Contains(ext, StringComparer.OrdinalIgnoreCase) &&
                !MediaExtensions.Audio.Contains(ext, StringComparer.OrdinalIgnoreCase)) return null;
            if (new DriveInfo(file.FullName).DriveType != DriveType.Fixed || !file.Exists ||
                (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline |
                                    FileAttributes.System | FileAttributes.ReadOnly)) != 0) return null;
            // .ts and .mod also occur in source trees that folder import can traverse.
            if (file.Name.Equals("go.mod", StringComparison.OrdinalIgnoreCase)) return null;
            if (ext.Equals("ts", StringComparison.OrdinalIgnoreCase) && file.Length > 0)
            {
                using var stream = File.OpenRead(input);
                Span<byte> header = stackalloc byte[205];
                int count = stream.Read(header);
                if (count < 189 || header[0] != 0x47 || !(header[188] == 0x47 ||
                    count > 192 && header[192] == 0x47 || count > 204 && header[204] == 0x47)) return null;
            }
            return new(file.FullName, file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    // Timeouts, access failures, cancellation and hardware errors aren't evidence of bad media.
    public static bool InvalidMedia(string? error) => error != null &&
        (error.Contains("Invalid data found when processing input", StringComparison.OrdinalIgnoreCase) ||
         error.Contains("(-1094995529)", StringComparison.Ordinal) || // AVERROR_INVALIDDATA
         error.Contains("No audio / video stream found", StringComparison.OrdinalIgnoreCase) ||
         error.Contains("No audio/video found", StringComparison.OrdinalIgnoreCase) ||
         error.Contains("No embedded streams found", StringComparison.OrdinalIgnoreCase) ||
         error.Contains("No playlist items were found", StringComparison.OrdinalIgnoreCase) ||
         error.Contains("(-541478725)", StringComparison.Ordinal)); // AVERROR_EOF during open

    public bool TryRecycle()
    {
        try
        {
            // Reject open writers (downloads/recordings) and files replaced during the open.
            using var guard = File.OpenHandle(Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (Inspect(Path) != this || RandomAccess.GetLength(guard) != Length) return false;
            return FlyleafFileDelete.SendToRecycleBin(Path, automatic: true) == null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
