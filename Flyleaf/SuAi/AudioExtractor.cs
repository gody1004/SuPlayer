using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

using Flyleaf.FFmpeg;
using FlyleafLib.MediaFramework.MediaDemuxer;
using static Flyleaf.FFmpeg.Raw;

namespace Flyleaf.SuAi;

/// <summary>
/// 영상 파일의 소리를 음성 인식용(16kHz · 모노 · float)으로 풀어낸다.
/// 재생과 따로 자기 FFmpeg 컨텍스트를 열어서 쓰므로 재생에 영향을 주지 않는다.
/// </summary>
public sealed unsafe class AudioExtractor : IDisposable
{
    public const int Rate = 16000;

    readonly CustomIOContext input = new();
    AVFormatContext* fmt;
    AVCodecContext* codec;
    SwrContext* swr;
    AVPacket* packet;
    AVFrame* frame;
    int streamIndex;
    AVRational timeBase;
    long streamStart;

    public TimeSpan Duration { get; private set; }

    AudioExtractor() { }

    public static AudioExtractor Open(string path)
    {
        var x = new AudioExtractor();
        try { x.OpenInternal(path); return x; }
        catch { x.Dispose(); throw; }
    }

    void OpenInternal(string path)
    {
        var bytes = Encoding.UTF8.GetBytes(path + "\0");
        fmt = avformat_alloc_context();
        if (fmt == null) throw new OutOfMemoryException();
        input.InitializeFile(fmt, path);
        AVFormatContext* f = fmt;
        int ret;
        fixed (byte* p = bytes) ret = avformat_open_input(&f, p, null, null);
        fmt = f;
        if (ret < 0) throw new InvalidOperationException("영상을 열 수 없어요 (" + ret + ")");
        if (avformat_find_stream_info(fmt, null) < 0) throw new InvalidOperationException("영상 정보를 읽을 수 없어요");

        AVCodec* dec = null;
        streamIndex = av_find_best_stream(fmt, AVMediaType.Audio, -1, -1, &dec, 0);
        if (streamIndex < 0 || dec == null) throw new InvalidOperationException("소리가 없는 영상이에요");
        var st = fmt->streams[streamIndex];
        timeBase = st->time_base;
        streamStart = st->start_time == AV_NOPTS_VALUE ? 0 : st->start_time;
        Duration = fmt->duration > 0 ? TimeSpan.FromTicks(fmt->duration * 10) : TimeSpan.Zero;   // AV_TIME_BASE(μs) → 100ns

        codec = avcodec_alloc_context3(dec);
        if (avcodec_parameters_to_context(codec, st->codecpar) < 0 || avcodec_open2(codec, dec, null) < 0)
            throw new InvalidOperationException("소리를 풀 수 없어요");

        packet = av_packet_alloc();
        frame = av_frame_alloc();
    }

    void ResetResampler()
    {
        if (swr != null) { var s = swr; swr_free(&s); swr = null; }
        AVChannelLayout mono;
        av_channel_layout_default(&mono, 1);
        SwrContext* s2 = null;
        var inLayout = frame->ch_layout;
        if (swr_alloc_set_opts2(&s2, &mono, AVSampleFormat.Flt, Rate, &inLayout, (AVSampleFormat)frame->format, frame->sample_rate, 0, null) < 0 || swr_init(s2) < 0)
            throw new InvalidOperationException("소리 변환을 준비할 수 없어요");
        swr = s2;
    }

    readonly List<float> buffer = new();
    TimeSpan? bufferStart;
    TimeSpan seekTarget;
    bool eof;
    float[] outBuf = new float[Rate * 4];

    /// <summary>이 시각부터 다시 읽기</summary>
    public void Seek(TimeSpan from)
    {
        long ts = (long)(Math.Max(0, from.TotalSeconds) * AV_TIME_BASE);
        avformat_seek_file(fmt, -1, long.MinValue, ts, ts, SeekFlags.Backward);
        avcodec_flush_buffers(codec);
        if (swr != null) { var s = swr; swr_free(&s); swr = null; }
        buffer.Clear();
        bufferStart = null;
        seekTarget = from;
        eof = false;
    }

    /// <summary>
    /// 다음 소리 덩어리(최대 blockLength)를 읽는다. 덩어리끼리는 빈틈없이 이어진다. 끝이면 false.
    /// </summary>
    public bool NextBlock(TimeSpan blockLength, out TimeSpan start, out float[] samples)
    {
        int blockSamples = (int)(blockLength.TotalSeconds * Rate);
        while (buffer.Count < blockSamples && !eof) Pump();
        int n = Math.Min(blockSamples, buffer.Count);
        if (n == 0 || bufferStart == null) { start = default; samples = []; return false; }
        samples = buffer.GetRange(0, n).ToArray();
        buffer.RemoveRange(0, n);
        start = bufferStart.Value;
        bufferStart = start + TimeSpan.FromSeconds(n / (double)Rate);
        return true;
    }

    /// <summary>패킷 하나를 읽어 풀고 버퍼에 쌓는다</summary>
    void Pump()
    {
        int ret = av_read_frame(fmt, packet);
        if (ret < 0) { eof = true; avcodec_send_packet(codec, null); }
        else
        {
            if (packet->stream_index != streamIndex) { av_packet_unref(packet); return; }
            avcodec_send_packet(codec, packet);
            av_packet_unref(packet);
        }

        while (avcodec_receive_frame(codec, frame) >= 0)
        {
            long pts = frame->best_effort_timestamp != AV_NOPTS_VALUE ? frame->best_effort_timestamp : frame->pts;
            TimeSpan? frameTime = pts == AV_NOPTS_VALUE ? null
                : TimeSpan.FromSeconds((pts - streamStart) * (double)timeBase.Num / timeBase.Den);

            // 앞으로 감은 뒤: 목표보다 앞선 프레임은 버린다
            if (bufferStart == null && frameTime is { } ft && ft + TimeSpan.FromSeconds(frame->nb_samples / (double)frame->sample_rate) < seekTarget)
            { av_frame_unref(frame); continue; }

            if (swr == null) ResetResampler();
            int need = swr_get_out_samples(swr, frame->nb_samples);
            if (need > outBuf.Length) outBuf = new float[need * 2];
            int got;
            fixed (float* o = outBuf)
            {
                byte* outPtr = (byte*)o;
                got = swr_convert(swr, &outPtr, outBuf.Length, frame->extended_data, frame->nb_samples);
            }
            if (got > 0)
            {
                bufferStart ??= frameTime is { } t && t > TimeSpan.Zero ? t : seekTarget;
                for (int i = 0; i < got; i++) buffer.Add(outBuf[i]);
            }
            av_frame_unref(frame);
        }
    }

    public void Dispose()
    {
        if (frame != null) { var f = frame; av_frame_free(&f); frame = null; }
        if (packet != null) { var p = packet; av_packet_free(&p); packet = null; }
        if (swr != null) { var s = swr; swr_free(&s); swr = null; }
        if (codec != null) { var c = codec; avcodec_free_context(&c); codec = null; }
        if (fmt != null) { var f = fmt; avformat_close_input(&f); fmt = null; }
        input.Dispose();
    }
}
