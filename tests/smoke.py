#!/usr/bin/env python3
"""Focused native-ABI smoke test. Uses isolated temporary files; no desktop or installed host changes."""
import ctypes
import gzip
import hashlib
import io
import json
from pathlib import Path
import subprocess
import sys
import tarfile
import tempfile

PLUGIN = Path(sys.argv[1] if len(sys.argv) > 1 else Path(__file__).resolve().parents[2] / 'MNX_Builds/ext.format.tar-gz/linux-x64/ext.format.tar-gz.mnxp')
lib = ctypes.CDLL(str(PLUGIN))
P = ctypes.c_void_p
I = ctypes.c_int
L = ctypes.c_int64
CANCEL = ctypes.CFUNCTYPE(I, P)
lib.mnx_plugin_abi_version.restype = ctypes.c_uint
lib.mnx_plugin_request.argtypes = [P, I, P, P, ctypes.POINTER(P), ctypes.POINTER(I)]
lib.mnx_plugin_read_entry.argtypes = [P, I, P, P, P, I, ctypes.POINTER(P), ctypes.POINTER(I)]
lib.mnx_plugin_open_entry_stream.argtypes = [P, I, P, P, ctypes.POINTER(P), ctypes.POINTER(P), ctypes.POINTER(I)]
lib.mnx_plugin_read_entry_at.argtypes = [P, L, P, I, P, P, ctypes.POINTER(I)]
lib.mnx_plugin_close_entry_stream.argtypes = [P]
lib.mnx_plugin_release.argtypes = [P]
checks = 0


def payload(operation, **kwargs):
    request = dict(operation=operation, hostVersion='3.0.0', minPluginVersion='1.0.0', maxPluginVersion='2.0.999')
    request.update(kwargs)
    return json.dumps(request).encode()


def decode(status, ptr, size):
    assert status == 0, f'Native status {status}'
    try:
        return json.loads(ctypes.string_at(ptr, size.value))
    finally:
        lib.mnx_plugin_release(ptr)


def invoke(operation, cancel=None, **kwargs):
    raw = payload(operation, **kwargs)
    response, size = P(), I()
    return decode(lib.mnx_plugin_request(raw, len(raw), cancel, None, ctypes.byref(response), ctypes.byref(size)), response, size)


def ok(operation, **kwargs):
    global checks
    result = invoke(operation, **kwargs)
    assert not result.get('error') and not result.get('cancelled'), result
    checks += 1
    return result


def bad(operation, **kwargs):
    global checks
    result = invoke(operation, **kwargs)
    assert result.get('error'), result
    checks += 1
    return result


def listing(archive):
    return {e['path']: e for e in ok('open', archivePath=str(archive))['entries']}


def preview(archive, name, content):
    global checks
    raw = payload('read', archivePath=str(archive), entryPath=name, entrySize=len(content))
    response, size = P(), I()
    wanted = min(len(content), 997)
    buffer = ctypes.create_string_buffer(wanted)
    result = decode(lib.mnx_plugin_read_entry(raw, len(raw), None, None, buffer, wanted, ctypes.byref(response), ctypes.byref(size)), response, size)
    assert not result.get('error'), result
    assert result['bytesRead'] == wanted and buffer.raw == content[:wanted]
    raw = payload('openEntryStream', archivePath=str(archive), entryPath=name, entrySize=len(content))
    stream = P()
    result = decode(lib.mnx_plugin_open_entry_stream(raw, len(raw), None, None, ctypes.byref(stream), ctypes.byref(response), ctypes.byref(size)), response, size)
    assert not result.get('error') and stream.value, result
    try:
        for offset in [0, max(0, len(content) - 123), 13, 0, len(content), len(content) + 100]:
            count = I()
            buffer = ctypes.create_string_buffer(197)
            status = lib.mnx_plugin_read_entry_at(stream, offset, buffer, 197, None, None, ctypes.byref(count))
            assert status == 0
            assert buffer.raw[:count.value] == content[offset:offset + 197]
        cancelled = CANCEL(lambda state: 1)
        count = I()
        assert lib.mnx_plugin_read_entry_at(stream, 0, buffer, 197, cancelled, None, ctypes.byref(count)) == 2
        assert count.value == 0
    finally:
        lib.mnx_plugin_close_entry_stream(stream)
    checks += 1


def native_stream_error(archive, name, wrong_size):
    global checks
    raw = payload('openEntryStream', archivePath=str(archive), entryPath=name, entrySize=wrong_size)
    response, size, stream = P(), I(), P()
    result = decode(lib.mnx_plugin_open_entry_stream(raw, len(raw), None, None, ctypes.byref(stream), ctypes.byref(response), ctypes.byref(size)), response, size)
    assert result.get('error') and not stream.value, result
    checks += 1


def run(*args):
    return subprocess.run(args, check=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE).stdout


assert lib.mnx_plugin_abi_version() == 1
format_info = ok('describe')['format']
assert format_info['version'] == '1.0.0' and format_info['minHostVersion'] == '3.0.0'
assert format_info['versions'][0]['magicOffset'] == 257
assert format_info['extensions'] == ['.tar', '.tgz', '.gz']
ok('negotiate')
bad('negotiate', hostVersion='2.0.0')
bad('negotiate', hostVersion='4.0.0')

with tempfile.TemporaryDirectory(prefix='mnx-tar-smoke-') as temporary:
    root = Path(temporary)
    source = root / 'source ü space'
    source.mkdir()
    (source / 'empty dir').mkdir()
    data = bytes(range(256)) * 1024 + 'hello λ\n'.encode()
    file = source / 'héllo space.bin'
    file.write_bytes(data)
    long_dir = source / ('long-' + 'a' * 140)
    long_dir.mkdir()
    (long_dir / 'unicode λ.txt').write_text('long path data')
    added = root / 'added.txt'
    added.write_bytes(b'added')
    replaced = root / 'replacement.txt'
    replaced.write_bytes(b'replacement bytes\x00\xff')

    for suffix in ['.tar', '.tar.gz', '.tgz']:
        archive = root / ('archive' + suffix)
        created = ok('create', archivePath=str(archive), sources=[str(source)])
        assert len(created['entries']) == 5, created
        entries = listing(archive)
        entry = source.name + '/' + file.name
        assert entries[entry]['size'] == len(data)
        assert entries[source.name + '/empty dir']['isDirectory']
        raw_archive = gzip.decompress(archive.read_bytes()) if suffix != '.tar' else archive.read_bytes()
        assert raw_archive[257:262] == b'ustar'
        preview(archive, entry, data)
        native_stream_error(archive, entry, len(data) + 1)
        dest = root / ('extract' + suffix)
        out = dest / 'result.bin'
        ok('extract', archivePath=str(archive), outputs=[dict(entryPath=entry, destination=str(out)), dict(entryPath=source.name + '/empty dir', destination=str(dest / 'empty'), isDirectory=True)])
        assert out.read_bytes() == data and (dest / 'empty').is_dir()
        bad('extract', archivePath=str(archive), outputs=[dict(entryPath=entry, destination=str(out))])
        ok('add', archivePath=str(archive), sources=[str(added)], folder='new folder')
        ok('replace', archivePath=str(archive), entryPath=entry, sources=[str(replaced)])
        preview(archive, entry, replaced.read_bytes())
        ok('delete', archivePath=str(archive), entryPaths=['new folder', source.name + '/empty dir'])
        assert 'new folder/added.txt' not in listing(archive)
        with tarfile.open(archive) as tf:
            assert tf.extractfile(entry).read() == replaced.read_bytes()
        assert run('tar', '-xOf', str(archive), entry) == replaced.read_bytes()
        if suffix != '.tar':
            run('gzip', '-t', str(archive))
        ok('delete', archivePath=str(archive), entryPaths=[source.name])
        assert not listing(archive)
        empty = gzip.decompress(archive.read_bytes()) if suffix != '.tar' else archive.read_bytes()
        assert empty[257:262] == b'ustar'
        assert not run('tar', '-tf', str(archive))
        ok('add', archivePath=str(archive), sources=[str(added)])
        assert 'added.txt' in listing(archive)

    # GNU tar fixtures verify USTAR prefixes, GNU long names and PAX metadata.
    for mode in ['ustar', 'gnu', 'pax']:
        archive = root / (mode + '.tar')
        selected = [source.name + '/' + file.name] if mode == 'ustar' else [source.name]
        run('tar', '--format=' + mode, '-cf', str(archive), '-C', str(root), *selected)
        assert listing(archive)
        preview(archive, source.name + '/' + file.name, data)
        ok('add', archivePath=str(archive), sources=[str(added)])
        assert run('tar', '-xOf', str(archive), 'added.txt') == b'added'

    # Standalone gzip uses the archive basename, independent of untrusted FNAME.
    standalone = root / 'single.bin.gz'
    ok('create', archivePath=str(standalone), sources=[str(file)])
    assert gzip.decompress(standalone.read_bytes()) == data
    assert set(listing(standalone)) == {'single.bin'}
    preview(standalone, 'single.bin', data)
    ok('replace', archivePath=str(standalone), entryPath='single.bin', sources=[str(replaced)])
    bad('add', archivePath=str(standalone), sources=[str(added)])
    bad('delete', archivePath=str(standalone), entryPaths=['single.bin'])
    run('gzip', '-t', str(standalone))
    system_gzip = root / 'system.gz'
    system_gzip.write_bytes(run('gzip', '-c', str(file)))
    preview(system_gzip, 'system', data)

    # Corruption, traversal, archive links and destination symlinks must fail safely.
    normal = root / 'normal.tar'
    ok('create', archivePath=str(normal), sources=[str(file)])
    normal_bytes = normal.read_bytes()
    corrupt = root / 'checksum.tar'
    damaged = bytearray(normal_bytes)
    damaged[0] ^= 1
    corrupt.write_bytes(damaged)
    bad('open', archivePath=str(corrupt))
    truncated = root / 'truncated.tar'
    truncated.write_bytes(normal_bytes[:1600])
    bad('open', archivePath=str(truncated))
    for name, kind in [('../escape', tarfile.REGTYPE), ('/absolute', tarfile.REGTYPE), ('safe-link', tarfile.SYMTYPE), ('hard-link', tarfile.LNKTYPE)]:
        archive = root / (kind.decode('ascii') + str(len(name)) + '.tar')
        with tarfile.open(archive, 'w', format=tarfile.PAX_FORMAT) as tf:
            item = tarfile.TarInfo(name)
            item.type = kind
            item.linkname = '../../outside'
            item.size = 0
            tf.addfile(item, io.BytesIO())
        bad('open', archivePath=str(archive))
    outside = root / 'outside'
    outside.mkdir()
    linked = root / 'linked'
    linked.symlink_to(outside, target_is_directory=True)
    bad('extract', archivePath=str(normal), outputs=[dict(entryPath=file.name, destination=str(linked / 'payload'))])
    assert not (outside / 'payload').exists()
    bad('create', archivePath=str(root / 'symlink.tar'), sources=[str(linked)])
    bad('extract', archivePath=str(normal), overwrite=True, outputs=[dict(entryPath=file.name, destination=str(normal))])
    for tail in [b'', b'\0\0\0\0']:
        damaged_gzip = root / ('truncated' + str(len(tail)) + '.gz')
        damaged_gzip.write_bytes(standalone.read_bytes()[:-8] + tail)
        bad('open', archivePath=str(damaged_gzip))
    crc_error = root / 'crc.gz'
    damaged = bytearray(standalone.read_bytes())
    damaged[-8] ^= 1
    crc_error.write_bytes(damaged)
    bad('open', archivePath=str(crc_error))

    # Cancel after staging begins: the original and existing extraction output survive.
    large = root / 'large.bin'
    large.write_bytes(bytes(range(256)) * (128 * 1024))
    before = hashlib.sha256(normal.read_bytes()).digest()
    calls = [0]
    stage_seen = [False]
    def cancel_after_scan(state):
        calls[0] += 1
        stage_seen[0] |= bool(list(root.glob('.mnx-tar-*.tmp')))
        return calls[0] > 100
    callback = CANCEL(cancel_after_scan)
    result = invoke('add', archivePath=str(normal), sources=[str(large)], cancel=callback)
    assert result.get('cancelled') and calls[0] > 100 and stage_seen[0], result
    assert hashlib.sha256(normal.read_bytes()).digest() == before
    assert not list(root.glob('.mnx-tar-*.tmp'))
    immediate = CANCEL(lambda state: 1)
    result = invoke('create', archivePath=str(root / 'cancelled.tar'), sources=[str(file)], cancel=immediate)
    assert result.get('cancelled') and not (root / 'cancelled.tar').exists()
    existing_output = root / 'keep.bin'
    existing_output.write_bytes(b'KEEP')
    staged_checks = [0]
    def cancel_during_extract(state):
        if list(root.glob('.mnx-tar-*.tmp')):
            staged_checks[0] += 1
        return staged_checks[0] > 2
    extraction_cancel = CANCEL(cancel_during_extract)
    result = invoke('extract', archivePath=str(normal), outputs=[dict(entryPath=file.name, destination=str(existing_output))], overwrite=True, cancel=extraction_cancel)
    assert result.get('cancelled') and staged_checks[0] > 2 and existing_output.read_bytes() == b'KEEP'
    assert not list(root.glob('.mnx-tar-*.tmp'))
    checks += 3

print(f'PASS: {checks} native ABI operation/assertion groups; GNU tar/gzip interoperability and safety checks.')
