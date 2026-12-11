@echo off
rem Packages the Wockstar desktop app: renames the PyInstaller engine exe and
rem publishes the C# WebView2 shell (desktop\WockstarShell) as Wockstar.exe.
rem Run after scripts\build_windows.bat, on Windows with the .NET 8 SDK.
rem
rem Result in build_out\dist\Wockstar\:
rem   Wockstar.exe        <- the shell: what the user double-clicks (real app window)
rem   WockstarEngine.exe  <- the engine, renamed (byte-identical, only the name changes)
rem   _internal\          <- the engine's bundled Python + libraries
rem   build.json          <- {flavour: windows-app, version, wockstar: true, shellMin} for self-update
rem   pinned\             <- the exact 1.55.0 engine zip (pinned\README.md), kept forever
rem
rem The shell is FIXED: an in-app update never replaces Wockstar.exe, only the
rem engine. shellMin below is the oldest shell that can run this engine; raise
rem it only when the shell protocol really changes, and that release then has
rem to be downloaded by hand (engine\updater.py says so plainly).
cd /d "%~dp0.."
set ROOT=%CD%
set DIST=%ROOT%\build_out\dist\Wockstar
if not exist "%DIST%\Wockstar.exe" (
  echo engine build missing: run scripts\build_windows.bat first
  exit /b 1
)
where dotnet >nul 2>nul
if errorlevel 1 (
  echo .NET 8 SDK not found: install it from https://dotnet.microsoft.com/download
  exit /b 1
)
move /y "%DIST%\Wockstar.exe" "%DIST%\WockstarEngine.exe" >nul
dotnet publish "%ROOT%\desktop\WockstarShell\WockstarShell.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o "%DIST%"
if errorlevel 1 (
  echo shell publish failed: restoring the engine name
  move /y "%DIST%\WockstarEngine.exe" "%DIST%\Wockstar.exe" >nul
  exit /b 1
)
if not exist "%DIST%\Wockstar.exe" (
  echo shell publish produced no Wockstar.exe
  exit /b 1
)
rem The pinned 1.55.0 seed: the build FAILS without it, or with one byte changed.
rem It lives in the repo (pinned\) so every build, local or CI, always has it.
set PINNED=%ROOT%\pinned\wockstar-1.55.0-engine.zip
set PINNED_SHA256=2ff39d7fb6f3a64fa98d56b2cc44ae564f25af7b0b2b891dc17037f11ba35d50
if not exist "%PINNED%" (
  echo pinned 1.55.0 engine missing: %PINNED%
  exit /b 1
)
rem Python, not PowerShell: powershell.exe on the GitHub runner could not
rem load its own modules (Get-FileHash CommandNotFound, run 48880844421),
rem and python is already required by scripts\build_windows.bat, which
rem must run before this file. Exit 2 = hash mismatch, 1 = check failed.
rem A helper FILE, never inline python -c: cmd.exe quoting (caret escapes,
rem no backslash-escaped quotes) mangled the inline build.json regex so it
rem matched nothing on the runner (run 48881996503). Only quoted paths here.
where python >nul 2>nul
if errorlevel 1 (
  echo python not found: it is needed to build the engine and to check the pinned 1.55.0
  exit /b 1
)
if not exist "%ROOT%\scripts\package_windows_app.py" (
  echo scripts\package_windows_app.py is missing
  exit /b 1
)
python "%ROOT%\scripts\package_windows_app.py" check-pinned "%PINNED%" "%PINNED_SHA256%"
if errorlevel 2 (
  echo pinned 1.55.0 engine hash is wrong: it must be the exact 1.55.0 bytes
  exit /b 1
)
if errorlevel 1 (
  echo pinned 1.55.0 engine hash could not be checked
  exit /b 1
)
if not exist "%DIST%\pinned" mkdir "%DIST%\pinned"
copy /y "%PINNED%" "%DIST%\pinned\wockstar-1.55.0-engine.zip" >nul
if errorlevel 1 (
  echo pinned 1.55.0 engine could not be copied into the app folder
  exit /b 1
)
rem build.json: the marker engine/updater.py reads to self-update this app
rem (flavour windows-app, wockstar true, shellMin). Version comes from engine\app.py.
python "%ROOT%\scripts\package_windows_app.py" write-build-json "%ROOT%\engine\app.py" "%DIST%\build.json" "1.58.0"
if errorlevel 1 (
  echo build.json could not be written
  exit /b 1
)
dir "%DIST%\Wockstar.exe" "%DIST%\WockstarEngine.exe" "%DIST%\build.json" "%DIST%\pinned\wockstar-1.55.0-engine.zip"
