<#
.SYNOPSIS
    Generates synthetic video fixtures and edge-case test files for ClipView.
    Implements Phase 2 requirements per VIDEO_SORTER_SPEC.md §7, §9.2 and VIDEO_SORTER_BUILD_PROMPTS.md.
#>

[CmdletBinding()]
param(
    [int]$TargetCount = 2000,
    [switch]$Force
)

$ErrorActionPreference = "Stop"

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$rootDir = (Get-Item $scriptDir).Parent.FullName
$fixturesDir = Join-Path $rootDir "fixtures"
$syntheticDir = Join-Path $fixturesDir "synthetic"
$edgeCasesDir = Join-Path $fixturesDir "edge-cases"

Write-Host "=== ClipView Fixture Generator ===" -ForegroundColor Cyan
Write-Host "Target synthetic file count: $TargetCount"
Write-Host "Output directory: $fixturesDir"

# Check FFmpeg availability
$ffmpegCmd = Get-Command "ffmpeg" -ErrorAction SilentlyContinue
if (-not $ffmpegCmd) {
    Write-Error "FFmpeg was not found in PATH. Please install FFmpeg and make it available on PATH."
    exit 1
}

# Check idempotency: if not Force, verify if target files already exist
if (-not $Force -and (Test-Path $syntheticDir) -and (Test-Path $edgeCasesDir)) {
    $existingSynthetic = (Get-ChildItem -Path $syntheticDir -Recurse -File).Count
    $existingEdgeCases = (Get-ChildItem -Path $edgeCasesDir -Recurse -File).Count
    if ($existingSynthetic -ge $TargetCount -and $existingEdgeCases -ge 5) {
        Write-Host "Fixtures already generated ($existingSynthetic synthetic files, $existingEdgeCases edge cases)." -ForegroundColor Green
        Write-Host "Use -Force to clean and re-generate fixtures." -ForegroundColor Yellow
        exit 0
    }
}

# Clean / recreate directories
Write-Host "Preparing fixture directories..." -ForegroundColor Yellow
if (Test-Path $syntheticDir) { Remove-Item -Path $syntheticDir -Recurse -Force }
if (Test-Path $edgeCasesDir) { Remove-Item -Path $edgeCasesDir -Recurse -Force }

[System.IO.Directory]::CreateDirectory($syntheticDir) | Out-Null
[System.IO.Directory]::CreateDirectory($edgeCasesDir) | Out-Null

$tempTemplatesDir = Join-Path $fixturesDir "_temp_templates"
if (Test-Path $tempTemplatesDir) { Remove-Item -Path $tempTemplatesDir -Recurse -Force }
[System.IO.Directory]::CreateDirectory($tempTemplatesDir) | Out-Null

# -------------------------------------------------------------------
# 1. Create Base Templates (4 resolutions x 4 format/codecs)
# -------------------------------------------------------------------
Write-Host "Generating base media templates with FFmpeg..." -ForegroundColor Yellow

$resolutions = @(
    @{ Name = "480p";  W = 854;  H = 480 },
    @{ Name = "720p";  W = 1280; H = 720 },
    @{ Name = "1080p"; W = 1920; H = 1080 },
    @{ Name = "4K";    W = 3840; H = 2160 }
)

$formats = @(
    @{ Ext = "mp4";  Codec = "libx264";     Opt = "-r 1 -preset ultrafast -crf 50 -g 9999 -pix_fmt yuv420p" },
    @{ Ext = "mkv";  Codec = "libx265";     Opt = "-r 1 -preset ultrafast -crf 50 -g 9999 -pix_fmt yuv420p -x265-params log-level=error:no-sao=1" },
    @{ Ext = "webm"; Codec = "libvpx-vp9";  Opt = "-r 1 -b:v 5k -g 9999" },
    @{ Ext = "avi";  Codec = "mpeg4";       Opt = "-r 1 -q:v 31 -g 9999" }
)

# 5 Duration Buckets (in seconds per spec §3):
# 1. Under 5m (10s)
# 2. 5-20m (305s)
# 3. 20-40m (1205s)
# 4. 40m-1h (2405s)
# 5. 1h+ (3605s)
$bucketDurations = @(10, 305, 1205, 2405, 3605)

$baseTemplates = @{}

foreach ($res in $resolutions) {
    foreach ($fmt in $formats) {
        $tplKey = "$($res.Name)_$($fmt.Ext)"
        $tplPath = Join-Path $tempTemplatesDir "base_$tplKey.$($fmt.Ext)"
        
        # Build 1 second base clip
        $cmd = "ffmpeg -hide_banner -loglevel error -y -f lavfi -i testsrc=duration=1:size=$($res.W)x$($res.H):rate=1 -c:v $($fmt.Codec) $($fmt.Opt) `"$tplPath`""
        Invoke-Expression $cmd
        
        if (Test-Path $tplPath) {
            $baseTemplates[$tplKey] = $tplPath
        } else {
            Write-Warning "Failed to build base template $tplKey"
        }
    }
}

# Generate duration master clips (20 total: 4 formats x 5 duration buckets, cycling resolutions)
Write-Host "Building duration master clips..." -ForegroundColor Yellow
$masterClips = New-Object System.Collections.Generic.List[PSObject]

$clipIndex = 0
for ($bIdx = 0; $bIdx -lt $bucketDurations.Count; $bIdx++) {
    $dur = $bucketDurations[$bIdx]
    for ($fIdx = 0; $fIdx -lt $formats.Count; $fIdx++) {
        $fmt = $formats[$fIdx]
        $res = $resolutions[($bIdx + $fIdx) % $resolutions.Count]
        $tplKey = "$($res.Name)_$($fmt.Ext)"
        if ($baseTemplates.ContainsKey($tplKey)) {
            $srcTpl = $baseTemplates[$tplKey]
            $clipPath = Join-Path $tempTemplatesDir "master_$clipIndex.$($fmt.Ext)"
            $cmd = "ffmpeg -hide_banner -loglevel error -y -stream_loop $($dur + 1) -i `"$srcTpl`" -c copy -t $dur `"$clipPath`""
            Invoke-Expression $cmd
            if (Test-Path $clipPath) {
                $masterClips.Add([PSCustomObject]@{
                    Path = $clipPath
                    Res = $res.Name
                    Ext = $fmt.Ext
                    DurationBucket = $bIdx
                    Duration = $dur
                })
                $clipIndex++
            }
        }
    }
}

Write-Host "Generated $($masterClips.Count) distinct master clips." -ForegroundColor Green

# -------------------------------------------------------------------
# 2. Populate Synthetic Folders (~2000 video files)
# -------------------------------------------------------------------
Write-Host "Distributing synthetic videos across nested subfolders..." -ForegroundColor Yellow

$subfolders = @(
    "Folder_01_Home",
    "Folder_02_Action",
    "Folder_03_Vacation/2023",
    "Folder_03_Vacation/2024/Summer",
    "Folder_04_Archive/Deep/Nested/Level3",
    "Folder_05_Unsorted",
    "Folder_06_Downloads",
    "Folder_07_Projects/SubA",
    "Folder_07_Projects/SubB",
    "Folder_08_Shared"
)

foreach ($sf in $subfolders) {
    [System.IO.Directory]::CreateDirectory((Join-Path $syntheticDir $sf)) | Out-Null
}

$uniqueCount = $TargetCount - 200 # Leave room for 100 exact duplicates + 100 same-size files (50 pairs)
if ($uniqueCount -lt 100) { $uniqueCount = 100 }

$createdFiles = New-Object System.Collections.Generic.List[string]

for ($i = 0; $i -lt $uniqueCount; $i++) {
    $master = $masterClips[$i % $masterClips.Count]
    $sf = $subfolders[$i % $subfolders.Count]
    $targetDir = Join-Path $syntheticDir $sf
    $filename = "video_$($i.ToString('D4'))_$($master.Res)_b$($master.DurationBucket).$($master.Ext)"
    $destPath = Join-Path $targetDir $filename
    
    [System.IO.File]::Copy($master.Path, $destPath, $true)
    $createdFiles.Add($destPath)
}

# Deliberate Duplicates (per spec §4.8 requirements):
# 1. Exact byte-identical copies (100 files)
Write-Host "Creating 100 exact byte-identical duplicates..." -ForegroundColor Yellow
for ($j = 0; $j -lt 100; $j++) {
    $srcFile = $createdFiles[$j * 15 % $createdFiles.Count]
    $srcName = [System.IO.Path]::GetFileNameWithoutExtension($srcFile)
    $srcExt = [System.IO.Path]::GetExtension($srcFile)
    $dupDir = $subfolders[($j + 3) % $subfolders.Count]
    $dupPath = Join-Path (Join-Path $syntheticDir $dupDir) "dup_exact_$j`_$srcName$srcExt"
    [System.IO.File]::Copy($srcFile, $dupPath, $true)
}

# 2. Same-size-but-different-content files (50 pairs = 100 files)
Write-Host "Creating 50 same-size-but-different-content file pairs..." -ForegroundColor Yellow
for ($k = 0; $k -lt 50; $k++) {
    $baseFile = $createdFiles[$k * 30 % $createdFiles.Count]
    $srcExt = [System.IO.Path]::GetExtension($baseFile)
    $targetDirA = Join-Path $syntheticDir $subfolders[($k) % $subfolders.Count]
    $targetDirB = Join-Path $syntheticDir $subfolders[($k + 5) % $subfolders.Count]
    
    $fileA = Join-Path $targetDirA "samesize_pair_$k`_A$srcExt"
    $fileB = Join-Path $targetDirB "samesize_pair_$k`_B$srcExt"
    
    [System.IO.File]::Copy($baseFile, $fileA, $true)
    [System.IO.File]::Copy($baseFile, $fileB, $true)
    
    # Fast in-place byte mutation near end of fileB via Stream (instant, 0 RAM usage)
    $fs = [System.IO.File]::Open($fileB, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite)
    if ($fs.Length -gt 20) {
        $fs.Seek(-10, [System.IO.SeekOrigin]::End) | Out-Null
        $b1 = $fs.ReadByte()
        $fs.Seek(-10, [System.IO.SeekOrigin]::End) | Out-Null
        $fs.WriteByte([byte]($b1 -bxor 0xFF))
    }
    $fs.Close()
}

$totalSyntheticCount = (Get-ChildItem -Path $syntheticDir -Recurse -File).Count
Write-Host "Total synthetic files created: $totalSyntheticCount" -ForegroundColor Green

# -------------------------------------------------------------------
# 3. Create Edge Case Fixtures (fixtures/edge-cases/)
# -------------------------------------------------------------------
Write-Host "Generating edge-case fixtures in fixtures/edge-cases/..." -ForegroundColor Yellow

# Edge case 1: 0-byte file
$zeroBytePath = Join-Path $edgeCasesDir "zero_byte.mp4"
[System.IO.File]::WriteAllBytes($zeroBytePath, @())
Write-Host "  - Created 0-byte file: zero_byte.mp4"

# Edge case 2: Truncated video
$validForTrunc = Join-Path $tempTemplatesDir "base_480p_mp4.mp4"
$truncatedPath = Join-Path $edgeCasesDir "truncated_video.mp4"
if (Test-Path $validForTrunc) {
    $bytes = [System.IO.File]::ReadAllBytes($validForTrunc)
    $halfLen = [int]($bytes.Length / 2)
    $truncBytes = New-Object byte[] $halfLen
    [Array]::Copy($bytes, 0, $truncBytes, 0, $halfLen)
    [System.IO.File]::WriteAllBytes($truncatedPath, $truncBytes)
    Write-Host "  - Created truncated video: truncated_video.mp4"
}

# Edge case 3: VFR video
$vfrPath = Join-Path $edgeCasesDir "vfr_video.mp4"
$vfrCmd = "ffmpeg -hide_banner -loglevel error -y -f lavfi -i testsrc=duration=5:size=640x480:rate=30 -vf `"setpts=N*N*TB`" -fps_mode vfr -c:v libx264 `"$vfrPath`""
Invoke-Expression $vfrCmd
Write-Host "  - Created VFR video: vfr_video.mp4"

# Edge case 4: 10-bit HDR clip
$hdrPath = Join-Path $edgeCasesDir "hdr_10bit.mp4"
$hdrCmd = "ffmpeg -hide_banner -loglevel error -y -f lavfi -i testsrc=duration=2:size=640x480:rate=25 -pix_fmt yuv420p10le -c:v libx264 `"$hdrPath`""
Invoke-Expression $hdrCmd
Write-Host "  - Created 10-bit HDR clip: hdr_10bit.mp4"

# Edge case 5 & 6: .mxf and .ogv files
$mxfPath = Join-Path $edgeCasesDir "sample.mxf"
$mxfCmd = "ffmpeg -hide_banner -loglevel error -y -f lavfi -i testsrc=duration=2:size=640x480:rate=25 -c:v mpeg2video -pix_fmt yuv420p `"$mxfPath`""
Invoke-Expression $mxfCmd
Write-Host "  - Created MXF file: sample.mxf"

$ogvPath = Join-Path $edgeCasesDir "sample.ogv"
$ogvCmd = "ffmpeg -hide_banner -loglevel error -y -f lavfi -i testsrc=duration=2:size=640x480:rate=25 -c:v libtheora `"$ogvPath`""
Invoke-Expression $ogvCmd
Write-Host "  - Created OGV file: sample.ogv"

# Cleanup temp templates
if (Test-Path $tempTemplatesDir) {
    Remove-Item -Path $tempTemplatesDir -Recurse -Force
}

$edgeCount = (Get-ChildItem -Path $edgeCasesDir -Recurse -File).Count
Write-Host "Total edge case files created: $edgeCount" -ForegroundColor Green
Write-Host "=== Fixture Generation Complete ===" -ForegroundColor Cyan
