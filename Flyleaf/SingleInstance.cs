using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Flyleaf;

internal sealed record LaunchRequest(string[] Inputs, bool StartMinimized, bool NewWindow)
{
    public static LaunchRequest Parse(IEnumerable<string> arguments, string workingDirectory, bool newWindow)
    {
        bool startMinimized = false;
        var inputs = new List<string>();
        foreach (var argument in arguments)
        {
            if (string.Equals(argument, "/StartMinimized", StringComparison.OrdinalIgnoreCase))
                startMinimized = true;
            else if (!string.IsNullOrWhiteSpace(argument))
            {
                if (Uri.TryCreate(argument, UriKind.Absolute, out var uri))
                    inputs.Add(uri.IsFile ? uri.LocalPath : argument);
                else
                    inputs.Add(Path.GetFullPath(argument, workingDirectory));
            }
        }
        return new(inputs.ToArray(), startMinimized, newWindow);
    }
}

/// <summary>Su: 이미 켜져 있는 앱이 새 실행 요청에 주는 답 (숫자는 파이프로 주고받는 값)</summary>
internal enum LaunchReply : byte
{
    Unreachable  = 0, // 답이 없음
    Accepted     = 1, // 창을 여는 중
    Busy         = 2, // 종료 확인 창 등을 띄워 둔 상태 (멈춘 것은 아님)
    Hung         = 3, // 화면 스레드가 멈춤
    ShuttingDown = 4, // 끝나는 중
    Starting     = 5, // 켜지는 중
}

/// <summary>Coordinates launches within one Windows user session.</summary>
internal sealed class SingleInstance : IDisposable
{
    const int MaxPayload = 256 * 1024;
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    readonly string name;
    readonly Mutex mutex;
    readonly CancellationTokenSource stop = new();
    Task? listener;
    bool ownsMutex;

    public SingleInstance(string name)
    {
        this.name = name;
        mutex = new Mutex(false, @"Local\" + name);
    }

    public static SingleInstance ForCurrentSession()
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        return new($"SuPlayer.{identity.User!.Value}.{process.SessionId}");
    }

    // The application's dispatcher owns and releases the mutex.
    public bool TryAcquire()
    {
        if (ownsMutex) return true;
        try { ownsMutex = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { ownsMutex = true; }
        return ownsMutex;
    }

    public void Listen(Func<LaunchRequest, Task<LaunchReply>> accept)
    {
        listener = ListenAsync(accept);
    }

    async Task ListenAsync(Func<LaunchRequest, Task<LaunchReply>> accept)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(stop.Token).ConfigureAwait(false);
                using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                requestTimeout.CancelAfter(Timeout);
                var token = requestTimeout.Token;
                var header = new byte[sizeof(int)];
                await server.ReadExactlyAsync(header, token).ConfigureAwait(false);
                int length = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (length is <= 0 or > MaxPayload) continue;

                var payload = new byte[length];
                await server.ReadExactlyAsync(payload, token).ConfigureAwait(false);
                var request = JsonSerializer.Deserialize<LaunchRequest>(payload);
                var reply = request?.Inputs != null && request.Inputs.All(input => !string.IsNullOrWhiteSpace(input))
                    ? await accept(request).ConfigureAwait(false) : LaunchReply.Busy;
                await server.WriteAsync(new byte[] { (byte)reply }, token).ConfigureAwait(false);
                // Wait for the client to read the acknowledgement and disconnect.
                await server.ReadAsync(header.AsMemory(0, 1), token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // A disconnected or malformed client does not stop the listener.
                // Su: 어떤 오류로도 듣기를 멈추지 않음 (멈추면 다시 실행해도 창이 안 열림)
                if (ex is not (IOException or OperationCanceledException or JsonException)) Trace.TraceError(ex.ToString());
                try { await Task.Delay(50, stop.Token).ConfigureAwait(false); } catch (OperationCanceledException) { }
            }
        }
    }

    uint serverProcessId;

    /// <summary>
    /// Su: 켜져 있는 앱에 요청을 넘김. 그 앱이 멈춰 있으면 끝내고 이 실행이 대신 켜짐.
    /// 잠금(mutex)은 이 스레드가 가져야 하므로 동기로 돎.
    /// </summary>
    /// <returns>true = 넘겼으니 이 실행은 끝내면 됨, false = 이 실행이 켜져야 함, null = 어느 쪽도 못 함</returns>
    public bool? DeliverOrTakeOver(LaunchRequest request, TimeSpan hungLimit, TimeSpan waitLimit, Action<string>? log = null)
    {
        var alive = Stopwatch.StartNew(); // 마지막으로 살아 있다고 확인한 뒤 지난 시간
        var total = Stopwatch.StartNew();
        for (int kills = 0; ;)
        {
            var reply = Task.Run(() => ForwardAsync(request)).GetAwaiter().GetResult();
            if (reply == LaunchReply.Accepted) return true;
            if (TryAcquire()) return false;

            bool startingTooLong = reply == LaunchReply.Starting && total.Elapsed >= waitLimit;
            if (reply == LaunchReply.Busy || (reply == LaunchReply.Starting && !startingTooLong)) alive.Restart();
            if ((startingTooLong || alive.Elapsed >= hungLimit) && kills < 3)
            {
                kills++;
                log?.Invoke($"켜져 있던 앱이 응답하지 않아({reply}) 끝내고 새로 켬");
                EndHungInstance();
                for (int i = 0; i < 50; i++)
                {
                    if (TryAcquire()) return false;
                    Thread.Sleep(100);
                }
                alive.Restart();
            }
            else if (total.Elapsed >= waitLimit && (reply == LaunchReply.Busy || kills >= 3)) return null;
            Thread.Sleep(250);
        }
    }

    void EndHungInstance()
    {
        using var self = Process.GetCurrentProcess();
        Process? target = null;
        try { if (serverProcessId != 0) target = Process.GetProcessById((int)serverProcessId); }
        catch (ArgumentException) { }
        // 파이프조차 답이 없으면 같은 세션에서 가장 먼저 켜진 Su플레이어
        if (target == null || target.ProcessName != self.ProcessName)
            target = Process.GetProcessesByName(self.ProcessName)
                .Where(p => { try { return p.Id != self.Id && p.SessionId == self.SessionId && p.StartTime < self.StartTime; } catch { return false; } })
                .OrderBy(p => p.StartTime).FirstOrDefault();
        serverProcessId = 0;
        if (target == null || target.Id == self.Id) return;
        try { target.Kill(); target.WaitForExit(5000); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { Trace.TraceError(ex.ToString()); }
    }

    public async Task<LaunchReply> ForwardAsync(LaunchRequest request)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(request);
        if (payload.Length > MaxPayload) return LaunchReply.Busy;

        using var timeout = new CancellationTokenSource(Timeout);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await client.ConnectAsync(timeout.Token).ConfigureAwait(false);
            if (GetNamedPipeServerProcessId(client.SafePipeHandle, out uint processId))
            {
                serverProcessId = processId;
                AllowSetForegroundWindow(processId);
            }

            var header = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
            await client.WriteAsync(header, timeout.Token).ConfigureAwait(false);
            await client.WriteAsync(payload, timeout.Token).ConfigureAwait(false);
            await client.ReadExactlyAsync(header.AsMemory(0, 1), timeout.Token).ConfigureAwait(false);
            return (LaunchReply)header[0];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return LaunchReply.Unreachable;
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        try { listener?.GetAwaiter().GetResult(); }
        finally
        {
            stop.Dispose();
            if (ownsMutex) mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }

    [DllImport("kernel32.dll")]
    static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("user32.dll")]
    static extern bool AllowSetForegroundWindow(uint processId);
}
