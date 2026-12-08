@echo off
rem Builds Lunyx (WPF, .NET 10) and puts it on the desktop as "Lunyx.exe".
rem Double-click it, or run it from a terminal. Give it any argument (build.cmd q) to skip the pause at the end.
setlocal
cd /d "%~dp0"

rem The SDK may be installed for this user only (dotnet-install.ps1) or system-wide.
set "DOTNET=%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe"
if not exist "%DOTNET%" set "DOTNET=dotnet"
set DOTNET_CLI_TELEMETRY_OPTOUT=1
set DOTNET_NOLOGO=1

echo Building...
"%DOTNET%" publish -c Release -o publish
if errorlevel 1 goto :failed
if not exist "publish\Lunyx.exe" goto :failed

set "DESK="
for /f "usebackq delims=" %%D in (`powershell -NoProfile -Command "[Environment]::GetFolderPath('Desktop')"`) do set "DESK=%%D"
if not defined DESK set "DESK=%USERPROFILE%\Desktop"
set "TARGET=%DESK%\Lunyx.exe"

rem A running copy keeps its exe locked, but Windows still lets the file be moved aside,
rem so the new one can take its place straight away. Moved-aside copies are cleared out on a later run.
del /q "%TEMP%\Lunyx-old-*.exe" >nul 2>&1
if exist "%TARGET%" move /y "%TARGET%" "%TEMP%\Lunyx-old-%RANDOM%.exe" >nul 2>&1
copy /y "publish\Lunyx.exe" "%TARGET%" >nul
if errorlevel 1 goto :copyfailed

echo.
echo Done: %TARGET%
echo If it is running, quit it from its tray icon and open it again to get this build.
goto :end

:failed
echo.
echo The build failed. See the messages above.
goto :end

:copyfailed
echo.
echo Built publish\Lunyx.exe, but could not copy it to the desktop.

:end
if "%~1"=="" pause
endlocal
