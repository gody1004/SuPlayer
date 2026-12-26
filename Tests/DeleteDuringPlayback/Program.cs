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
