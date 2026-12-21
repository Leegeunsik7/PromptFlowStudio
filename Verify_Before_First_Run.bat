@echo off
rem ============================================================================
rem  PromptFlow Studio - first GPU render pre-flight smoke (~3 s, read-only)
rem   [1] Release exe present   [2] comfy_wan_cli.py present + --turbo support
rem   [3] ffmpeg h264_nvenc real 1-second hardware encode (output discarded)
rem   [4] photo story default still tail: 720p cas=strength=0.25 then lanczos 1080p
rem       (1 frame, output discarded) + libass "subtitles" filter for motion captions
rem  Exit code = number of FAIL items (0 = ready). WARN does not fail.
rem  Overrides: PFS_WAN_CLI = cli script path, PFS_FFMPEG = ffmpeg.exe path
rem ============================================================================
setlocal EnableExtensions EnableDelayedExpansion
cd /d "%~dp0"
set "FAILS=0"
echo.
echo  PromptFlow Studio - Verify Before First Run
echo  ------------------------------------------------------------

rem ---- [1] Release build -------------------------------------------------------
set "EXE=PromptFlowStudio\bin\Release\net8.0-windows\PromptFlowStudio.exe"
if exist "%EXE%" (
    for %%F in ("%EXE%") do echo  [OK  ] 1. Release exe   : %%~fF  ^(%%~tF^)
) else (
    echo  [FAIL] 1. Release exe   : %EXE% not found
    echo         -^> dotnet build PromptFlowStudio\PromptFlowStudio.csproj -c Release -warnaserror
    set /a FAILS+=1
)

rem ---- [2] Wan CLI + turbo -----------------------------------------------------
set "CLI=D:\Project\PromptFlowStudioTools\comfy_wan_cli.py"
if defined PFS_WAN_CLI set "CLI=%PFS_WAN_CLI%"
if exist "%CLI%" (
    findstr /c:"\"--turbo\"" "%CLI%" >nul 2>&1
    if errorlevel 1 (
        echo  [WARN] 2. Wan CLI turbo : %CLI% has no --turbo ^(old script - app falls back to normal mode^)
    ) else (
        findstr /c:"--encoder" "%CLI%" >nul 2>&1
        if errorlevel 1 (
            echo  [WARN] 2. Wan CLI turbo : --turbo found but --encoder missing ^(NVENC post-pass unavailable^)
        ) else (
            echo  [OK  ] 2. Wan CLI turbo : %CLI%  ^(--turbo + --encoder^)
        )
    )
) else (
    echo  [FAIL] 2. Wan CLI       : %CLI% not found
    set /a FAILS+=1
)

rem ---- [3] ffmpeg h264_nvenc 1 s real encode ------------------------------------
set "FF="
if defined PFS_FFMPEG if exist "%PFS_FFMPEG%" set "FF=%PFS_FFMPEG%"
if not defined FF if exist "D:\Project\PromptFlowStudioTools\ffmpeg\bin\ffmpeg.exe" set "FF=D:\Project\PromptFlowStudioTools\ffmpeg\bin\ffmpeg.exe"
if not defined FF if exist "tools\ffmpeg\bin\ffmpeg.exe" set "FF=%CD%\tools\ffmpeg\bin\ffmpeg.exe"
if not defined FF for /f "delims=" %%P in ('where ffmpeg 2^>nul') do if not defined FF set "FF=%%P"
if not defined FF (
    echo  [FAIL] 3. ffmpeg NVENC  : ffmpeg.exe not found ^(PFS_FFMPEG / Tools bundle / PATH^)
    set /a FAILS+=1
) else (
    "!FF!" -hide_banner -loglevel error -f lavfi -i "testsrc2=size=1280x720:rate=30" -t 1 -c:v h264_nvenc -preset p1 -pix_fmt yuv420p -f null - >nul 2>&1
    if errorlevel 1 (
        echo  [FAIL] 3. ffmpeg NVENC  : h264_nvenc 1 s encode failed ^(!FF!^)
        echo         -^> check NVIDIA driver / GPU busy; the app falls back to libx264 ^(slower^)
        set /a FAILS+=1
    ) else (
        echo  [OK  ] 3. ffmpeg NVENC  : h264_nvenc 1 s 720p hardware encode passed ^(!FF!^)
    )
)

rem ---- [4] photo story still tail + caption filter ------------------------------
if defined FF (
    "!FF!" -hide_banner -loglevel error -f lavfi -i "testsrc2=size=1280x720:rate=30" -frames:v 1 -vf "cas=strength=0.25,scale=1920:1080:flags=lanczos" -f null - >nul 2>&1
    if errorlevel 1 (
        echo  [FAIL] 4. Still tail    : cas=strength=0.25,scale=1920:1080:flags=lanczos failed ^(ffmpeg too old - cas needs 5.0+^)
        set /a FAILS+=1
    ) else (
        "!FF!" -hide_banner -filters 2>nul | findstr /r /c:" subtitles " >nul 2>&1
        if errorlevel 1 (
            echo  [WARN] 4. Still tail    : 720p cas -^> lanczos 1080p OK, but no libass "subtitles" filter ^(captions will not burn - delivery gate reports it^)
        ) else (
            echo  [OK  ] 4. Still tail    : 720p cas 0.25 -^> lanczos 1080p + libass subtitles
        )
    )
)

echo  ------------------------------------------------------------
if "%FAILS%"=="0" (
    echo  RESULT: READY - all checks passed. Safe to start the first GPU render.
) else (
    echo  RESULT: NOT READY - %FAILS% check^(s^) failed. Fix the items above first.
)
echo.
endlocal & exit /b %FAILS%
