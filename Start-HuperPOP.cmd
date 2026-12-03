@echo off
setlocal
cd /d "%~dp0"
if exist "HuperPOP.exe" (
    start "" "HuperPOP.exe" %*
) else if exist "dist\HuperPOP.exe" (
    start "" "dist\HuperPOP.exe" %*
) else (
    start "" "src\HuperPOP.App\bin\Release\net10.0-windows\HuperPOP.exe" %*
)
