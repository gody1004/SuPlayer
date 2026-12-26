namespace FlyleafLib.MediaFramework.MediaDemuxer;

public unsafe class CustomIOContext : IDisposable
{
    AVIOContext*    avioCtx;
    public Stream   stream;
    readonly Demuxer demuxer;
    FileStream ownedFile;

    public CustomIOContext() { }

    public CustomIOContext(Demuxer demuxer)
    {
        this.demuxer = demuxer;
    }

    public void Initialize(Stream stream)
        => Initialize(demuxer.FormatContext, stream, demuxer.Config.IOStreamBufferSize);

    // Keep reading the same file handle if Explorer renames or recycles the path.
    // Only streams opened here belong to this context.
    public void InitializeFile(AVFormatContext* format, string path)
    {
        ownedFile = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
        Initialize(format, ownedFile, 64 * 1024);
    }

    void Initialize(AVFormatContext* format, Stream input, int size)
    {
        stream = input;
        ioread = IORead;
        ioseek = IOSeek;
        byte* buffer = (byte*)av_malloc((nuint)size);
        if (buffer == null) throw new OutOfMemoryException();
        avioCtx = avio_alloc_context(buffer, size, 0, null, ioread, null, ioseek);
        if (avioCtx == null)
        {
            av_free(buffer);
            throw new OutOfMemoryException();
        }
        format->pb = avioCtx;
        format->flags |= FmtFlags2.CustomIO;
    }

    public void Dispose()
    {
        if (avioCtx != null)
        {
            av_free(avioCtx->buffer);
            fixed (AVIOContext** ptr = &avioCtx) avio_context_free(ptr);
        }
        avioCtx = null;
        ownedFile?.Dispose();
        ownedFile = null;
        stream = null;
        ioread = null;
        ioseek = null;
    }

    avio_alloc_context_read_packet  ioread;
    avio_alloc_context_seek         ioseek;

    int IORead(void* opaque, byte* buffer, int bufferSize)
    {
        // Never let managed I/O exceptions escape an FFmpeg callback.
        try
        {
            if (demuxer != null && demuxer.Interrupter.ShouldInterrupt(null) != 0) return AVERROR_EXIT;
            int count = stream.Read(new Span<byte>(buffer, bufferSize));
            return count > 0 ? count : AVERROR_EOF;
        }
        catch (Exception) { return -5; } // AVERROR(EIO)
    }

    long IOSeek(void* opaque, long offset, IOSeekFlags whence)
    {
        try
        {
            int origin = (int)whence & ~0x20000; // AVSEEK_FORCE
            return origin == (int)IOSeekFlags.Size ? stream.Length : stream.Seek(offset, (SeekOrigin)origin);
        }
        catch (Exception) { return -5; } // AVERROR(EIO)
    }
}
