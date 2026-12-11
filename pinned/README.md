# Pinned Wockstar 1.55.0

`wockstar-1.55.0-engine.zip` (32,387,022 bytes, SHA-256
`2ff39d7fb6f3a64fa98d56b2cc44ae564f25af7b0b2b891dc17037f11ba35d50`) is the
engine half of the real Wockstar 1.55.0 desktop app: its
`WockstarEngine.exe` and `_internal/` only, at the top level, no
`build.json`. It is kept in this repository on purpose (+32 MB) so every
Windows app build, local or CI, always has it.

`scripts/package_windows_app.bat` copies it into the app folder as
`pinned/wockstar-1.55.0-engine.zip` and fails the build if it is missing or
its hash is wrong. The shell (`desktop/WockstarShell/Program.cs`) checks
that hash again, unpacks it once into
`%LOCALAPPDATA%\Wockstar\versions\pinned-1.55.0`, and offers it forever in
the window's **Version** menu. No update, rollback or crash recovery ever
touches the pinned copy.

Never replace or re-zip this file: 1.55.0 means these exact bytes. The hash
is pinned in the shell, `engine/updater.py`, the packaging script and CI.
