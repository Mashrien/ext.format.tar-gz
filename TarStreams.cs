namespace Mnx.TarGzip;

/// <summary>Gives TarWriter a bounded view of an indexed entry without materializing its payload.</summary>
internal sealed class ArchiveSliceStream(ArchiveInput input, long offset, long length,
    TarCancellation cancellation) : Stream {
    private long position;
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position {
        get => position;
        set => Seek(value, SeekOrigin.Begin);
        }
    public override int Read(byte[] buffer, int offsetInBuffer, int count) {
        return Read(buffer.AsSpan(offsetInBuffer, count));
        }
    public override int Read(Span<byte> buffer) {
        cancellation.Check();
        int count = (int)Math.Min(buffer.Length, length - position);
        if (count == 0) {
            return 0;
            }
        input.Seek(checked(offset + position), cancellation);
        int read = input.Read(buffer[..count], cancellation);
        if (read == 0) {
            throw new EndOfStreamException("The archive ended within a TAR entry.");
            }
        position += read;
        return read;
        }
    public override long Seek(long offsetInStream, SeekOrigin origin) {
        long target = origin switch {
            SeekOrigin.Begin => offsetInStream,
            SeekOrigin.Current => checked(position + offsetInStream),
            SeekOrigin.End => checked(length + offsetInStream),
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
        if (target < 0 || target > length) {
            throw new IOException("Cannot seek outside the archive entry.");
            }
        position = target;
        return position;
        }
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offsetInBuffer, int count) => throw new NotSupportedException();
    }

/// <summary>Checks cancellation at each bounded source read and codec write.</summary>
internal sealed class CheckedStream(Stream inner, TarCancellation cancellation) : Stream {
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => inner.Length;
    public override long Position {
        get => inner.Position;
        set => inner.Position = value;
        }
    public override int Read(byte[] buffer, int offset, int count) {
        return Read(buffer.AsSpan(offset, count));
        }
    public override int Read(Span<byte> buffer) {
        cancellation.Check();
        return inner.Read(buffer[..Math.Min(buffer.Length, ArchiveInput.BufferSize)]);
        }
    public override void Write(byte[] buffer, int offset, int count) {
        Write(buffer.AsSpan(offset, count));
        }
    public override void Write(ReadOnlySpan<byte> buffer) {
        while (!buffer.IsEmpty) {
            cancellation.Check();
            int count = Math.Min(buffer.Length, ArchiveInput.BufferSize);
            inner.Write(buffer[..count]);
            buffer = buffer[count..];
            }
        }
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => inner.SetLength(value);
    public override void Flush() => inner.Flush();
    }

internal sealed class TarEntryStream : IDisposable {
    private readonly ArchiveInput input;
    private readonly TarRecord entry;
    private readonly object gate = new object();

    internal TarEntryStream(ArchiveInput input, TarRecord entry) {
        this.input = input;
        this.entry = entry;
        }

    internal int ReadAt(long offset, Span<byte> destination, TarCancellation cancellation) {
        lock (gate) {
            cancellation.Check();
            if (offset >= entry.Size || destination.IsEmpty) {
                return 0;
                }
            int count = (int)Math.Min(destination.Length, entry.Size - offset);
            input.Seek(checked(entry.Offset + offset), cancellation);
            input.ReadExactly(destination[..count], cancellation);
            return count;
            }
        }

    public void Dispose() {
        lock (gate) {
            input.Dispose();
            }
        }
    }

internal sealed class StagedFile(string destination) : IDisposable {
    private bool created;
    internal string Destination { get; } = destination;
    internal string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(destination)!,
        $".mnx-tar-{Guid.NewGuid():N}.tmp");

    internal FileStream Open() {
        TarPaths.CheckOutput(Path, overwrite: false);
        FileStreamOptions options = new FileStreamOptions {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            };
        if (!OperatingSystem.IsWindows()) {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }
        FileStream stream = new FileStream(Path, options);
        created = true;
        return stream;
        }

    internal void Commit(bool overwrite) {
        TarPaths.RequireFile(Path);
        TarPaths.CheckOutput(Destination, overwrite);
        File.Move(Path, Destination, overwrite);
        created = false;
        }

    public void Dispose() {
        if (!created) {
            return;
            }
        try {
            TarPaths.RequireFile(Path);
            File.Delete(Path);
            }
        catch (IOException) { }
        catch (InvalidDataException) { }
        catch (UnauthorizedAccessException) { }
        }
    }
