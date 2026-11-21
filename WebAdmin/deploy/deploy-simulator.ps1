# =============================================================================
# Deploy GB28181 simulator ONLY (test device)
#
#   independent compose project : gb28181sim
#   default remote dir          : /opt/gb28181-simulator
#
# The simulator registers to the platform SIP address and sends PS/RTP to the
# media server. It can run on the platform host, the media host, or a third host.
#
# Usage:
#   powershell -NoProfile -ExecutionPolicy Bypass -File deploy\deploy-simulator.ps1
#   powershell ... -File deploy\deploy-simulator.ps1 -PlatformHost 192.168.197.31 `
#       -MediaIp 192.168.197.31 -LocalIp 192.168.197.45 -Target root@192.168.197.45
#
# NOTE: ASCII-only file (Windows PowerShell 5.1 ANSI parsing).
# =============================================================================

param(
    [string]$Target        = "root@192.168.197.31",
    [string]$RemoteDir     = "/opt/gb28181-simulator",
    [string]$PlatformHost  = "192.168.197.31",
    [int]   $PlatformPort  = 5061,
    [string]$PlatformId    = "34020000002000000001",
    [string]$LocalIp       = "192.168.197.31",
    [int]   $LocalPort     = 5062,
    [string]$DeviceId      = "34020000001320000001",
    [string]$DeviceName    = "Simulated Camera",
    [string]$Address       = "Test Address",
    [double]$Longitude     = 116.397128,
    [double]$Latitude      = 39.916527,
    [string]$Channels      = "34020000001320000001:Channel 1,34020000001320000002:Channel 2",
    [string]$MediaIp       = "192.168.197.31",
    [int]   $MediaPort     = 9000,
    [int]   $StreamDuration = 3,
    [string]$TsStreamHost  = "192.168.197.31",
    [int]   $TsStreamPort  = 18935,
    [string]$ApiBase       = "http://192.168.197.31:60501",
    [string]$PkgName       = "gb28181-simulator.tar.gz"
)

$ErrorActionPreference = "Stop"
$DeployDir = $PSScriptRoot
$Staging   = Join-Path $env:TEMP "gb28181-simulator-stage"
$Pkg       = Join-Path $DeployDir $PkgName

function Step($n, $msg) { Write-Host "[$n] $msg" -ForegroundColor Cyan }

Step "1/6" "prepare staging directory"
if (Test-Path $Staging) { Remove-Item -Recurse -Force $Staging }
New-Item -ItemType Directory -Force -Path (Join-Path $Staging "media") | Out-Null

Step "2/6" "copy simulator sources + compose"
Copy-Item -Recurse -Force (Join-Path $DeployDir "simulator") (Join-Path $Staging "simulator")
Copy-Item -Force (Join-Path $DeployDir "docker-compose.simulator.yml") (Join-Path $Staging "docker-compose.simulator.yml")

$verify = Join-Path $DeployDir "verify-simulator.sh"
Copy-Item -Force $verify (Join-Path $Staging "verify-simulator.sh")
$txt = [System.IO.File]::ReadAllText((Join-Path $Staging "verify-simulator.sh")) -replace "`r`n", "`n"
[System.IO.File]::WriteAllText((Join-Path $Staging "verify-simulator.sh"), $txt, (New-Object System.Text.UTF8Encoding($false)))

# .env consumed by docker-compose.simulator.yml
$envPairs = @(
    @("PLATFORM_HOST", $PlatformHost),
    @("PLATFORM_PORT", $PlatformPort),
    @("PLATFORM_ID", $PlatformId),
    @("LOCAL_IP", $LocalIp),
    @("LOCAL_PORT", $LocalPort),
    @("DEVICE_ID", $DeviceId),
    @("DEVICE_NAME", $DeviceName),
    @("ADDRESS", $Address),
    @("LONGITUDE", $Longitude),
    @("LATITUDE", $Latitude),
    @("CHANNELS", $Channels),
    @("MEDIA_IP", $MediaIp),
    @("MEDIA_PORT", $MediaPort),
    @("STREAM_DURATION", $StreamDuration),
    @("TS_STREAM_HOST", $TsStreamHost),
    @("TS_STREAM_PORT", $TsStreamPort)
)
$envLines = $envPairs | ForEach-Object { '{0}="{1}"' -f $_[0], $_[1] }
[System.IO.File]::WriteAllText((Join-Path $Staging ".env"),
    ($envLines -join "`n") + "`n", (New-Object System.Text.UTF8Encoding($false)))
Write-Host "    .env: platform=$PlatformHost`:$PlatformPort media=$MediaIp`:$MediaPort local=$LocalIp`:$LocalPort"

Step "3/6" "package $PkgName"
if (Test-Path $Pkg) { Remove-Item -Force $Pkg }
& tar -czf $Pkg -C $Staging .
if ($LASTEXITCODE -ne 0) { throw "tar failed" }
Write-Host ("    size: {0} MB" -f [math]::Round((Get-Item $Pkg).Length / 1MB, 1))

Step "4/6" "upload and extract to $Target`:$RemoteDir"
& scp -o BatchMode=yes -o StrictHostKeyChecking=no $Pkg "${Target}:/tmp/gb28181-simulator.tar.gz"
if ($LASTEXITCODE -ne 0) { throw "scp failed" }

$remoteCmd = "set -e; mkdir -p $RemoteDir; cd $RemoteDir; " +
             "tar -xzf /tmp/gb28181-simulator.tar.gz; rm -f /tmp/gb28181-simulator.tar.gz; " +
             "echo EXTRACT_OK; ls -1 $RemoteDir"
$out = & ssh -o BatchMode=yes -o StrictHostKeyChecking=no $Target $remoteCmd
if ($LASTEXITCODE -ne 0) { throw "remote extract failed" }
$out

Step "5/6" "generate PS/TS samples + remove legacy simulator"
$psCmd = "cd $RemoteDir; mkdir -p media; " +
         "ffmpeg -y -f lavfi -i testsrc=size=640x480:rate=25 -f lavfi -i sine=frequency=1000:sample_rate=44100 -t 3 " +
         "-c:v libx264 -preset veryfast -pix_fmt yuv420p -b:v 512k -c:a mp2 -b:a 128k -f mpeg media/sample.ps >/tmp/ff.log 2>&1 && echo PS_GENERATED || (echo PS_FAILED; tail -5 /tmp/ff.log); " +
         "if [ ! -s media/sample.ts ]; then " +
         "ffmpeg -y -f lavfi -i testsrc=size=640x480:rate=25 -t 3 -c:v libx264 -preset veryfast -pix_fmt yuv420p -b:v 512k -f mpegts media/sample.ts >/tmp/ffts.log 2>&1 && echo TS_GENERATED || (echo TS_FAILED; tail -5 /tmp/ffts.log); " +
         "else echo TS_EXISTS; fi; " +
         "pkill -f /opt/gb28181-test/simulator/gb28181_sim.py >/dev/null 2>&1 || true; " +
         "docker rm -f gb28181-test-simulator >/dev/null 2>&1 || true; " +
         "ls -l media/sample.ps media/sample.ts"
& ssh -o BatchMode=yes -o StrictHostKeyChecking=no $Target $psCmd

Step "6/6" "start simulator container (project gb28181sim)"
$upCmd = "cd $RemoteDir; docker compose -p gb28181sim -f docker-compose.simulator.yml up -d --build --remove-orphans --force-recreate 2>&1 | tail -n 20"
& ssh -o BatchMode=yes -o StrictHostKeyChecking=no $Target $upCmd

& ssh -o BatchMode=yes -o StrictHostKeyChecking=no $Target "sleep 10; bash $RemoteDir/verify-simulator.sh '$DeviceId' '$ApiBase'"

Write-Host ""
Write-Host "================ SIMULATOR DEPLOY DONE ===============" -ForegroundColor Green
Write-Host " Device  : $DeviceId"
Write-Host " Platform: $PlatformHost`:$PlatformPort"
Write-Host " Media   : $MediaIp`:$MediaPort"
Write-Host " stop    : ssh $Target `"cd $RemoteDir; docker compose -p gb28181sim -f docker-compose.simulator.yml down`""
Write-Host "======================================================" -ForegroundColor Green
