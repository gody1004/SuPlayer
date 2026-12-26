using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Flyleaf.Controls.WPF;
using Flyleaf.SuAi;
using FlyleafLib;
using FlyleafLib.MediaPlayer;

internal static class DeleteDuringPlayback
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args is not [var ffmpeg, var sample, var mode])
            throw new ArgumentException("Expected FFmpeg directory, 40-second test video with audio, and mode.");
        var path = Path.Combine(Path.GetTempPath(), $"재생 중 {Guid.NewGuid():N}{Path.GetExtension(sample)}");
        File.Copy(sample, path);
        try
        {
            _ = new Application();
            Engine.Start(new EngineConfig { FFmpegPath = ffmpeg, UIRefresh = true });
            var config = new Config();
            config.Playback.AutoPlay = false;
            using var player = new Player(config);
            player.Audio.Mute = true;
            if (mode == "auto-recycle") return CheckAutoRecycle(player, path);
            var result = player.Open(mode == "uri" ? new Uri(path).AbsoluteUri : path);
            if (!result.Success) throw new Exception(result.Error);
            player.Play();
            Wait(() => player.IsPlaying && player.CurTime > TimeSpan.TicksPerSecond / 3);
            using var ai = mode == "plain" ? null : AudioExtractor.Open(path);
            Console.WriteLine("Playing, extractor=" + (ai != null));
            if (mode == "recycle")
            {
                var error = FlyleafFileDelete.SendToRecycleBin(path);
                if (error != null) throw new IOException(error);
            }
            else
            {
                if (mode == "rename")
                {
                    string moved = Path.ChangeExtension(path, ".moved" + Path.GetExtension(path));
                    File.Move(path, moved);
                    path = moved;
                }
                File.Delete(path);
            }
            if (File.Exists(path)) throw new Exception("Still visible after deletion");
            if (ai != null)
            {
                ai.Seek(TimeSpan.FromSeconds(30));
                if (!ai.NextBlock(TimeSpan.FromMilliseconds(200), out var start, out var pcm) || start.TotalSeconds < 29 || pcm.Length == 0)
                    throw new Exception("Subtitle audio did not seek");
            }
            player.SeekAccurateAndPlay(30000);
            Wait(() => player.IsPlaying && player.CurTime > TimeSpan.FromSeconds(30.3).Ticks);
            player.SeekAccurateAndPlay(2000);
            Wait(() => player.IsPlaying && player.CurTime > TimeSpan.FromSeconds(2.3).Ticks && player.CurTime < TimeSpan.FromSeconds(5).Ticks);
            Console.WriteLine($"PASS {mode} delete, forward and backward playback");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    static int CheckAutoRecycle(Player player, string good)
    {
        const int mb = 1024 * 1024;
        if (new FileInfo(good).Length <= mb) throw new ArgumentException("Use a video larger than 1 MiB.");
        var files = new List<string>();
        string Make(int bytes, string ext = ".mp4")
        {
            var path = Path.Combine(Path.GetTempPath(), $"SuPlayer-test-{Guid.NewGuid():N}{ext}");
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            files.Add(path);
            output.SetLength(bytes);
            return path;
        }
        static void Check(bool ok, string name)
        {
            if (!ok) throw new Exception(name);
            Console.WriteLine($"PASS {name}");
        }
        try
        {
            using var queue = new FlyleafQueue();
            queue.SetPlayer(player);
            var small = Make(mb);
            var bad = Make(mb + 1);
            var zero = Make(0);
            var changed = Make(1);
            var busy = Make(2);
            var skipped = Make(3);
            var late = Make(4);
            Check(!queue.AutoRecycleMedia && FlyleafAutoRecycle.Inspect(small)?.Small == true &&
                FlyleafAutoRecycle.Inspect(bad)?.Small == false, "opt-in and inclusive size boundary");
            Check(FlyleafAutoRecycle.Inspect(Make(0, ".srt")) == null &&
                FlyleafAutoRecycle.Inspect(Make(1, ".jpg")) == null &&
                FlyleafAutoRecycle.Inspect("https://example.invalid/file.mp4") == null, "exclude non-media and URLs");
            Check(!FlyleafAutoRecycle.InvalidMedia("Cancelled") && !FlyleafAutoRecycle.InvalidMedia("Timeout") &&
                !FlyleafAutoRecycle.InvalidMedia("Permission denied"), "temporary errors");
            queue.AutoRecycleMedia = true;
            var start = queue.Add(small);
            queue.Add(bad);
            queue.Add(zero);
            queue.Add(busy);
            var valid = queue.Add(good);
            var last = queue.Add(late);
            using (var writer = new FileStream(busy, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                queue.Open(start);
                Wait(() => queue.CurrentSource == valid && player.IsPlaying && player.CurTime > 0);
            }
            Check(!File.Exists(small) && !File.Exists(zero), "small files recycled");
            Check(!File.Exists(bad), "unplayable file recycled");
            Check(File.Exists(busy) && File.Exists(good) && File.Exists(late), "writer and unvisited entries protected");
            var a = queue.Add(skipped);
            var b = queue.Add(changed);
            queue.Open(a);
            queue.Open(valid);
            Wait(() => !queue.IsOpening && queue.CurrentSource == valid);
            Check(File.Exists(skipped), "superseded request");
            queue.Open(b);
            File.AppendAllText(changed, "new bytes");
            Wait(() => !queue.IsOpening);
            Check(File.Exists(changed), "modified file");
            queue.Remove([a, b]);
            queue.Repeat = true;
            queue.Open(last);
            Wait(() => !queue.IsOpening);
            Check(!File.Exists(late) && queue.CurrentSource == null, "end of queue does not wrap");
            return 0;
        }
        finally { foreach (var file in files) File.Delete(file); }
    }

    static void Wait(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed.TotalSeconds > 7) throw new TimeoutException("Playback did not advance");
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
    }
}
