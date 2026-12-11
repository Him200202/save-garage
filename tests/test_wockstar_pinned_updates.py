"""Fixed shell + pinned 1.55.0 + future updates (1.58.0).

The engine half is the real engine/updater.py, driven with fake signed
releases (a temp Ed25519 key; the real private key is never read). The shell
half is C# with no test project, so the harness below mirrors
UpdateManager's documented swap -- with Items parsed out of Program.cs
itself, so putting Wockstar.exe or pinned/ back into Items fails here. It
proves the file layout and the markers; the C# itself is only proven on
Windows.
"""
import hashlib
import io
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest import mock
import zipfile

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / 'engine'))

import ed25519
import updater

PROGRAM = (ROOT / 'desktop' / 'WockstarShell' / 'Program.cs').read_text()
ITEMS = re.findall(r'"([^"]+)"', re.search(r'string\[\] Items = \{([^}]*)\}', PROGRAM).group(1))
SHELL = b'MZ-the-fixed-1.58.0-shell'
SEED = b'the-installed-pinned-seed-bytes'
SEED_KEY = bytes(range(32))
PUB = ed25519.public_key(SEED_KEY)


def app_zip(version, shell_min='1.58.0', pinned=True):
    """A release zip as CI makes it, with a DIFFERENT shell and seed in it:
    an in-app update must ignore both."""
    buf = io.BytesIO()
    build = {'flavour': 'windows-app', 'version': version, 'wockstar': True, 'shellMin': shell_min}
    with zipfile.ZipFile(buf, 'w') as z:
        z.writestr('Wockstar/Wockstar.exe', b'MZ-a-newer-shell-' + version.encode())
        z.writestr('Wockstar/WockstarEngine.exe', b'MZ-engine-' + version.encode())
        z.writestr('Wockstar/_internal/engine/app.py', "VERSION = '%s'\n" % version)
        z.writestr('Wockstar/build.json', json.dumps(build))
        if pinned:
            z.writestr('Wockstar/pinned/' + updater.PINNED_ZIP, b'a-seed-from-the-zip-' + version.encode())
    return buf.getvalue()


class FakeFetch:
    def __init__(self, files, cut=None):
        self.files, self.cut = files, cut   # cut: a url whose download dies half way

    def get(self, url, limit, timeout, accept='*/*', sink=None, progress=None, stop=None):
        data = self.files[url]
        if url == self.cut:
            if sink is not None:
                sink(data[:len(data) // 2])
            raise updater.UpdateError('network', 'curl exit 56: connection reset')
        if sink is not None:
            sink(data)
            return b''
        return data


def release(version, blob=None, signed=True, **kw):
    """(fetch, source, rel) for a fake signed fork release of `version`."""
    blob = app_zip(version, **kw) if blob is None else blob
    name = 'Wockstar-%s-windows-x64-app.zip' % version
    sums = ('%s  %s\n' % (hashlib.sha256(blob).hexdigest(), name)).encode()
    src = updater.Source()
    files = {src.file(version, name): blob}
    assets = {name: len(blob)}
    if signed:
        files[src.file(version, updater.SUMS)] = sums
        files[src.file(version, updater.SIG)] = ed25519.sign(SEED_KEY, sums)
        assets.update({updater.SUMS: len(sums), updater.SIG: 64})
    api = {'draft': False, 'prerelease': False, 'tag_name': 'v' + version, 'name': version, 'body': '',
           'assets': [{'name': n, 'size': s, 'state': 'uploaded'} for n, s in assets.items()]}
    files[src.api] = json.dumps(api).encode()
    return FakeFetch(files), src, {'version': version, 'assets': assets}


def tree_hashes(d):
    return {str(p.relative_to(d)): hashlib.sha256(p.read_bytes()).hexdigest()
            for p in sorted(Path(d).rglob('*')) if p.is_file()}


# ---- the shell, mirrored from UpdateManager (Items above is Program.cs's own)
def copy_item(src, dst):
    if Path(src).is_dir():
        shutil.copytree(src, dst, dirs_exist_ok=True)
    elif Path(src).is_file():
        Path(dst).parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(src, dst)


def snapshot(install, dest, version, meta='previous.json'):
    tmp = Path(str(dest) + '.new')
    shutil.rmtree(tmp, ignore_errors=True)
    tmp.mkdir(parents=True)
    for item in ITEMS:
        copy_item(Path(install) / item, tmp / item)
    (tmp / meta).write_text(json.dumps({'version': version}))
    shutil.rmtree(dest, ignore_errors=True)
    tmp.rename(dest)


def swap_in(install, src):
    for item in ITEMS:
        if not (Path(src) / item).exists():
            continue
        if item == '_internal':
            shutil.rmtree(Path(install) / item, ignore_errors=True)
        copy_item(Path(src) / item, Path(install) / item)


def shell_apply_staged(install, upd):
    """Prepare's staged path: verify every staged hash, journal, snapshot
    previous, swap Items in, commit."""
    staged = json.loads((upd / 'staged' / 'staged.json').read_text())
    for rel, want in staged['files'].items():
        assert hashlib.sha256((upd / 'staged' / rel).read_bytes()).hexdigest() == want, rel
    current = json.loads((install / 'build.json').read_text())['version']
    (upd / 'journal.json').write_text(json.dumps(
        {'kind': 'update', 'from': current, 'to': staged['version'], 'phase': 'swapping'}))
    snapshot(install, upd / 'previous', current)
    swap_in(install, upd / 'staged' / 'Wockstar')
    (upd / 'journal.json').unlink()             # healthy: CommitTrial
    shutil.rmtree(upd / 'staged')
    return staged['version']


class Install(unittest.TestCase):
    def setUp(self):
        self.td = tempfile.TemporaryDirectory()
        self.addCleanup(self.td.cleanup)
        td = Path(self.td.name)
        self.install, self.data = td / 'Wockstar', td / 'data' / 'Wockstar'
        self.upd = self.data / 'update'
        self.upd.mkdir(parents=True)
        (self.install / '_internal' / 'engine').mkdir(parents=True)
        (self.install / 'Wockstar.exe').write_bytes(SHELL)
        (self.install / 'WockstarEngine.exe').write_bytes(b'MZ-engine-1.58.0')
        (self.install / '_internal' / 'engine' / 'app.py').write_text("VERSION = '1.58.0'\n")
        (self.install / '_internal' / 'stale-1.58.txt').write_text('gone after an update')
        (self.install / 'build.json').write_text(json.dumps(
            {'flavour': 'windows-app', 'version': '1.58.0', 'wockstar': True, 'shellMin': '1.58.0'}))
        (self.install / 'pinned').mkdir()
        (self.install / 'pinned' / updater.PINNED_ZIP).write_bytes(SEED)
        pin = self.data / 'versions' / updater.PINNED_ID
        (pin / '_internal').mkdir(parents=True)
        (pin / 'WockstarEngine.exe').write_bytes(b'MZ-engine-1.55.0')
        (pin / '_internal' / 'app.py').write_text("VERSION = '1.55.0'\n")
        (self.data / 'versions' / (updater.PINNED_ID + '.json')).write_text('{}')
        (self.data / 'config.json').write_text(json.dumps({'autoUpdate': True}))
        self.pin_before = tree_hashes(self.data / 'versions')
        env = mock.patch.dict(os.environ, {'WOCKSTAR_SHELL': 'windows/1.58.0',
                                           'XDG_DATA_HOME': str(td / 'data')})
        env.start()
        self.addCleanup(env.stop)

    def layout(self, version='1.58.0'):
        got = updater.detect(self.install / '_internal', version, True, platform='windows',
                             executable=str(self.install / 'WockstarEngine.exe'), frozen=True)
        self.assertEqual((got.mode, got.flavour, got.version), ('install', 'windows-app', version))
        return got

    def assert_shell_and_pin_untouched(self):
        self.assertEqual((self.install / 'Wockstar.exe').read_bytes(), SHELL)
        self.assertEqual((self.install / 'pinned' / updater.PINNED_ZIP).read_bytes(), SEED)
        self.assertEqual(tree_hashes(self.data / 'versions'), self.pin_before)
        pin = self.data / 'versions' / updater.PINNED_ID
        self.assertTrue((pin / 'WockstarEngine.exe').is_file() and (pin / '_internal').is_dir())


class FutureUpdateTests(Install):
    def test_items_never_hold_the_shell_or_the_pin(self):
        self.assertEqual(ITEMS, ['WockstarEngine.exe', '_internal', 'build.json'])

    def test_two_future_updates_rollback_and_journal_keep_shell_and_pin(self):
        # 1.58 -> 1.59.0 (zip carries a shell and a pinned/ seed: both ignored)
        fetch, src, rel = release('1.59.0')
        self.assertEqual(updater.stage(fetch, src, self.layout(), rel, self.upd, key=PUB), 'ready')
        self.assertEqual(shell_apply_staged(self.install, self.upd), '1.59.0')
        self.assertEqual((self.install / 'WockstarEngine.exe').read_bytes(), b'MZ-engine-1.59.0')
        self.assertFalse((self.install / '_internal' / 'stale-1.58.txt').exists())
        self.assert_shell_and_pin_untouched()
        self.layout('1.59.0')                   # recognised again, so it can update again

        # 1.59 -> 1.75.0, much newer and with NO pinned/ in the zip at all:
        # the installed pin must not depend on an update carrying one
        fetch, src, rel = release('1.75.0', pinned=False)
        self.assertEqual(updater.stage(fetch, src, self.layout('1.59.0'), rel, self.upd, key=PUB), 'ready')
        self.assertEqual(shell_apply_staged(self.install, self.upd), '1.75.0')
        self.assert_shell_and_pin_untouched()
        self.layout('1.75.0')
        self.assertEqual(updater.previous_version(self.upd), '1.59.0')
        self.assertFalse((self.upd / 'previous' / 'Wockstar.exe').exists())

        # offline rollback to 1.59.0, the shell's way (redo becomes previous)
        snapshot(self.install, self.upd / 'redo', '1.75.0')
        swap_in(self.install, self.upd / 'previous')
        shutil.rmtree(self.upd / 'previous')
        (self.upd / 'redo').rename(self.upd / 'previous')
        self.layout('1.59.0')
        self.assert_shell_and_pin_untouched()

        # a crash mid-swap: journal left, engine torn; recovery puts previous back
        (self.upd / 'journal.json').write_text(json.dumps({'kind': 'update', 'to': '1.76.0'}))
        (self.install / 'WockstarEngine.exe').write_bytes(b'torn')
        swap_in(self.install, self.upd / 'previous')
        (self.upd / 'journal.json').unlink()
        self.layout('1.75.0')
        self.assert_shell_and_pin_untouched()

    def test_unsigned_is_refused_and_nothing_is_staged(self):
        fetch, src, rel = release('1.59.0', signed=False)
        with self.assertRaises(updater.UpdateError) as cm:
            updater.stage(fetch, src, self.layout(), rel, self.upd, key=PUB)
        self.assertEqual(cm.exception.code, 'unsigned')
        self.assertFalse((self.upd / 'staged').exists())

    def test_interrupted_download_is_not_staged_and_retry_succeeds(self):
        fetch, src, rel = release('1.59.0')
        fetch.cut = src.file('1.59.0', 'Wockstar-1.59.0-windows-x64-app.zip')
        with self.assertRaises(updater.UpdateError) as cm:
            updater.stage(fetch, src, self.layout(), rel, self.upd, key=PUB)
        self.assertEqual(cm.exception.code, 'network')
        self.assertFalse((self.upd / 'staged').exists())
        self.assertEqual(list(self.upd.glob('incoming-*')), [])   # no partial file left behind
        fetch.cut = None
        self.assertEqual(updater.stage(fetch, src, self.layout(), rel, self.upd, key=PUB), 'ready')

    def test_shell_min_too_new_is_manual_never_staged(self):
        fetch, src, rel = release('1.59.0', shell_min='1.60.0')
        self.assertEqual(updater.stage(fetch, src, self.layout(), rel, self.upd, key=PUB), 'manual_shell')
        self.assertFalse((self.upd / 'staged').exists())
        # and the page is told why, in its own words (error 'shell', download by hand)
        u = updater.Updater('1.58.0', self.layout(), fetch=fetch, source=src, key=PUB)
        u.check(manual=True)
        p = u.public()
        self.assertEqual((p['status'], p['error'], p['action']), ('available', 'shell', 'download'))
        self.assertIn('Download it manually', (ROOT / 'ui' / 'app.js').read_text())

    def test_offline_check_fails_plainly_and_a_skip_is_only_that_version(self):
        class Offline:
            def get(self, *a, **kw):
                raise updater.UpdateError('network', 'curl exit 6: could not resolve host')
        u = updater.Updater('1.58.0', self.layout(), fetch=Offline(), source=updater.Source(), key=PUB)
        u.check(manual=True)
        self.assertEqual((u.public()['status'], u.public()['latest']), ('check_failed', None))
        self.assert_shell_and_pin_untouched()
        # skipping 1.59.0 never blocks a much newer release
        fetch, src, _ = release('1.75.0')
        u = updater.Updater('1.58.0', self.layout(), fetch=fetch, source=src, key=PUB, skip='1.59.0')
        u.check(manual=True)
        self.assertEqual((u.public()['status'], u.public()['latest']), ('ready', '1.75.0'))


class SwitchTests(Install):
    def test_current_to_pinned_and_back(self):
        layout = self.layout()
        self.assertEqual(updater.pinned_state(self.upd, layout),
                         {'available': True, 'version': '1.55.0', 'active': 'current'})
        self.assertEqual(updater.request_pinned(self.upd, layout), '1.55.0')
        self.assertEqual(json.loads((self.upd / 'active.json').read_text())['active'], 'pinned-1.55.0')
        self.assertEqual(json.loads((self.upd / 'config-before-switch.json').read_text()),
                         {'autoUpdate': True})
        self.assertEqual(updater.active_version(self.upd), 'pinned-1.55.0')
        updater.set_active(self.upd, 'current')     # what the Version menu writes
        self.assertEqual(updater.active_version(self.upd), 'current')
        (self.upd / 'active.json').write_text('{"active": "something-else"}')
        self.assertEqual(updater.active_version(self.upd), 'current')   # a bad marker never strands the app
        self.assert_shell_and_pin_untouched()

    def test_no_pin_is_refused(self):
        shutil.rmtree(self.data / 'versions')
        shutil.rmtree(self.install / 'pinned')
        with self.assertRaises(updater.UpdateError) as cm:
            updater.request_pinned(self.upd, self.layout())
        self.assertEqual(cm.exception.code, 'no_pinned')
        self.assertFalse((self.upd / 'active.json').exists())


class ShippedPiecesTests(unittest.TestCase):
    def test_the_real_pinned_payload_and_one_hash_everywhere(self):
        seed = ROOT / 'pinned' / updater.PINNED_ZIP
        self.assertEqual(seed.stat().st_size, 32387022)
        self.assertEqual(hashlib.sha256(seed.read_bytes()).hexdigest(), updater.PINNED_ZIP_SHA256)
        with zipfile.ZipFile(seed) as z:
            names = [i.filename for i in z.infolist() if not i.is_dir()]
        self.assertIn('WockstarEngine.exe', names)
        self.assertTrue(all(n == 'WockstarEngine.exe' or n.startswith('_internal/') for n in names))
        for f in ('desktop/WockstarShell/Program.cs', 'scripts/package_windows_app.bat',
                  '.github/workflows/build-windows-exe.yml', 'pinned/README.md'):
            self.assertIn(updater.PINNED_ZIP_SHA256, (ROOT / f).read_text(), f)

    def test_shell_version_and_the_always_there_menu(self):
        self.assertIn('Version = "1.58.0"', PROGRAM)
        self.assertIn('<Version>1.58.0</Version>',
                      (ROOT / 'desktop/WockstarShell/WockstarShell.csproj').read_text())
        for want in ('MenuStrip', '"Version"', 'webview2-1.55.0', 'VerifyStaged', 'EnsurePinned',
                     'config-before-switch.json', 'Str(apply, "to") == stagedVersion',
                     'Newer(shellMin, Program.Version)'):
            self.assertIn(want, PROGRAM)
        self.assertNotIn('Wockstar.exe.old-" + Environment.ProcessId', PROGRAM)   # no shell swap left
        app = (ROOT / 'engine' / 'app.py').read_text()
        self.assertIn("'/api/update/pinned'", app)
        self.assertIn('update-pinned', (ROOT / 'ui' / 'app.js').read_text())

    def test_ci_gate_passes_the_real_layout_and_fails_a_drifted_one(self):
        lines = (ROOT / '.github/workflows/build-windows-exe.yml').read_text().splitlines()
        start = next(i for i, l in enumerate(lines) if l.strip().startswith('import hashlib, json, os'))
        block = []
        for l in lines[start:]:
            if l.strip() and not l.startswith(' ' * 10):
                break
            block.append(l[10:] if l.strip() else '')
        script = '\n'.join(block)
        with tempfile.TemporaryDirectory() as td:
            td = Path(td)
            (td / 'engine').mkdir()
            (td / 'engine' / 'app.py').write_text("VERSION = '1.58.0'\n")
            for mod in ('updater.py', 'ed25519.py'):   # the gate runs the REAL parse_sums
                shutil.copy(ROOT / 'engine' / mod, td / 'engine' / mod)
            shutil.copytree(ROOT / 'desktop', td / 'desktop')
            rel = td / 'build_out' / 'release'
            rel.mkdir(parents=True)
            name = 'Wockstar-1.58.0-windows-x64-app.zip'

            def make(pinned):
                with zipfile.ZipFile(rel / name, 'w', zipfile.ZIP_STORED) as z:
                    z.writestr('Wockstar/Wockstar.exe', SHELL)
                    z.writestr('Wockstar/WockstarEngine.exe', b'MZ-engine')
                    z.writestr('Wockstar/_internal/engine/app.py', "VERSION = '1.58.0'\n")
                    z.writestr('Wockstar/build.json', json.dumps(
                        {'flavour': 'windows-app', 'version': '1.58.0', 'wockstar': True,
                         'shellMin': '1.58.0'}))
                    if pinned:
                        z.write(ROOT / 'pinned' / updater.PINNED_ZIP,
                                'Wockstar/pinned/' + updater.PINNED_ZIP)
                digest = hashlib.sha256((rel / name).read_bytes()).hexdigest()
                (rel / 'SHA256SUMS.txt').write_bytes(('%s  %s\n' % (digest, name)).encode('ascii'))
                return digest

            def gate():
                return subprocess.run([sys.executable, '-c', script], cwd=td, capture_output=True,
                                      text=True, env=dict(os.environ, GITHUB_REF='refs/tags/v1.58.0'))
            digest = make(pinned=True)
            ok = gate()
            self.assertEqual(ok.returncode, 0, ok.stdout + ok.stderr)
            # The first 1.58.0 release: CRLF sums from a Windows text write.
            # The updater tolerates it now, but CI must still refuse to ship it.
            (rel / 'SHA256SUMS.txt').write_bytes(('%s  %s\r\n' % (digest, name)).encode('ascii'))
            crlf = gate()
            self.assertEqual(crlf.returncode, 1, crlf.stdout + crlf.stderr)
            self.assertIn('LF-only', crlf.stdout)
            (rel / 'SHA256SUMS.txt').write_bytes(('%s  %s\n' % ('a' * 64, name)).encode('ascii'))
            wrong = gate()
            self.assertEqual(wrong.returncode, 1, wrong.stdout + wrong.stderr)
            self.assertIn('real SHA-256', wrong.stdout)
            (rel / 'SHA256SUMS.txt').write_bytes(b'not a sums line\n')
            junk = gate()
            self.assertEqual(junk.returncode, 1, junk.stdout + junk.stderr)
            self.assertIn('parse_sums refuses', junk.stdout)
            make(pinned=False)
            bad = gate()
            self.assertEqual(bad.returncode, 1)
            self.assertIn('pinned', bad.stdout)

    def test_parse_sums_crlf_tolerated_nothing_else_loosened(self):
        name = 'Wockstar-1.58.0-windows-x64-app.zip'
        line = '%s  %s' % ('a' * 64, name)
        want = ('1.58.0', {name: 'a' * 64})
        self.assertEqual(updater.parse_sums((line + '\n').encode()), want)
        self.assertEqual(updater.parse_sums((line + '\r\n').encode()), want)   # the shipped bug
        two = line + '\r\n' + '%s  Wockstar-1.58.0-macos.zip\r\n' % ('b' * 64)
        self.assertEqual(updater.parse_sums(two.encode())[0], '1.58.0')
        for bad in (line + '\r',                       # lone CR
                    line + '\r\r\n',                   # CR before CRLF
                    line + ' \n',                      # trailing space
                    line.upper().replace('WOCKSTAR', 'Wockstar') + '\n',   # upper-case hash
                    '%s  %s\n' % ('a' * 63, name),      # short hash
                    '%s  SaveGarage-1.58.0-windows-x64.zip\n' % ('a' * 64),
                    '%s  Wockstar-1.58-windows-x64-app.zip\n' % ('a' * 64),
                    line + '\n' + '%s  Wockstar-1.59.0-macos.zip\n' % ('b' * 64),  # two versions
                    line + '\n' + line + '\n',            # duplicate
                    '', '\n', line + '\n\n'):
            with self.assertRaises(updater.UpdateError, msg=repr(bad)):
                updater.parse_sums(bad.encode())

    def test_workflow_sums_step_writes_lf_only_bytes(self):
        y = (ROOT / '.github/workflows/build-windows-exe.yml').read_text()
        # On Linux a text write is LF too, so pin the bytes write itself:
        # write_text on the Windows runner is exactly what shipped CRLF.
        self.assertIn('write_bytes(f"{digest}  {name}\\n".encode("ascii"))', y)
        self.assertNotIn('SHA256SUMS.txt").write_text', y)
        lines = y.splitlines()
        start = next(i for i, l in enumerate(lines)
                     if l.strip().startswith('import hashlib, os, re, sys, zipfile'))
        block = []
        for l in lines[start:]:
            if l.strip() and not l.startswith(' ' * 10):
                break
            block.append(l[10:] if l.strip() else '')
        with tempfile.TemporaryDirectory() as td:
            td = Path(td)
            (td / 'engine').mkdir()
            (td / 'engine' / 'app.py').write_text("VERSION = '1.58.0'\n")
            src = td / 'build_out' / 'dist' / 'Wockstar'
            src.mkdir(parents=True)
            (src / 'Wockstar.exe').write_bytes(b'MZ-shell')
            env = td / 'github_env.txt'
            ran = subprocess.run([sys.executable, '-c', '\n'.join(block)], cwd=td,
                                 capture_output=True, text=True,
                                 env=dict(os.environ, GITHUB_ENV=str(env)))
            self.assertEqual(ran.returncode, 0, ran.stdout + ran.stderr)
            data = (td / 'build_out' / 'release' / 'SHA256SUMS.txt').read_bytes()
            self.assertNotIn(b'\r', data)
            self.assertTrue(data.endswith(b'\n'))
            name = 'Wockstar-1.58.0-windows-x64-app.zip'
            digest = hashlib.sha256((td / 'build_out' / 'release' / name).read_bytes()).hexdigest()
            self.assertEqual(updater.parse_sums(data), ('1.58.0', {name: digest}))

    def test_packaging_helper_and_no_inline_python_in_the_bat(self):
        # Run 48881996503: cmd.exe quoting mangled an inline `python -c`
        # regex in the .bat so it matched nothing on Windows. The .bat may
        # only call the helper file with quoted paths.
        bat = (ROOT / 'scripts' / 'package_windows_app.bat').read_text()
        self.assertIsNone(re.search(r'(?m)^python -c ', bat))
        self.assertEqual(len(re.findall(r'(?m)^python ".*package_windows_app\.py" ', bat)), 2)
        helper = [sys.executable, str(ROOT / 'scripts' / 'package_windows_app.py')]
        seed = ROOT / 'pinned' / updater.PINNED_ZIP

        def run(*args):
            return subprocess.run(helper + [str(a) for a in args],
                                  capture_output=True, text=True)
        ok = run('check-pinned', seed, updater.PINNED_ZIP_SHA256)
        self.assertEqual(ok.returncode, 0, ok.stdout + ok.stderr)
        self.assertIn(updater.PINNED_ZIP_SHA256, ok.stdout)
        wrong = run('check-pinned', seed, '0' * 64)
        self.assertEqual(wrong.returncode, 2, wrong.stdout + wrong.stderr)
        missing = run('check-pinned', seed.with_name('nope.zip'), updater.PINNED_ZIP_SHA256)
        self.assertEqual(missing.returncode, 1)
        with tempfile.TemporaryDirectory() as td:
            out = Path(td) / 'build.json'
            made = run('write-build-json', ROOT / 'engine' / 'app.py', out, '1.58.0')
            self.assertEqual(made.returncode, 0, made.stdout + made.stderr)
            self.assertEqual(out.read_text(), json.dumps(
                {'flavour': 'windows-app', 'version': '1.58.0',
                 'wockstar': True, 'shellMin': '1.58.0'}))
            blank = Path(td) / 'app.py'
            blank.write_text('# no version here\n')
            out.unlink()
            refused = run('write-build-json', blank, out, '1.58.0')
            self.assertEqual(refused.returncode, 1)
            self.assertFalse(out.exists())   # fail-closed: nothing written

    def test_upstream_detector_only_opens_an_issue(self):
        y = (ROOT / '.github/workflows/upstream-release-check.yml').read_text()
        self.assertIn('issues: write', y)
        self.assertIn('contents: read', y)
        for never in ('gh release', 'secrets.', 'git push', 'sign_release'):
            self.assertNotIn(never, y)


if __name__ == '__main__':
    unittest.main()
