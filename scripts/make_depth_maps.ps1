# 🧠 32차 — 사진 폴더의 휴리스틱 깊이 맵을 캐시 폴더에 일괄 생성(원본 폴더에는 쓰지 않음).
# 캐시 = $env:PFS_DEPTH_DIR 또는 %LOCALAPPDATA%\PromptFlowStudio\depth-maps · 이름 = depth_{내용 SHA-256 32자}_{바이트}.depth.png
# 외부 깊이 모델 출력도 같은 이름으로 넣거나 사진 옆 {이름}.depth.png 로 두면 그쪽이 우선(덮어쓰지 않음).
param(
    [Parameter(Mandatory = $true)][string]$Folder,
    [string]$Ffmpeg = $env:PFS_FFMPEG,
    [string]$CacheDir = $env:PFS_DEPTH_DIR
)
$ErrorActionPreference = 'Stop'
if (-not (Test-Path -LiteralPath $Folder -PathType Container)) { throw "폴더 없음: $Folder" }
if ([string]::IsNullOrWhiteSpace($Ffmpeg) -or -not (Test-Path -LiteralPath $Ffmpeg)) { throw "ffmpeg 경로를 -Ffmpeg 또는 PFS_FFMPEG 로 지정하세요." }
$root = Split-Path -Parent $PSScriptRoot
$env:PFS_FFMPEG = $Ffmpeg
$env:PFS_DEPTH_GEN = (Resolve-Path -LiteralPath $Folder).Path
if (-not [string]::IsNullOrWhiteSpace($CacheDir)) { $env:PFS_DEPTH_DIR = $CacheDir }
& dotnet test (Join-Path $root 'PromptFlowStudio.Tests/PromptFlowStudio.Tests.csproj') -c Release `
    --filter 'FullyQualifiedName~PhotoStoryThirtySecondPassRealFfmpegTests.Tool_GenerateDepthMaps_ForAPhotoFolder' `
    --logger 'console;verbosity=detailed'
exit $LASTEXITCODE
