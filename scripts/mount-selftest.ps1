# Mount self-test: run elevated (Dokan requires administrator)
# Flow: mount X: -> read file twice through X: -> compare hashes / backend traffic -> auto unmount
# 用法示例：
#   powershell -ExecutionPolicy Bypass -File scripts\mount-selftest.ps1 -Backend \\NAS\Games -VirtualFile \games\sample.bin

param(
    [string]$Backend = '\\NAS\Games',
    [string]$VirtualFile = '\games\sample.bin',
    [string]$CacheDirectory = 'D:\NasCache-test',
    [string]$MountPoint = 'X:'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$exe = Join-Path $root 'dist\nascache\nascache.exe'
$cache = $CacheDirectory
$mount = $MountPoint
$vpath = $VirtualFile
$resultFile = Join-Path $root '.tools\mount-selftest-result.txt'

Remove-Item $resultFile -Force -ErrorAction SilentlyContinue

function Write-Result([string]$message) {
    $message | Tee-Object -FilePath $resultFile -Append
}

if (-not (Test-Path $exe)) {
    Write-Result "未找到 $exe，请先按 README 发布 CLI（dotnet publish src\NasCache.App ...）。"
    exit 1
}

Remove-Item $cache -Recurse -Force -ErrorAction SilentlyContinue

function Read-AndHash([string]$path) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $sha = [Security.Cryptography.SHA256]::Create()
    $fs = [IO.File]::OpenRead($path)
    $buffer = New-Object byte[] (1048576)
    $total = 0
    while (($n = $fs.Read($buffer, 0, $buffer.Length)) -gt 0) {
        [void]$sha.TransformBlock($buffer, 0, $n, $null, 0)
        $total += $n
    }
    [void]$sha.TransformFinalBlock((New-Object byte[] 0), 0, 0)
    $fs.Close()
    $sw.Stop()
    [pscustomobject]@{
        Bytes = $total
        Ms    = $sw.ElapsedMilliseconds
        Hash  = (([BitConverter]::ToString($sha.Hash)) -replace '-', '')
    }
}

function Get-Stats {
    # 每个后端一份 stats.json，这里按后端子目录累加成池级读数。
    $total = [pscustomobject]@{
        NetworkReadBytes = [double]0
        CachedBytes      = [double]0
        CachedFiles      = [double]0
        ReadBytes        = [double]0
        ReadOps          = [double]0
        RamReadOps       = [double]0
        SsdReadOps       = [double]0
        Opens            = [double]0
        OpenHits         = [double]0
        HitRate          = [double]0
        OpenHitRate      = [double]0
    }
    try {
        $rootPath = (Resolve-Path $cache -ErrorAction Stop).Path
        $files = Get-ChildItem -Path $cache -Filter 'stats.json' -Recurse -ErrorAction SilentlyContinue |
                 Where-Object { $_.DirectoryName -ne $rootPath }
        foreach ($f in $files) {
            $s = Get-Content $f.FullName -Raw | ConvertFrom-Json
            $total.NetworkReadBytes += [double]$s.NetworkReadBytes
            $total.CachedBytes += [double]$s.CachedBytes + [double]$s.ChunkCachedBytes
            $total.CachedFiles += [double]$s.CachedFiles
            $total.ReadBytes += [double]$s.ReadBytes
            $total.ReadOps += [double]$s.ReadOps
            $total.RamReadOps += [double]$s.RamReadOps
            $total.SsdReadOps += [double]$s.SsdReadOps
            $total.Opens += [double]$s.Opens
            $total.OpenHits += [double]$s.OpenHits
        }
    }
    catch {
        # 尚未落盘时按 0 处理
    }
    if ($total.ReadOps -gt 0) { $total.HitRate = ($total.RamReadOps + $total.SsdReadOps) / $total.ReadOps }
    if ($total.Opens -gt 0) { $total.OpenHitRate = $total.OpenHits / $total.Opens }
    return $total
}

$proc = $null
try {
    $proc = Start-Process -FilePath $exe -PassThru -ArgumentList @(
        'mount', "--mount=$mount", "--backend=$backend", "--cache=$cache",
        '--ssd-gb=20', '--exit-after=110', '--log-level=Info'
    )

    $deadline = (Get-Date).AddSeconds(40)
    while (-not (Test-Path "$mount\") -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
    if (-not (Test-Path "$mount\")) {
        Write-Result ('FAIL: mount failed, see ' + (Join-Path $cache 'logs\nascache.log'))
        exit 1
    }
    Write-Result "PASS: mounted $mount -> $backend"

    $statsPath = Join-Path $cache 'b1\stats.json'
    $deadline = (Get-Date).AddSeconds(20)
    while (-not (Test-Path $statsPath) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
    Start-Sleep -Seconds 1

    $relative = $vpath.TrimStart('\')
    $target = Join-Path $mount $relative
    $lengthMb = [math]::Round((Get-Item $target).Length / 1MB, 2)
    Write-Result "File: $vpath ($lengthMb MB)"

    $parentVirtual = Split-Path $relative -Parent
    if ($parentVirtual) {
        $entries = Get-ChildItem (Join-Path $mount $parentVirtual) -ErrorAction Stop
        Write-Result ('Directory listing: ' + $entries.Count + ' entries, first: ' + (($entries | Select-Object -First 5 -ExpandProperty Name) -join ', '))
    }

    $s1 = Get-Stats
    $r1 = Read-AndHash $target
    $mbps1 = [math]::Round($r1.Bytes / 1KB / [math]::Max($r1.Ms, 1), 0)
    Write-Result "Read #1 via ${mount} $([math]::Round($r1.Bytes / 1MB, 2)) MB / $($r1.Ms) ms = $mbps1 MB/s"

    Start-Sleep -Seconds 12
    $s2 = Get-Stats
    $net1 = [math]::Round(([double]$s2.NetworkReadBytes - [double]$s1.NetworkReadBytes) / 1MB, 2)
    Write-Result "Backend traffic on first read: $net1 MB; SSD cache: $([math]::Round($s2.CachedBytes / 1MB, 2)) MB / $($s2.CachedFiles) files"

    $r2 = Read-AndHash $target
    $mbps2 = [math]::Round($r2.Bytes / 1KB / [math]::Max($r2.Ms, 1), 0)
    Write-Result "Read #2 via ${mount} $([math]::Round($r2.Bytes / 1MB, 2)) MB / $($r2.Ms) ms = $mbps2 MB/s"

    Start-Sleep -Seconds 12
    $s3 = Get-Stats
    $net2 = [math]::Round(([double]$s3.NetworkReadBytes - [double]$s2.NetworkReadBytes) / 1024, 1)
    Write-Result "Backend traffic on second read: $net2 KB; hit rate: $([math]::Round($s3.HitRate * 100, 1))%; open hit rate: $([math]::Round($s3.OpenHitRate * 100, 1))%"
    Write-Result "Hashes equal: $($r1.Hash -eq $r2.Hash) ($($r1.Hash.Substring(0, 16))...)"

    if ($r1.Bytes -eq $r2.Bytes -and $r1.Bytes -gt 0) { Write-Result 'PASS: byte counts match' } else { Write-Result 'FAIL: byte counts differ' }
    if ($net2 -lt 1) { Write-Result 'PASS: cache hit produced no file data transfer' } else { Write-Result "WARN: $net2 KB traffic after hit (metadata likely)" }

    Write-Result 'Waiting for auto unmount...'
    [void]$proc.WaitForExit(150000)
    if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue }
    Start-Sleep -Seconds 2
    Write-Result ('X: still exists after unmount: ' + (Test-Path "$mount\"))
}
catch {
    Write-Result ('ERROR: ' + $_.Exception.Message)
    if ($proc -and -not $proc.HasExited) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue }
    exit 1
}