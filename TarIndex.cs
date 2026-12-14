using System.Globalization;
using System.Text;

namespace Mnx.TarGzip;

internal sealed record TarRecord(string Path, long Size, bool IsDirectory, long Offset,
    int Mode = 420, long ModifiedSeconds = 0, int Uid = 0, int Gid = 0,
    string UserName = "", string GroupName = "");

/// <summary>Validates TAR framing before exposing entries. Payloads stay in the source stream.</summary>
internal sealed class TarIndex {
    private const int BlockSize = 512;
    private const int MaxMetadataBytes = 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
    internal Dictionary<string, TarRecord> Entries { get; } = new Dictionary<string, TarRecord>(StringComparer.Ordinal);
    internal bool IsStandaloneGzip { get; private set; }
    internal bool IsGzip { get; private set; }
    internal string Version => IsGzip ? "2.0" : "1.0";
    internal PluginActions Actions => IsStandaloneGzip
        ? PluginActions.Extract | PluginActions.Replace | PluginActions.ReadEntry | PluginActions.StreamEntry
        : TarOperations.AllActions;

    internal PluginResponse Response() {
        return new PluginResponse {
            Entries = Entries.Values.Select(entry => new PluginEntry(entry.Path, entry.Size, entry.IsDirectory)).ToArray(),
            AvailableActions = Actions,
            ArchiveVersion = Version,
            };
        }

    internal static TarIndex Read(ArchiveInput input, string archivePath, TarCancellation cancellation) {
        TarIndex result = new TarIndex { IsGzip = input.IsGzip };
        input.Seek(0, cancellation);
        byte[] header = new byte[BlockSize];
        int firstCount = input.ReadAtMost(header, cancellation);
        bool tarName = archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
            || archivePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase);
        bool tarHeader = firstCount == BlockSize && (header.AsSpan(257, 5).SequenceEqual("ustar"u8)
            || !header.AsSpan().ContainsAnyExcept((byte)0));
        if (input.IsGzip && !tarName && !tarHeader) {
            result.IsStandaloneGzip = true;
            string name = Path.GetFileNameWithoutExtension(archivePath);
            TarPaths.ValidateEntryPath(name);
            long size = input.Drain(cancellation);
            result.Entries.Add(name, new TarRecord(name, size, false, 0));
            return result;
            }
        if (firstCount != BlockSize) {
            throw new InvalidDataException("The TAR archive is missing its first complete header.");
            }

        Dictionary<string, string> global = new Dictionary<string, string>(StringComparer.Ordinal);
        Dictionary<string, string>? local = null;
        string? longName = null;
        int headers = 0;
        while (true) {
            cancellation.Check();
            if (++headers > PluginProtocol.MaxEntries * 4) {
                throw new InvalidDataException("The TAR archive contains too many headers.");
                }
            if (!header.AsSpan().ContainsAnyExcept((byte)0)) {
                input.ReadExactly(header, cancellation);
                if (header.AsSpan().ContainsAnyExcept((byte)0) || local is not null || longName is not null) {
                    throw new InvalidDataException("The TAR end marker or pending metadata is incomplete.");
                    }
                input.RequireZeroTail(cancellation);
                ValidateTree(result.Entries);
                return result;
                }
            ValidateHeader(header);
            long size = Number(header.AsSpan(124, 12));
            byte type = header[156];
            if (type is (byte)'x' or (byte)'g' or (byte)'L' or (byte)'K') {
                if (size > MaxMetadataBytes) {
                    throw new InvalidDataException("The TAR metadata record exceeds the 1 MiB limit.");
                    }
                byte[] metadata = new byte[(int)size];
                input.ReadExactly(metadata, cancellation);
                SkipPadding(input, size, cancellation);
                if (type == (byte)'g') {
                    Merge(global, ParsePax(metadata));
                    if (global.Sum(item => (long)item.Key.Length + item.Value.Length) > MaxMetadataBytes) {
                        throw new InvalidDataException("Accumulated global PAX metadata exceeds the limit.");
                        }
                    }
                else if (type == (byte)'x') {
                    if (local is not null) {
                        throw new InvalidDataException("Consecutive local PAX headers are unsupported.");
                        }
                    local = ParsePax(metadata);
                    }
                else if (type == (byte)'L') {
                    longName = Text(metadata).TrimEnd('\n');
                    }
                else {
                    throw new NotSupportedException("TAR symbolic and hard links are not supported.");
                    }
                input.ReadExactly(header, cancellation);
                continue;
                }
            Dictionary<string, string> attributes = new Dictionary<string, string>(global, StringComparer.Ordinal);
            if (local is not null) {
                Merge(attributes, local);
                }
            foreach (string key in attributes.Keys) {
                if (key.StartsWith("GNU.sparse", StringComparison.Ordinal) || key.StartsWith("SCHILY.realsize", StringComparison.Ordinal)) {
                    throw new NotSupportedException("Sparse TAR entries are not supported.");
                    }
                }
            string? extendedName = attributes.GetValueOrDefault("path") ?? longName;
            string name = extendedName ?? Text(header.AsSpan(0, 100));
            if (extendedName is null && header.AsSpan(257, 6).SequenceEqual("ustar\0"u8)) {
                string prefix = Text(header.AsSpan(345, 155));
                if (prefix.Length > 0) {
                    name = prefix + "/" + name;
                    }
                }
            if (attributes.TryGetValue("size", out string? paxSize)) {
                size = DecimalNumber(paxSize);
                }
            bool directory = type == (byte)'5';
            if (!directory && type != 0 && type != (byte)'0') {
                throw new NotSupportedException($"TAR entry '{name}' is a link, sparse file, or special device; only regular files and directories are supported.");
                }
            if (directory && size != 0) {
                throw new InvalidDataException("A TAR directory has a nonzero payload.");
                }
            // Standard tar commands commonly store './' and trailing directory '/'.
            while (name.StartsWith("./", StringComparison.Ordinal)) {
                name = name[2..];
                }
            if (name.StartsWith("/", StringComparison.Ordinal)) {
                throw new InvalidDataException("Absolute TAR paths are not supported.");
                }
            name = directory ? name.TrimEnd('/') : name;
            bool root = directory && (name.Length == 0 || name == ".");
            if (!root) {
                TarPaths.ValidateEntryPath(name);
                int mode = checked((int)Number(header.AsSpan(100, 8)));
                long modified = Number(header.AsSpan(136, 12));
                if (attributes.TryGetValue("mtime", out string? mtime)) {
                    if (!decimal.TryParse(mtime, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture, out decimal seconds)) {
                        throw new InvalidDataException("A PAX timestamp is invalid.");
                        }
                    modified = checked((long)decimal.Truncate(seconds));
                    }
                int uid = checked((int)(attributes.TryGetValue("uid", out string? uidText) ? DecimalNumber(uidText) : Number(header.AsSpan(108, 8))));
                int gid = checked((int)(attributes.TryGetValue("gid", out string? gidText) ? DecimalNumber(gidText) : Number(header.AsSpan(116, 8))));
                TarRecord entry = new TarRecord(name, size, directory, input.Position, mode, modified, uid, gid,
                    attributes.GetValueOrDefault("uname") ?? Text(header.AsSpan(265, 32)),
                    attributes.GetValueOrDefault("gname") ?? Text(header.AsSpan(297, 32)));
                if (result.Entries.Count >= PluginProtocol.MaxEntries || !result.Entries.TryAdd(name, entry)) {
                    throw new InvalidDataException($"The TAR archive contains too many or duplicate entries: '{name}'.");
                    }
                }
            input.CopyTo(Stream.Null, size, cancellation);
            SkipPadding(input, size, cancellation);
            local = null;
            longName = null;
            input.ReadExactly(header, cancellation);
            }
        }

    private static void SkipPadding(ArchiveInput input, long size, TarCancellation cancellation) {
        input.CopyTo(Stream.Null, (BlockSize - size % BlockSize) % BlockSize, cancellation);
        }

    private static void ValidateHeader(ReadOnlySpan<byte> header) {
        if (!header.Slice(257, 5).SequenceEqual("ustar"u8)) {
            throw new NotSupportedException("Only USTAR, PAX, and GNU TAR headers are supported.");
            }
        long expected = Number(header.Slice(148, 8));
        long unsignedSum = 0;
        long signedSum = 0;
        for (int index = 0; index < header.Length; index++) {
            byte value = index is >= 148 and < 156 ? (byte)32 : header[index];
            unsignedSum += value;
            signedSum += unchecked((sbyte)value);
            }
        if (expected != unsignedSum && expected != signedSum) {
            throw new InvalidDataException("The TAR header checksum is invalid.");
            }
        }

    private static long Number(ReadOnlySpan<byte> value) {
        long result = 0;
        if ((value[0] & 128) != 0) {
            if ((value[0] & 64) != 0) {
                throw new NotSupportedException("Negative GNU TAR numeric fields are unsupported.");
                }
            result = value[0] & 63;
            foreach (byte digit in value[1..]) {
                result = checked(result * 256 + digit);
                }
            return result;
            }
        bool ended = false;
        bool started = false;
        foreach (byte digit in value) {
            if (digit is 0 or 32) {
                ended |= started;
                continue;
                }
            if (ended || digit < '0' || digit > '7') {
                throw new InvalidDataException("The TAR header contains an invalid octal number.");
                }
            started = true;
            result = checked(result * 8 + digit - '0');
            }
        return result;
        }

    private static long DecimalNumber(string value) {
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long result)) {
            throw new InvalidDataException("The PAX header contains an invalid size or identifier.");
            }
        return result;
        }

    private static string Text(ReadOnlySpan<byte> bytes) {
        int end = bytes.IndexOf((byte)0);
        return Utf8.GetString(end < 0 ? bytes : bytes[..end]);
        }

    private static Dictionary<string, string> ParsePax(ReadOnlySpan<byte> metadata) {
        Dictionary<string, string> result = new Dictionary<string, string>(StringComparer.Ordinal);
        while (!metadata.IsEmpty) {
            int separator = metadata.IndexOf((byte)' ');
            if (separator <= 0 || separator > 10
                || !int.TryParse(Utf8.GetString(metadata[..separator]), NumberStyles.None, CultureInfo.InvariantCulture, out int length)
                || length <= separator + 3 || length > metadata.Length || metadata[length - 1] != '\n') {
                throw new InvalidDataException("A PAX extended attribute record is malformed.");
                }
            ReadOnlySpan<byte> record = metadata.Slice(separator + 1, length - separator - 2);
            int equals = record.IndexOf((byte)'=');
            if (equals <= 0 || record.Contains((byte)0)) {
                throw new InvalidDataException("A PAX extended attribute has an invalid key or value.");
                }
            string key = Utf8.GetString(record[..equals]);
            result[key] = Utf8.GetString(record[(equals + 1)..]);
            metadata = metadata[length..];
            }
        return result;
        }

    private static void Merge(Dictionary<string, string> destination, Dictionary<string, string> source) {
        foreach (KeyValuePair<string, string> item in source) {
            if (item.Value.Length == 0) {
                destination.Remove(item.Key);
                }
            else {
                destination[item.Key] = item.Value;
                }
            }
        }

    internal static void ValidateTree(Dictionary<string, TarRecord> entries) {
        foreach (string path in entries.Keys) {
            string parent = path;
            int slash;
            while ((slash = parent.LastIndexOf('/')) >= 0) {
                parent = parent[..slash];
                if (entries.TryGetValue(parent, out TarRecord? ancestor) && !ancestor.IsDirectory) {
                    throw new InvalidDataException($"The archive file '{parent}' is also used as a directory.");
                    }
                }
            }
        }
    }
