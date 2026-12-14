# Verification — Linux x64

Executed on 2026-12-14, without launching a desktop GUI or modifying an installed host.

- `./build.sh` — successful Release NativeAOT publish using .NET SDK 10.0.101;
  x64 ISA remains the template's explicit `x86-64-v3`.
- `python3 tests/smoke.py` — **PASS: 81 native ABI operation/assertion groups**.
- GNU `tar` read plugin-written TAR, tar.gz and tgz; the plugin read/edited GNU tar's
  USTAR, GNU-longname and PAX fixtures. System `gzip -t` accepted generated gzip files.
- Native checks covered all supported edits, explicit empty directories, empty TAR
  magic discovery, Unicode/spaces, long names, buffer previews and forward/backward
  positional preview reads. Stale entry sizes and cancelled stream reads failed safely.
- Corrupt checksums, truncated TAR/gzip, traversal, archive links, source/destination
  symlinks and source-archive overwrites were rejected. Cancellation after a sibling
  stage existed preserved archive/output bytes and removed the stage.
- `nm -D` confirmed all seven expected ABI exports: version, request, read entry,
  open stream, positional read, close stream, and release.
- `ldd` listed only platform `libm`, `libc`, and the ELF loader.

Output: `../MNX_Builds/ext.format.tar-gz/linux-x64/ext.format.tar-gz.mnxp`

Windows build script is supplied but Windows compilation/runtime behavior was not tested.
The preview implementation uses source handles and bounded replay; it has no temporary-file
creation path. Compressed preview startup validates the complete stream and backward seeks
can be expensive. Format limitations and metadata preservation are documented in `README.md`.
