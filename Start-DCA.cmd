@echo off
setlocal
set "dca=%~dp0native\out\0.3.0-preview.36\DesktopCanvas.exe"
if not exist "%dca%" (
    echo DCA build 0.3.0-preview.36 was not found. See the build notes in README.md.
    pause
    exit /b 1
)
start "" "%dca%" %*
