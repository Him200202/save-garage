"""Wockstar self-update (1.56.0): fork-only releases, Wockstar's own signing
key, the windows-app desktop build, and fully offline rollback.

Rollback must work even if Save Garage / GitHub / GarlicSaves are gone one
day: the previous build is kept whole on the PC and going back is a local
marker file. The offline test patches every network entry point to raise.
"""
import hashlib
import io
import json
import os
from pathlib import Path
import socket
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


def make_app_zip(version='1.57.0', wockstar=True):
    buf = io.BytesIO()
    build = {'flavour': 'windows-app', 'version': version, 'wockstar': wockstar}
    with zipfile.ZipFile(buf, 'w') as z:
        z.writestr('Wockstar/Wockstar.exe', b'MZ-shell')
        z.writestr('Wockstar/WockstarEngine.exe', b'MZ-engine')
        z.writestr('Wockstar/_internal/engine/app.py', "VERSION = '%s'\n" % version)
        z.writestr('Wockstar/build.json', json.dumps(build))
    return buf.getvalue()


class FakeFetch:
    def __init__(self, files):
        self.files = files          # url -> bytes
        self.urls = []

    def get(self, url, limit, timeout, accept='*/*', sink=None, progress=None, stop=None):
        self.urls.append(url)
        data = self.files[url]
        if sink is not None:
            sink(data)
            return b''
        return data


class ForkAndKeyTests(unittest.TestCase):
    def test_updates_come_from_the_fork_only(self):
        self.assertEqual(updater.REPO, 'Him200202/save-garage')
        src = updater.Source()
        self.assertEqual(src.api, 'https://api.github.com/repos/Him200202/save-garage/releases/latest')
        self.assertTrue(src.file('1.56.0', 'SHA256SUMS.txt').startswith(
            'https://github.com/Him200202/save-garage/releases/download/v1.56.0/'))
        self.assertEqual(updater.notes_url('1.56.0'),
                         'https://github.com/Him200202/save-garage/releases/tag/v1.56.0')
        self.assertIn('Him200202/save-garage', updater.USER_AGENT)
        self.assertNotIn('NotHGM', updater.REPO + updater.NOTES + updater.USER_AGENT)

    def test_pinned_key_is_wockstars_own(self):
        # Fingerprint of the Wockstar release key (private half never in the repo).
        self.assertEqual(hashlib.sha256(updater.PUBLIC_KEY).hexdigest(),
                         'e6ab053aa40571e187b1803e407eee8f8cb2f037dbbe0e58d21118fd877729c8')

    def test_signature_verify_and_reject(self):
        seed = bytes(range(32))
        pub = ed25519.public_key(seed)
        sums = ('%s  Wockstar-1.57.0-windows-x64-app.zip\n' % ('a' * 64)).encode()
        sig = ed25519.sign(seed, sums)
        listed = updater.verified_sums(sums, sig, '1.57.0', key=pub)
        self.assertEqual(listed, {'Wockstar-1.57.0-windows-x64-app.zip': 'a' * 64})
        # A signature by any other key (e.g. upstream's) is refused by the pinned key.
        with self.assertRaises(updater.UpdateError) as cm:
            updater.verified_sums(sums, sig, '1.57.0')
        self.assertEqual(cm.exception.code, 'bad_signature')
        # Tampered sums are refused too.
        with self.assertRaises(updater.UpdateError):
            updater.verified_sums(sums.replace(b'a', b'b', 1), sig, '1.57.0', key=pub)


class WindowsAppStageTests(unittest.TestCase):
    def _layout(self, td):
        inst = Path(td) / 'Wockstar'
        (inst / '_internal').mkdir(parents=True)
        (inst / 'Wockstar.exe').write_bytes(b'MZ-shell')
        (inst / 'WockstarEngine.exe').write_bytes(b'MZ-engine')
        build = {'flavour': 'windows-app', 'version': '1.56.0', 'wockstar': True}
        (inst / 'build.json').write_text(json.dumps(build))
        return updater.Layout(inst / '_internal', mode='install', why=None, flavour='windows-app',
                              install=inst, build=build, desktop=True)

    def test_detect_windows_app(self):
        with tempfile.TemporaryDirectory() as td:
            layout = self._layout(td)
            got = updater.detect(layout.root, '1.56.0', True, platform='windows',
                                 executable=str(layout.install / 'WockstarEngine.exe'), frozen=True)
            self.assertEqual((got.mode, got.flavour, got.version), ('install', 'windows-app', '1.56.0'))

    def test_stage_downloads_verifies_and_unpacks(self):
        with tempfile.TemporaryDirectory() as td:
            layout = self._layout(td)
            seed = bytes(range(32))
            pub = ed25519.public_key(seed)
            blob = make_app_zip('1.57.0')
            name = 'Wockstar-1.57.0-windows-x64-app.zip'
            sums = ('%s  %s\n' % (hashlib.sha256(blob).hexdigest(), name)).encode()
            src = updater.Source()
            fetch = FakeFetch({
                src.file('1.57.0', updater.SUMS): sums,
                src.file('1.57.0', updater.SIG): ed25519.sign(seed, sums),
                src.file('1.57.0', name): blob,
            })
            rel = {'version': '1.57.0', 'assets': {updater.SUMS: len(sums), updater.SIG: 64, name: len(blob)}}
            upd = Path(td) / 'update'
            result = updater.stage(fetch, src, layout, rel, upd, key=pub)
            self.assertEqual(result, 'ready')
            self.assertTrue(all('Him200202/save-garage' in u for u in fetch.urls))
            staged = upd / 'staged'
            self.assertTrue((staged / 'Wockstar' / 'WockstarEngine.exe').is_file())
            self.assertTrue((staged / 'Wockstar' / '_internal').is_dir())
            info = updater.staged_info(upd, layout)
            self.assertEqual(info['version'], '1.57.0')

    def test_stage_refuses_non_wockstar_package(self):
        with tempfile.TemporaryDirectory() as td:
            layout = self._layout(td)
            seed = bytes(range(32))
            blob = make_app_zip('1.57.0', wockstar=False)
            name = 'Wockstar-1.57.0-windows-x64-app.zip'
            sums = ('%s  %s\n' % (hashlib.sha256(blob).hexdigest(), name)).encode()
            src = updater.Source()
            fetch = FakeFetch({
                src.file('1.57.0', updater.SUMS): sums,
                src.file('1.57.0', updater.SIG): ed25519.sign(seed, sums),
                src.file('1.57.0', name): blob,
            })
            rel = {'version': '1.57.0', 'assets': {updater.SUMS: len(sums), updater.SIG: 64, name: len(blob)}}
            with self.assertRaises(updater.UpdateError) as cm:
                updater.stage(fetch, src, layout, rel, Path(td) / 'update', key=ed25519.public_key(seed))
            self.assertEqual(cm.exception.code, 'bad_package')


class OfflineRollbackTests(unittest.TestCase):
    def _previous(self, upd, version='1.55.0'):
        prev = upd / 'previous'
        (prev / '_internal').mkdir(parents=True)
        (prev / 'Wockstar.exe').write_bytes(b'MZ-shell')
        (prev / 'WockstarEngine.exe').write_bytes(b'MZ-engine')
        (prev / 'build.json').write_text(json.dumps(
            {'flavour': 'windows-app', 'version': version, 'wockstar': True}))
        (prev / 'previous.json').write_text(json.dumps({'version': version}))

    def test_rollback_marker_is_fully_offline(self):
        with tempfile.TemporaryDirectory() as td:
            upd = Path(td) / 'update'
            self._previous(upd)
            boom = AssertionError('network used during offline rollback')
            with mock.patch.object(updater.Fetcher, 'get', side_effect=boom), \
                    mock.patch.object(socket, 'create_connection', side_effect=boom), \
                    mock.patch.object(socket.socket, 'connect', side_effect=boom), \
                    mock.patch.object(subprocess, 'Popen', side_effect=boom), \
                    mock.patch.object(updater, 'latest_release', side_effect=boom):
                self.assertEqual(updater.previous_version(upd), '1.55.0')
                self.assertEqual(updater.request_rollback(upd), '1.55.0')
            marker = json.loads((upd / 'rollback.json').read_text())
            self.assertEqual(marker['kind'], 'rollback')
            self.assertEqual(marker['to'], '1.55.0')

    def test_rollback_without_previous_is_refused_offline(self):
        with tempfile.TemporaryDirectory() as td:
            upd = Path(td) / 'update'
            upd.mkdir()
            self.assertIsNone(updater.previous_version(upd))
            with self.assertRaises(updater.UpdateError) as cm:
                updater.request_rollback(upd)
            self.assertEqual(cm.exception.code, 'no_previous')
            self.assertFalse((upd / 'rollback.json').exists())

    def test_current_metadata_kept_locally(self):
        with tempfile.TemporaryDirectory() as td:
            upd = Path(td) / 'update'
            layout = updater.Layout(Path(td), mode='install', flavour='windows-app',
                                    build={'flavour': 'windows-app', 'version': '1.56.0', 'wockstar': True})
            updater.record_current(upd, layout)
            cur = json.loads((upd / 'current.json').read_text())
            self.assertEqual(cur['version'], '1.56.0')
            self.assertTrue(cur['build']['wockstar'])


if __name__ == '__main__':
    unittest.main()
