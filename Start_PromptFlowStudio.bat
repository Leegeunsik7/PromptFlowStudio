@echo off
rem PromptFlow Studio one-click launcher: run the Release build if present, otherwise build it first.
setlocal
chcp 65001 >nul
cd /d "%~dp0"

set "PFS_EXE=%~dp0PromptFlowStudio\bin\Release\net8.0-windows\PromptFlowStudio.exe"
if not exist "%PFS_EXE%" if exist "%~dp0bin\Release\net8.0-windows\PromptFlowStudio.exe" set "PFS_EXE=%~dp0bin\Release\net8.0-windows\PromptFlowStudio.exe"
if exist "%PFS_EXE%" goto run

where dotnet >nul 2>&1
if errorlevel 1 (
    echo [PromptFlow Studio] .NET 8 SDK not found. Install it from https://dotnet.microsoft.com/download/dotnet/8.0
    pause
    exit /b 1
)

echo [PromptFlow Studio] Release build not found. Building...
dotnet build "%~dp0PromptFlowStudio\PromptFlowStudio.csproj" -c Release
if errorlevel 1 (
    echo [PromptFlow Studio] Build failed. See the messages above.
    pause
    exit /b 1
)
set "PFS_EXE=%~dp0PromptFlowStudio\bin\Release\net8.0-windows\PromptFlowStudio.exe"
if not exist "%PFS_EXE%" (
    echo [PromptFlow Studio] Build succeeded but PromptFlowStudio.exe was not found: %PFS_EXE%
    pause
    exit /b 1
)

:run
echo [PromptFlow Studio] Starting %PFS_EXE%
for %%I in ("%PFS_EXE%") do set "PFS_DIR=%%~dpI"
start "" /D "%PFS_DIR%" "%PFS_EXE%"
endlocal
exit /b 0
