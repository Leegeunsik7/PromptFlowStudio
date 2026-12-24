# 35th pass - batch depth maps for a photo folder into the depth cache (the photo folder itself is never written).
# Order: local free depth model first (e.g. Depth Anything V2 Small ONNX in a dedicated venv), heuristic generator as automatic fallback.
#   cache  = $env:PFS_DEPTH_DIR or %LOCALAPPDATA%\PromptFlowStudio\depth-maps
#   model  slot = depth_{sha256-32}_{bytes}.model.depth.png (+ .model.json source meta)   <- preferred by the renderer
#   heuristic slot = depth_{sha256-32}_{bytes}.depth.png                                   <- fallback, never overwritten by the model
# A sidecar next to the photo ({name}.depth.png) still wins over both.
# Model is used only when -Python and -Model (or PFS_DEPTH_PYTHON / PFS_DEPTH_MODEL) point to existing files; otherwise heuristic only.
# Swapping the model file (or -ModelId / FP16 setting) regenerates the model slot, which changes only the affected cut cache keys.
# This file is ASCII on purpose: Windows PowerShell 5.1 misreads non-ASCII text in a BOM-less script.
param(
    [Parameter(Mandatory = $true)][string]$Folder,
    [string]$Ffmpeg = $env:PFS_FFMPEG,
    [string]$CacheDir = $env:PFS_DEPTH_DIR,
    [string]$Python = $env:PFS_DEPTH_PYTHON,
    [string]$Model = $env:PFS_DEPTH_MODEL,
    [string]$ModelId = $env:PFS_DEPTH_MODEL_ID,
    [ValidateSet('auto', 'cuda', 'cpu')][string]$Device = 'auto',
    [switch]$NoFp16,
    [switch]$HeuristicOnly
)
$ErrorActionPreference = 'Stop'
if (-not (Test-Path -LiteralPath $Folder -PathType Container)) { throw "Folder not found: $Folder" }
if ([string]::IsNullOrWhiteSpace($Ffmpeg) -or -not (Test-Path -LiteralPath $Ffmpeg)) { throw "Set the ffmpeg path with -Ffmpeg or PFS_FFMPEG." }
$root = Split-Path -Parent $PSScriptRoot
$env:PFS_FFMPEG = $Ffmpeg
$env:PFS_DEPTH_GEN = (Resolve-Path -LiteralPath $Folder).Path
if (-not [string]::IsNullOrWhiteSpace($CacheDir)) { $env:PFS_DEPTH_DIR = $CacheDir }

$useModel = (-not $HeuristicOnly) -and (-not [string]::IsNullOrWhiteSpace($Python)) -and (-not [string]::IsNullOrWhiteSpace($Model))
if ($useModel) {
    $env:PFS_DEPTH_PYTHON = $Python
    $env:PFS_DEPTH_MODEL = $Model
    $env:PFS_DEPTH_SCRIPT = Join-Path $PSScriptRoot 'depth_anything_v2.py'
    $env:PFS_DEPTH_DEVICE = $Device
    $env:PFS_DEPTH_FP16 = $(if ($NoFp16) { '0' } else { '1' })
    if (-not [string]::IsNullOrWhiteSpace($ModelId)) { $env:PFS_DEPTH_MODEL_ID = $ModelId }
    Write-Host "depth source: model first ($Model), heuristic fallback"
}
else {
    # Clear the three switches so a stale shell setting cannot turn the model on by accident.
    Remove-Item Env:PFS_DEPTH_PYTHON, Env:PFS_DEPTH_MODEL, Env:PFS_DEPTH_SCRIPT -ErrorAction SilentlyContinue
    Write-Host "depth source: heuristic only (model not configured - pass -Python <venv python.exe> -Model <model.onnx>)"
}
& dotnet test (Join-Path $root 'PromptFlowStudio.Tests/PromptFlowStudio.Tests.csproj') -c Release `
    --filter 'FullyQualifiedName~PhotoStoryThirtyFifthPassRealFfmpegTests.Tool_GenerateDepthMaps_ModelFirst' `
    --logger 'console;verbosity=detailed'
exit $LASTEXITCODE
