# MNX TAR / gzip plugin

Native MNXP ABI 1 plugin for MNX GUI/CLI hosts **3.0.0–3.0.999**. Plugin release **1.0.0**.
The original request is retained in `README.txt`.

## Supported operations

| Container | List / extract | Create | Add / replace / delete | Buffer preview / random-access stream |
| --- | --- | --- | --- | --- |
| `.tar` | Yes | Yes | Yes | Yes |
| `.tar.gz`, `.tgz` | Yes | Yes | Yes | Yes |
| Standalone `.gz` | Yes, one file | Exactly one source file | Replace only | Yes |

TAR parsing is implemented in C#. It accepts USTAR, POSIX PAX extended/global headers,
GNU long filenames and nonnegative GNU base-256 numeric fields. New TAR archives and
rewrites use the .NET BCL's PAX writer. Gzip uses BCL `GZipStream`; there are no external
archive libraries, executables, or NuGet runtime dependencies.

The host descriptor advertises `.tar`, `.tgz`, and `.gz` because MNX extension descriptors
allow one leading dot. This includes `.tar.gz` through its `.gz` suffix. TAR is detected
with `ustar` at offset 257 and gzip with `1F 8B 08` at offset zero. Both signatures use
separate host archive-version identifiers: `1.0` for TAR, `2.0` for gzip-wrapped data.

Creation chooses TAR for other suffixes, gzip-compressed TAR for `.tar.gz`/`.tgz`, and
single-file gzip for `.gz`. Existing files are identified by their contents. A gzip
payload with a TAR signature is handled as TAR; `.tar.gz`/`.tgz` must contain TAR.
Standalone gzip entry names come from the archive basename without `.gz`; the untrusted
gzip original-filename field is not used. The host receives a restricted action mask
for standalone gzip.

## Streaming and integrity

- Archive payloads use fixed 64 KiB buffers. Listing keeps an entry index, never file
  contents. Opening an archive validates all its headers and payload lengths.
- Preview operations **never extract to temporary files**. Plain TAR reads seek in the
  source file. Gzip streams retain decoder state for forward reads and replay from the
  beginning after backward seeks. Opening a compressed preview validates the whole
  compressed stream first; large archives therefore have a startup/replay cost.
- TAR checksums are validated internally: .NET 10's `TarReader` does not do this.
  Two zero end blocks are required, and nonzero data after them is rejected.
- Gzip CRC32 and modulo-2^32 size are checked independently against its final trailer,
  including detection of missing/truncated trailers. This release supports a single
  gzip member, not concatenated multi-member gzip streams.
- Every created TAR begins with a valid global PAX header, including empty archives.
  This preserves magic-based host discovery after deleting every entry. Externally
  created empty TARs consisting solely of zero blocks have no signature and cannot be
  discovered by the current host matcher, although a direct plugin request can read them.

## Safety and limits

Archive names must be safe relative paths: no traversal, absolute paths, backslashes,
colons, control characters, duplicate names, or file/directory conflicts. Conventional
`./` prefixes and trailing directory slashes are normalized. Existing filesystem
symlinks/reparse points, devices, and nonregular input files are rejected, including
links in parent directories. Extraction never materializes archive symbolic/hard links,
FIFOs, devices, or sparse files: archives containing these entries are rejected.

Archive edits write to an exclusively created sibling file, flush, validate the result,
and atomically rename it into place. Errors and cancellation before commit preserve the
original and clean up the stage. Sources cannot be the archive itself or its hard link.
The original's size and modification time are rechecked before commit. Extraction
stages each regular output before publication; cancellation leaves existing outputs
unchanged. Created directories can remain after a failed/cancelled extraction. Several
output renames are not a transaction: an OS error during publication may leave earlier
outputs committed. Filesystem path checks assume another process is not maliciously
replacing directory components concurrently.

Cancellation is checked during scans, source enumeration, data copying, codec writes,
preview reads, and before commit. Host entry-size expectations are checked on preview
open. Limits match the host: 250,000 entries, 4,096 path characters, 128 path components,
255 characters per component, 64 MiB JSON messages and 512 MiB buffered previews.
TAR extension metadata is limited to 1 MiB per header and 1 MiB of retained global
attributes. Streamed previews have no 512 MiB payload limit.

Rewrites preserve file/directory names, contents, ownership IDs/names, permission bits,
and modification timestamps to whole seconds. They do not preserve arbitrary PAX
attributes, ACLs, xattrs, fractional timestamps, original header layout, or gzip header
metadata. Extraction creates ordinary user-owned files with private staged-file
permissions and does not restore privileged ownership/modes. V7 TAR, sparse entries,
non-UTF-8 names, duplicate entries, negative GNU numeric fields, and concatenated TAR
archives are unsupported. Standalone gzip cannot add/delete entries because it is a
single byte stream, not a directory container.

## Build

Linux needs .NET 10 SDK and the NativeAOT C toolchain (`clang` and platform development
libraries). The compiler pack is pinned to at least 10.0.14, matching existing plugins.

```sh
./build.sh
# Optional: ./build.sh linux-arm64 /absolute/output /absolute/build-work
```

Default plugin: `../MNX_Builds/ext.format.tar-gz/linux-x64/ext.format.tar-gz.mnxp`.
Intermediates remain under `../MNX_Builds/ext.format.tar-gz/.build/`.
The x64 NativeAOT target is explicitly **x86-64-v3**, matching the existing template.

On Windows, run `./build.ps1` from PowerShell with the .NET 10 NativeAOT prerequisites
installed. Optional parameters are `-RuntimeIdentifier`, `-OutputDirectory`, and
`-WorkDirectory`. Default target is `win-x64`. Windows builds have not been tested here.

## Focused verification

```sh
python3 tests/smoke.py
# Or: python3 tests/smoke.py /absolute/path/ext.format.tar-gz.mnxp
```

The test loads the actual NativeAOT ABI with `ctypes`, uses isolated temporary fixtures,
and covers each operation, Unicode/spaces, long names, explicit empty directories,
empty TAR discovery, buffer and forward/backward stream previews, stale sizes,
USTAR/PAX/GNU fixtures, standalone gzip, corrupt/truncated headers/trailers, unsafe
paths/links, cancellation and original preservation. It uses system `tar`/`gzip` only
as independent test oracles. No desktop GUI is launched or installed host modified.

Primary references:

- [POSIX pax archive format](https://pubs.opengroup.org/onlinepubs/9799919799/utilities/pax.html)
- [GNU TAR internals](https://www.gnu.org/software/tar/manual/html_node/Standard.html)
- [RFC 1952: gzip](https://www.rfc-editor.org/rfc/rfc1952)
- [.NET TAR checksum validation version boundary](https://learn.microsoft.com/en-us/dotnet/core/compatibility/core-libraries/11/tar-checksum-validation)

## Host compatibility and build numbering

This revision targets MNXArchiver **3.1** and `mnx` **1.4** (host contract 3.1). `mnxi` does not load archive modules. Release 1.1.0 uses an automatically incremented fourth version component from `BuildNumber.txt`; the native descriptor reports that exact assembly version. A normal project build or publish reserves a new counter. Set `PluginBuildNumber` explicitly only when reproducing an already reserved release across platforms.

## License

GPL-3.0. See [LICENSE](LICENSE).
