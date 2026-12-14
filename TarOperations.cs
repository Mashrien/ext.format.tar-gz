using System.Formats.Tar;
using System.IO.Compression;

namespace Mnx.TarGzip;

internal static class TarOperations {
    internal const PluginActions AllActions = PluginActions.Extract | PluginActions.Add | PluginActions.Replace
        | PluginActions.Create | PluginActions.Delete | PluginActions.ReadEntry | PluginActions.StreamEntry;
    private static readonly object OperationGate = new object();
    private sealed record PlannedEntry(TarRecord Record, string? Source = null);
    private sealed record Extraction(TarRecord Record, string Destination);

    private static void Enter(TarCancellation cancellation) {
        while (!Monitor.TryEnter(OperationGate, millisecondsTimeout: 50)) {
            cancellation.Check();
            }
        }

    internal static PluginResponse Run(PluginRequest request, TarCancellation cancellation) {
        Enter(cancellation);
        try {
            cancellation.Check();
            string archivePath = TarPaths.FullFilePath(request.ArchivePath, "archive path");
            if (request.Operation is "create" or "add" or "replace" or "delete") {
                return Edit(archivePath, request, cancellation);
                }
            using ArchiveInput input = new ArchiveInput(archivePath);
            TarIndex index = TarIndex.Read(input, archivePath, cancellation);
            return request.Operation switch {
                "open" => index.Response(),
                "extract" => Extract(archivePath, input, index, request, cancellation),
                _ => throw new InvalidDataException($"Unknown TAR/gzip operation '{request.Operation}'."),
                };
            }
        finally {
            Monitor.Exit(OperationGate);
            }
        }

    internal static TarEntryStream OpenEntryStream(PluginRequest request, TarCancellation cancellation) {
        Enter(cancellation);
        try {
            string archivePath = TarPaths.FullFilePath(request.ArchivePath, "archive path");
            ArchiveInput input = new ArchiveInput(archivePath);
            try {
                TarIndex index = TarIndex.Read(input, archivePath, cancellation);
                TarRecord entry = FindEntry(index, request);
                return new TarEntryStream(input, entry);
                }
            catch {
                input.Dispose();
                throw;
                }
            }
        finally {
            Monitor.Exit(OperationGate);
            }
        }

    internal static void ReadEntry(PluginRequest request, Stream destination, int length, TarCancellation cancellation) {
        using TarEntryStream stream = OpenEntryStream(request, cancellation);
        byte[] buffer = new byte[ArchiveInput.BufferSize];
        int position = 0;
        while (position < length) {
            int requested = Math.Min(length - position, buffer.Length);
            int count = stream.ReadAt(position, buffer.AsSpan(0, requested), cancellation);
            if (count != requested) {
                throw new EndOfStreamException("The requested preview exceeds the entry size.");
                }
            destination.Write(buffer, 0, count);
            position += count;
            }
        cancellation.Check();
        }

    private static TarRecord FindEntry(TarIndex index, PluginRequest request) {
        TarPaths.ValidateEntryPath(request.EntryPath);
        if (!index.Entries.TryGetValue(request.EntryPath!, out TarRecord? entry) || entry.IsDirectory) {
            throw new FileNotFoundException("The requested archive file does not exist.", request.EntryPath);
            }
        if (request.EntrySize != entry.Size) {
            throw new IOException("The entry size changed. Reopen the archive to refresh its contents.");
            }
        return entry;
        }

    private static PluginResponse Edit(string archivePath, PluginRequest request, TarCancellation cancellation) {
        bool creating = request.Operation == "create";
        bool exists = TarPaths.CheckOutput(archivePath, !creating || request.Overwrite);
        if (!creating && !exists) {
            throw new FileNotFoundException("The archive does not exist.", archivePath);
            }
        using ArchiveInput? input = exists ? new ArchiveInput(archivePath, editing: true) : null;
        long originalLength = input?.FileLength ?? 0;
        DateTime originalTime = input?.WriteTime ?? default;
        TarIndex? original = creating ? null : TarIndex.Read(input!, archivePath, cancellation);
        bool gzip = creating
            ? archivePath.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) || archivePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)
            : input!.IsGzip;
        bool standalone = creating
            ? gzip && !archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) && !archivePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)
            : original!.IsStandaloneGzip;
        Dictionary<string, PlannedEntry> entries = Plan(archivePath, original, request, standalone, cancellation);
        string parent = Path.GetDirectoryName(archivePath)!;
        if (!Directory.Exists(parent)) {
            throw new DirectoryNotFoundException($"The archive directory '{parent}' does not exist.");
            }
        using StagedFile stage = new StagedFile(archivePath);
        using (FileStream output = stage.Open()) {
            using (GZipStream? compressed = gzip ? new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true) : null) {
                using CheckedStream checkedOutput = new CheckedStream(compressed is null ? output : compressed, cancellation);
                if (standalone) {
                    PlannedEntry entry = entries.Values.Single();
                    WriteData(entry, input, checkedOutput, cancellation);
                    }
                else {
                    WriteTar(entries, input, checkedOutput, cancellation);
                    }
                }
            if (input is not null && !OperatingSystem.IsWindows()) {
                File.SetUnixFileMode(output.SafeFileHandle, File.GetUnixFileMode(input.File.SafeFileHandle));
                }
            output.Flush(flushToDisk: true);
            }
        // Read the staged bytes before committing, catching codec/finalization errors
        // while the original pathname still refers to the untouched archive.
        PluginResponse response;
        using (ArchiveInput validation = new ArchiveInput(stage.Path)) {
            response = TarIndex.Read(validation, archivePath, cancellation).Response();
            }
        cancellation.Check();
        if (input is not null) {
            TarPaths.RequireFile(archivePath);
            FileInfo current = new FileInfo(archivePath);
            if (current.Length != originalLength || current.LastWriteTimeUtc != originalTime) {
                throw new IOException("The archive changed while it was being edited.");
                }
            if (OperatingSystem.IsWindows()) {
                input.Dispose();
                }
            }
        stage.Commit(overwrite: exists);
        return response;
        }

    private static Dictionary<string, PlannedEntry> Plan(string archivePath, TarIndex? original,
        PluginRequest request, bool standalone, TarCancellation cancellation) {
        Dictionary<string, PlannedEntry> entries = new Dictionary<string, PlannedEntry>(StringComparer.Ordinal);
        if (original is not null) {
            foreach (TarRecord entry in original.Entries.Values) {
                entries.Add(entry.Path, new PlannedEntry(entry));
                }
            }
        string[] sources = request.Sources ?? [];
        if (standalone && request.Operation is "add" or "delete") {
            throw new NotSupportedException("Standalone gzip contains one file; use replace or create instead.");
            }
        if (request.Operation == "delete") {
            string[] selected = request.EntryPaths ?? [];
            if (selected.Length == 0 || selected.Length > PluginProtocol.MaxEntries) {
                throw new InvalidDataException("Select at least one archive entry to delete.");
                }
            HashSet<string> removed = new HashSet<string>(StringComparer.Ordinal);
            foreach (string path in selected) {
                cancellation.Check();
                TarPaths.ValidateEntryPath(path);
                string prefix = path + "/";
                string[] matches = entries.Keys.Where(name => name == path || name.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
                if (matches.Length == 0 && !removed.Contains(path)) {
                    throw new FileNotFoundException($"The selected entry '{path}' does not exist.");
                    }
                foreach (string match in matches) {
                    entries.Remove(match);
                    removed.Add(match);
                    }
                }
            return entries;
            }
        if (request.Operation == "replace") {
            TarPaths.ValidateEntryPath(request.EntryPath);
            if (sources.Length != 1 || !entries.TryGetValue(request.EntryPath!, out PlannedEntry? existing)
                || existing.Record.IsDirectory) {
                throw new InvalidDataException("Replace requires one existing file and one source file.");
                }
            string source = SourcePath(sources[0], archivePath);
            TarPaths.RequireFile(source);
            entries[request.EntryPath!] = new PlannedEntry(existing.Record with { Size = new FileInfo(source).Length }, source);
            return entries;
            }
        if (standalone) {
            if (sources.Length != 1 || !string.IsNullOrEmpty(request.Folder)) {
                throw new InvalidDataException("Creating standalone gzip requires exactly one source file and no archive folder.");
                }
            string source = SourcePath(sources[0], archivePath);
            TarPaths.RequireFile(source);
            string name = Path.GetFileNameWithoutExtension(archivePath);
            TarPaths.ValidateEntryPath(name);
            entries.Add(name, new PlannedEntry(new TarRecord(name, new FileInfo(source).Length, false, 0), source));
            return entries;
            }
        if (request.Operation == "add" && sources.Length == 0) {
            throw new InvalidDataException("Adding requires at least one source file or directory.");
            }
        string folder = request.Folder ?? "";
        if (folder.Length > 0) {
            TarPaths.ValidateEntryPath(folder);
            }
        foreach (string sourcePath in sources) {
            cancellation.Check();
            string source = SourcePath(sourcePath, archivePath);
            string name = Path.GetFileName(source);
            AddSource(entries, source, folder.Length == 0 ? name : folder + "/" + name, archivePath, cancellation);
            }
        TarIndex.ValidateTree(entries.ToDictionary(item => item.Key, item => item.Value.Record, StringComparer.Ordinal));
        return entries;
        }

    private static string SourcePath(string path, string archivePath) {
        string source = TarPaths.FullFilePath(path, "source path");
        if (TarPaths.FileSystemComparer.Equals(source, archivePath)
            || (File.Exists(archivePath) && File.Exists(source) && TarPaths.HasSameFileIdentity(source, archivePath))) {
            throw new InvalidDataException("An archive cannot be used as its own source.");
            }
        return source;
        }

    private static void AddSource(Dictionary<string, PlannedEntry> entries, string source, string path,
        string archivePath, TarCancellation cancellation) {
        cancellation.Check();
        TarPaths.ValidateEntryPath(path);
        source = SourcePath(source, archivePath);
        FileAttributes attributes = TarPaths.Inspect(source) ?? throw new FileNotFoundException("A source does not exist.", source);
        bool directory = (attributes & FileAttributes.Directory) != 0;
        if (!directory) {
            TarPaths.RequireFile(source);
            }
        TarRecord record = new TarRecord(path, directory ? 0 : new FileInfo(source).Length, directory, 0,
            OperatingSystem.IsWindows() ? (directory ? 493 : 420) : (int)File.GetUnixFileMode(source) & 511,
            new DateTimeOffset(File.GetLastWriteTimeUtc(source)).ToUnixTimeSeconds());
        if (entries.TryGetValue(path, out PlannedEntry? existing)) {
            if (!directory || !existing.Record.IsDirectory) {
                throw new IOException($"The archive entry '{path}' already exists.");
                }
            }
        else {
            if (entries.Count >= PluginProtocol.MaxEntries) {
                throw new InvalidDataException("The archive contains too many entries.");
                }
            entries.Add(path, new PlannedEntry(record, directory ? null : source));
            }
        if (directory) {
            foreach (string child in Directory.EnumerateFileSystemEntries(source)) {
                AddSource(entries, child, path + "/" + Path.GetFileName(child), archivePath, cancellation);
                }
            }
        }

    private static void WriteTar(Dictionary<string, PlannedEntry> entries, ArchiveInput? input, Stream output,
        TarCancellation cancellation) {
        using TarWriter writer = new TarWriter(output, TarEntryFormat.Pax, leaveOpen: true);
        // A real global PAX header gives even an empty archive a USTAR magic at 257,
        // allowing the host's offset signature matcher to reopen archives we create.
        writer.WriteEntry(new PaxGlobalExtendedAttributesTarEntry(new Dictionary<string, string> {
            ["comment"] = "MNX TAR/gzip",
            }));
        foreach (PlannedEntry planned in entries.Values) {
            cancellation.Check();
            TarRecord record = planned.Record;
            PaxTarEntry entry = new PaxTarEntry(record.IsDirectory ? TarEntryType.Directory : TarEntryType.RegularFile, record.Path) {
                Mode = (UnixFileMode)(record.Mode & 4095),
                ModificationTime = DateTimeOffset.FromUnixTimeSeconds(record.ModifiedSeconds),
                Uid = record.Uid,
                Gid = record.Gid,
                UserName = record.UserName,
                GroupName = record.GroupName,
                };
            if (record.IsDirectory) {
                writer.WriteEntry(entry);
                }
            else if (planned.Source is not null) {
                TarPaths.RequireFile(planned.Source);
                using FileStream source = new FileStream(planned.Source, FileMode.Open, FileAccess.Read, FileShare.Read);
                long expectedLength = source.Length;
                DateTime expectedTime = File.GetLastWriteTimeUtc(source.SafeFileHandle);
                if (expectedLength != record.Size) {
                    throw new IOException("A source file changed while planning the archive.");
                    }
                using CheckedStream checkedSource = new CheckedStream(source, cancellation);
                entry.DataStream = checkedSource;
                writer.WriteEntry(entry);
                if (source.Length != expectedLength || File.GetLastWriteTimeUtc(source.SafeFileHandle) != expectedTime) {
                    throw new IOException("A source file changed while it was being copied.");
                    }
                }
            else {
                using ArchiveSliceStream source = new ArchiveSliceStream(input!, record.Offset, record.Size, cancellation);
                entry.DataStream = source;
                writer.WriteEntry(entry);
                }
            }
        }

    private static void WriteData(PlannedEntry entry, ArchiveInput? input, Stream output, TarCancellation cancellation) {
        if (entry.Source is null) {
            input!.Seek(entry.Record.Offset, cancellation);
            input.CopyTo(output, entry.Record.Size, cancellation);
            return;
            }
        TarPaths.RequireFile(entry.Source);
        using FileStream source = new FileStream(entry.Source, FileMode.Open, FileAccess.Read, FileShare.Read);
        DateTime expectedTime = File.GetLastWriteTimeUtc(source.SafeFileHandle);
        if (source.Length != entry.Record.Size) {
            throw new IOException("The source file changed while planning the archive.");
            }
        using CheckedStream checkedSource = new CheckedStream(source, cancellation);
        checkedSource.CopyTo(output, ArchiveInput.BufferSize);
        if (source.Length != entry.Record.Size || File.GetLastWriteTimeUtc(source.SafeFileHandle) != expectedTime) {
            throw new IOException("The source file changed while it was being copied.");
            }
        }

    private static PluginResponse Extract(string archivePath, ArchiveInput input, TarIndex index,
        PluginRequest request, TarCancellation cancellation) {
        PluginOutput[] outputs = request.Outputs ?? [];
        if (outputs.Length == 0 || outputs.Length > PluginProtocol.MaxEntries) {
            throw new InvalidDataException("The number of requested extraction outputs is invalid.");
            }
        Dictionary<string, Extraction> planned = new Dictionary<string, Extraction>(TarPaths.FileSystemComparer);
        foreach (PluginOutput output in outputs) {
            cancellation.Check();
            if (output is null) {
                throw new InvalidDataException("An extraction output is missing.");
                }
            TarPaths.ValidateEntryPath(output.EntryPath);
            if (!index.Entries.TryGetValue(output.EntryPath, out TarRecord? record)) {
                if (!output.IsDirectory || !index.Entries.Keys.Any(path => path.StartsWith(output.EntryPath + "/", StringComparison.Ordinal))) {
                    throw new FileNotFoundException("The requested archive entry does not exist.", output.EntryPath);
                    }
                record = new TarRecord(output.EntryPath, 0, true, 0);
                }
            if (record.IsDirectory != output.IsDirectory) {
                throw new InvalidDataException("The extraction output type does not match the archive entry.");
                }
            string destination = TarPaths.FullFilePath(output.Destination, "extraction destination");
            CheckDestination(archivePath, destination, record.IsDirectory, request.Overwrite);
            if (!planned.TryAdd(destination, new Extraction(record, destination))) {
                throw new IOException("Multiple entries share an extraction destination.");
                }
            }
        foreach (Extraction item in planned.Values) {
            string? parent = Path.GetDirectoryName(item.Destination);
            while (parent is not null) {
                if (planned.TryGetValue(parent, out Extraction? ancestor) && !ancestor.Record.IsDirectory) {
                    throw new IOException("An extraction file is also used as an output directory.");
                    }
                parent = Path.GetDirectoryName(parent);
                }
            }
        List<StagedFile> stages = new List<StagedFile>();
        try {
            foreach (Extraction item in planned.Values.OrderBy(item => item.Record.Offset)) {
                cancellation.Check();
                CheckDestination(archivePath, item.Destination, item.Record.IsDirectory, request.Overwrite);
                if (item.Record.IsDirectory) {
                    Directory.CreateDirectory(item.Destination);
                    TarPaths.Inspect(item.Destination);
                    continue;
                    }
                Directory.CreateDirectory(Path.GetDirectoryName(item.Destination)!);
                CheckDestination(archivePath, item.Destination, false, request.Overwrite);
                StagedFile stage = new StagedFile(item.Destination);
                stages.Add(stage);
                using FileStream output = stage.Open();
                input.Seek(item.Record.Offset, cancellation);
                input.CopyTo(output, item.Record.Size, cancellation);
                output.Flush(flushToDisk: true);
                }
            foreach (StagedFile stage in stages) {
                cancellation.Check();
                CheckDestination(archivePath, stage.Destination, false, request.Overwrite);
                }
            // Cancellation is checked before publication. Each file is atomically
            // renamed; a filesystem failure during several renames is not a group transaction.
            cancellation.Check();
            foreach (StagedFile stage in stages) {
                CheckDestination(archivePath, stage.Destination, false, request.Overwrite);
                stage.Commit(request.Overwrite);
                }
            return new PluginResponse();
            }
        finally {
            foreach (StagedFile stage in stages) {
                stage.Dispose();
                }
            }
        }

    private static void CheckDestination(string archivePath, string destination, bool directory, bool overwrite) {
        FileAttributes? attributes = TarPaths.Inspect(destination);
        if (TarPaths.FileSystemComparer.Equals(archivePath, destination)
            || (attributes.HasValue && !directory && TarPaths.HasSameFileIdentity(archivePath, destination))) {
            throw new IOException("Extraction cannot overwrite the source archive.");
            }
        if (directory) {
            if (attributes.HasValue && (attributes.Value & FileAttributes.Directory) == 0) {
                throw new IOException("An extraction directory conflicts with an existing file.");
                }
            }
        else {
            TarPaths.CheckOutput(destination, overwrite);
            }
        }
    }
