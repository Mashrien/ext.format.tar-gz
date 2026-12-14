using System.Buffers.Binary;
using System.IO.Compression;

namespace Mnx.TarGzip;

/// <summary>Owns one archive handle and a bounded, replayable gzip decoder. No read operation extracts to disk.</summary>
internal sealed class ArchiveInput : IDisposable {
    internal const int BufferSize = 64 * 1024;
    private readonly FileStream file;
    private readonly byte[] buffer = new byte[BufferSize];
    private Stream content;
    private uint crc = uint.MaxValue;
    private bool verified;
    internal bool IsGzip { get; }
    internal long Position { get; private set; }
    internal long FileLength => file.Length;
    internal DateTime WriteTime => System.IO.File.GetLastWriteTimeUtc(file.SafeFileHandle);
    internal FileStream File => file;

    internal ArchiveInput(string path, bool editing = false) {
        TarPaths.RequireFile(path);
        file = new FileStream(path, FileMode.Open, FileAccess.Read,
            editing && OperatingSystem.IsLinux() ? FileShare.None : FileShare.Read | FileShare.Delete);
        try {
            Span<byte> signature = stackalloc byte[3];
            int count = file.ReadAtLeast(signature, 3, throwOnEndOfStream: false);
            IsGzip = count == 3 && signature.SequenceEqual(new byte[] { 0x1f, 0x8b, 8 });
            file.Position = 0;
            content = IsGzip ? new GZipStream(file, CompressionMode.Decompress, leaveOpen: true) : file;
            }
        catch {
            file.Dispose();
            throw;
            }
        }

    internal int Read(Span<byte> destination, TarCancellation cancellation) {
        cancellation.Check();
        int count = content.Read(destination[..Math.Min(destination.Length, BufferSize)]);
        if (count > 0) {
            if (IsGzip) {
                crc = Crc32.Update(crc, destination[..count]);
                }
            Position = checked(Position + count);
            }
        else if (destination.Length > 0 && IsGzip && !verified) {
            // GZipStream can accept a truncated trailer. Check the terminal RFC 1952
            // CRC32 and ISIZE independently; this implementation accepts one member.
            Span<byte> trailer = stackalloc byte[8];
            if (file.Length < 18 || RandomAccess.Read(file.SafeFileHandle, trailer, file.Length - 8) != 8
                || BinaryPrimitives.ReadUInt32LittleEndian(trailer) != ~crc
                || BinaryPrimitives.ReadUInt32LittleEndian(trailer[4..]) != unchecked((uint)Position)) {
                throw new InvalidDataException("The gzip trailer is invalid, truncated, or contains multiple members.");
                }
            verified = true;
            }
        cancellation.Check();
        return count;
        }

    internal int ReadAtMost(Span<byte> destination, TarCancellation cancellation) {
        int total = 0;
        while (total < destination.Length) {
            int count = Read(destination[total..], cancellation);
            if (count == 0) {
                break;
                }
            total += count;
            }
        return total;
        }

    internal void ReadExactly(Span<byte> destination, TarCancellation cancellation) {
        if (ReadAtMost(destination, cancellation) != destination.Length) {
            throw new EndOfStreamException("The archive ended within a TAR header or entry.");
            }
        }

    internal void Seek(long offset, TarCancellation cancellation) {
        cancellation.Check();
        if (offset < 0) {
            throw new ArgumentOutOfRangeException(nameof(offset));
            }
        if (!IsGzip) {
            file.Position = offset;
            Position = offset;
            return;
            }
        // Forward reads reuse decoder state. Backward reads restart and replay with
        // the same fixed buffer, keeping preview memory independent of archive size.
        if (offset < Position) {
            content.Dispose();
            file.Position = 0;
            content = new GZipStream(file, CompressionMode.Decompress, leaveOpen: true);
            Position = 0;
            crc = uint.MaxValue;
            verified = false;
            }
        CopyTo(Stream.Null, offset - Position, cancellation);
        }

    internal void CopyTo(Stream destination, long length, TarCancellation cancellation) {
        long remaining = length;
        while (remaining > 0) {
            int count = (int)Math.Min(remaining, buffer.Length);
            ReadExactly(buffer.AsSpan(0, count), cancellation);
            destination.Write(buffer, 0, count);
            remaining -= count;
            }
        }

    internal long Drain(TarCancellation cancellation) {
        while (Read(buffer, cancellation) != 0) {
            }
        return Position;
        }

    internal void RequireZeroTail(TarCancellation cancellation) {
        int count;
        while ((count = Read(buffer, cancellation)) > 0) {
            if (buffer.AsSpan(0, count).ContainsAnyExcept((byte)0)) {
                throw new InvalidDataException("Nonzero data follows the TAR end marker.");
                }
            }
        }

    public void Dispose() {
        if (IsGzip) {
            content.Dispose();
            }
        file.Dispose();
        }
    }

internal static class Crc32 {
    private static readonly uint[] Table = CreateTable();

    private static uint[] CreateTable() {
        uint[] table = new uint[256];
        for (int index = 0; index < table.Length; index++) {
            uint value = (uint)index;
            for (int bit = 0; bit < 8; bit++) {
                value = (value & 1) == 0 ? value >> 1 : (value >> 1) ^ 0xedb88320U;
                }
            table[index] = value;
            }
        return table;
        }

    internal static uint Update(uint crc, ReadOnlySpan<byte> bytes) {
        foreach (byte value in bytes) {
            crc = Table[(byte)(crc ^ value)] ^ (crc >> 8);
            }
        return crc;
        }
    }
