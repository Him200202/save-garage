# Save Garage - Copyright (C) 2026 NotHGM - GNU GPL v3 with the additional terms in NOTICE; see LICENSE.
"""The Python half of scripts/package_windows_app.bat.

  package_windows_app.py check-pinned <pinned zip> <sha256>
  package_windows_app.py write-build-json <engine/app.py> <build.json> <shellMin>

This is a real file, never an inline `python -c` in the .bat: cmd.exe does
not quote like a Unix shell (a caret escapes the next character, and \\"
is not an escaped quote), so the inline build.json regex arrived mangled
on the Windows runner and matched nothing (run 48881996503), though the
same text worked on Linux. The .bat now passes only plain quoted paths.

Fail-closed, like the inline code it replaces: check-pinned exits 2 when
the hash is wrong and 1 when the check itself cannot be done (missing or
unreadable file, bad arguments); write-build-json exits 1 and writes
nothing when engine/app.py carries no VERSION line. 0 is the only pass.
"""
import hashlib
import json
import re
import sys
from pathlib import Path


def check_pinned(path, want):
    try:
        h = hashlib.sha256()
        with open(path, 'rb') as f:
            for chunk in iter(lambda: f.read(1024 * 1024), b''):
                h.update(chunk)
    except OSError as e:
        print('pinned 1.55.0 engine could not be read: %s' % e, file=sys.stderr)
        return 1
    got = h.hexdigest()
    print('pinned 1.55.0 sha256', got)
    if got != want:
        print('pinned 1.55.0 sha256 must be %s' % want, file=sys.stderr)
        return 2
    return 0


def write_build_json(app_py, out, shell_min):
    try:
        text = Path(app_py).read_text(encoding='utf-8')
    except (OSError, UnicodeDecodeError) as e:
        print('engine/app.py could not be read: %s' % e, file=sys.stderr)
        return 1
    m = re.search(r"^VERSION = '([^']+)'", text, re.M)
    if m is None:
        print("no VERSION = '...' line in %s" % app_py, file=sys.stderr)
        return 1
    build = {'flavour': 'windows-app', 'version': m.group(1),
             'wockstar': True, 'shellMin': shell_min}
    try:
        Path(out).write_bytes(json.dumps(build).encode('utf-8'))   # bytes: no Windows newline translation, ever
    except OSError as e:
        print('build.json could not be written: %s' % e, file=sys.stderr)
        return 1
    print('build.json', json.dumps(build))
    return 0


def main(argv):
    if len(argv) == 4 and argv[1] == 'check-pinned':
        return check_pinned(argv[2], argv[3])
    if len(argv) == 5 and argv[1] == 'write-build-json':
        return write_build_json(argv[2], argv[3], argv[4])
    print(__doc__, file=sys.stderr)
    return 1


if __name__ == '__main__':
    sys.exit(main(sys.argv))
