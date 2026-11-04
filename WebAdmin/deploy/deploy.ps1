# =============================================================================
# Deploy GB28181 platform (server + monitoring console) to a Linux host with Docker
#
#   console : http://<host>:60501/   (GB28181.WebAdmin, static frontend only)
#   api     : http://<host>:60501/open/v1/{Service}/{Method}   (proxied, same origin)
#   admin   : http://<host>:60501/admin/api/*            (proxied, console-only)
#   server  : http://127.0.0.1:60500/   (internal only)
#
# Independent deployment:
#   - simulator : deploy-simulator.ps1 (test device only)
# Media servers (ZLMediaKit/SRS/...) are third-party components and are NOT
# deployed by this package. Configure them in the console:
#   System Settings -> Media Servers
#
# NOTE: This file is intentionally ASCII-only.
#       Windows PowerShell 5.1 parses .ps1 as ANSI unless a UTF-8 BOM is present,
#       so non-ASCII characters would break the parser.
#
# Usage:
#   powershell -NoProfile -ExecutionPolicy Bypass -File deploy\deploy.ps1
#
# Isolation:
#   - only creates files under /opt/gb28181-test
#   - dedicated compose project name "gb28181test", dedicated container names
# =============================================================================

param(
    [string]$Target    = "root@192.168.197.31",
    [string]$RemoteDir = "/opt/gb28181-test",
    [int]   $HttpPort  = 60501,
    [int]   $ServerPort = 60500,
    [string]$MediaHost = "192.168.197.31",
    [string]$PkgName   = "gb28181-test.tar.gz"
)

$ErrorActionPreference = "Stop"

$DeployDir  = $PSScriptRoot
# WebAdmin 位于解决方案目录内：$Root = ...\GB28181.Solution\WebAdmin，$Parent 即解决方案根
$Root       = Split-Path -Parent $DeployDir
$Parent     = Split-Path -Parent $Root
$Solution   = $Parent
$ServerProj = Join-Path $Solution "GB28181.Server\GB28181.Server.csproj"
$WebProj    = Join-Path $Root "WebAdmin.csproj"

# staging must live OUTSIDE the repo tree
$Staging = Join-Path $env:TEMP "gb28181-stage"
$Pkg     = Join-Path $DeployDir $PkgName

function Step($n, $msg) { Write-Host "[$n] $msg" -ForegroundColor Cyan }

# ---------------------------------------------------------------- 1. staging
Step "1/8" "prepare staging directory"
if (Test-Path $Staging) { Remove-Item -Recurse -Force $Staging }
New-Item -ItemType Directory -Force -Path `
    (Join-Path $Staging "server\app"), `
    (Join-Path $Staging "webadmin\app"), `
    (Join-Path $Staging "logs\server") | Out-Null

# ---------------------------------------------------------------- 2. publish server
Step "2/8" "dotnet publish GB28181.Server (linux-x64 / Release / framework-dependent)"
& dotnet publish $ServerProj -c Release -r linux-x64 --self-contained false `
    -o (Join-Path $Staging "server\app") --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "dotnet publish server failed with exit code $LASTEXITCODE" }

# ---------------------------------------------------------------- 3. publish web console
Step "3/8" "dotnet publish GB28181.WebAdmin (linux-x64 / Release / framework-dependent)"
& dotnet publish $WebProj -c Release -r linux-x64 --self-contained false `
    -o (Join-Path $Staging "webadmin\app") --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "dotnet publish webadmin failed with exit code $LASTEXITCODE" }

# ---------------------------------------------------------------- 4. sanity
Step "4/8" "verify server + console publish output"
$pubApp = Join-Path $Staging "server\app"
$pubWeb = Join-Path $Staging "webadmin\app"
foreach ($f in @("GB28181.Server.dll")) {
    if (!(Test-Path (Join-Path $pubApp $f))) { throw "server publish output is missing: $f" }
}
foreach ($f in @("WebAdmin.dll", "Pages\index.html", "Pages\main.html", "Pages\pages\device.html")) {
    if (!(Test-Path (Join-Path $pubWeb $f))) { throw "webadmin publish output is missing: $f" }
}
$pageCount = (Get-ChildItem (Join-Path $pubWeb "Pages\pages") -Filter *.html).Count
Write-Host "    console pages published: $pageCount"

# ---------------------------------------------------------------- 5. configs
Step "5/8" "write platform configs"
Copy-Item -Force (Join-Path $DeployDir "server.Dockerfile")  (Join-Path $Staging "server\Dockerfile")
Copy-Item -Force (Join-Path $DeployDir "web.Dockerfile")     (Join-Path $Staging "webadmin\Dockerfile")
Copy-Item -Force (Join-Path $DeployDir "docker-compose.yml") (Join-Path $Staging "docker-compose.yml")
Copy-Item -Force (Join-Path $DeployDir "verify-platform.sh") (Join-Path $Staging "verify-platform.sh")

$cfgDir = Join-Path $pubApp "Config"
if (!(Test-Path $cfgDir)) { New-Item -ItemType Directory -Force -Path $cfgDir | Out-Null }
Copy-Item -Force (Join-Path $DeployDir "gb28181.xml") (Join-Path $cfgDir "gb28181.xml")

# Media server list: initial data for the console "Media Servers" page.
# Media runs as a separate deployment; only replace the default host here.
Copy-Item -Force (Join-Path $DeployDir "mediaServers.json") (Join-Path $cfgDir "mediaServers.json")
$msPath = Join-Path $cfgDir "mediaServers.json"
$msRaw = [System.IO.File]::ReadAllText($msPath)
$msRaw = $msRaw -replace '192\.168\.197\.31', $MediaHost
[System.IO.File]::WriteAllText($msPath, $msRaw, (New-Object System.Text.UTF8Encoding($false)))
Write-Host "    mediaServers.json host patched -> $MediaHost"

# Kestrel must accept HTTP/1.1 as well, otherwise every REST call fails with 400
$appSettings = Join-Path $pubApp "appsettings.json"
if (Test-Path $appSettings) {
    $raw = Get-Content -Raw -Encoding UTF8 $appSettings
    $raw = $raw -replace '"Protocols"\s*:\s*"Http2"', '"Protocols": "Http1AndHttp2"'
    [System.IO.File]::WriteAllText($appSettings, $raw, (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "    appsettings.json patched (Protocols -> Http1AndHttp2)"
}

# ship the remote smoke-test script, normalized to LF
$verify = Join-Path $Staging "verify-platform.sh"
$txt = [System.IO.File]::ReadAllText($verify) -replace "`r`n", "`n"
[System.IO.File]::WriteAllText($verify, $txt, (New-Object System.Text.UTF8Encoding($false)))

# ---------------------------------------------------------------- 6. package
Step "6/8" "package $PkgName"
if (Test-Path $Pkg) { Remove-Item -Force $Pkg }
& tar -czf $Pkg -C $Staging .
if ($LASTEXITCODE -ne 0) { throw "tar failed" }
Write-Host ("    size: {0} MB" -f [math]::Round((Get-Item $Pkg).Length / 1MB, 1))

# ---------------------------------------------------------------- 7. upload
Step "7/8" "upload and extract to $Target`:$RemoteDir"
& scp -o BatchMode=yes -o StrictHostKeyChecking=no $Pkg "${Target}:/tmp/gb28181-test.tar.gz"
if ($LASTEXITCODE -ne 0) { throw "scp failed" }

# Replaced app dirs must be wiped first: tar extraction only overwrites, so files
# removed from the package (e.g. a deleted page) would otherwise stay in the image.
# state/ recordings/ logs/ are runtime data and are left untouched.
#
# Config/ files edited from the console (platform SIP config, media server list,
# probe schedule, vision settings) must survive a redeploy: back them up before
# wiping server/, then restore them over the freshly extracted defaults.
$remoteScript = @'
set -e
mkdir -p {0}
cd {0}
mkdir -p .config-keep
for f in gb28181.xml mediaServers.json vision.json schedule.db schedule.db-wal schedule.db-shm; do
  if [ -f server/app/Config/$f ]; then cp -f server/app/Config/$f .config-keep/$f; fi
done
rm -rf server webadmin
tar -xzf /tmp/gb28181-test.tar.gz
rm -f /tmp/gb28181-test.tar.gz
for f in .config-keep/*; do
  if [ -f "$f" ]; then cp -f "$f" server/app/Config/; fi
done
echo EXTRACT_OK
ls -1 {0}
'@
$remoteCmd = $remoteScript -f $RemoteDir
$out = & ssh -o BatchMode=yes -o StrictHostKeyChecking=no $Target $remoteCmd
if ($LASTEXITCODE -ne 0) { throw "remote extract failed" }
$out

# ---------------------------------------------------------------- 8. up + verify
Step "8/8" "start platform containers (docker compose up -d --build --remove-orphans --force-recreate)"
$upCmd = "cd $RemoteDir; docker compose -p gb28181test up -d --build --remove-orphans --force-recreate 2>&1 | tail -n 20"
& ssh -o BatchMode=yes -o StrictHostKeyChecking=no $Target $upCmd

$probe = "sleep 15; bash $RemoteDir/verify-platform.sh $HttpPort"
& ssh -o BatchMode=yes -o StrictHostKeyChecking=no $Target $probe

Write-Host ""
Write-Host "================= PLATFORM DEPLOY DONE =================" -ForegroundColor Green
$hostOnly = $Target.Split('@')[-1]
Write-Host " Console : http://${hostOnly}:$HttpPort/"
Write-Host " API     : http://${hostOnly}:$HttpPort/open/v1/{Service}/{Method}"
Write-Host " Server  : http://127.0.0.1:$ServerPort/ (internal)"
Write-Host " SIP     : ${hostOnly}:5061/udp"
Write-Host ""
Write-Host " Media   : third-party; configure in console (System Settings -> Media Servers)"
Write-Host " Sim     : deploy separately (deploy-simulator.ps1)"
Write-Host " logs    : ssh $Target `"docker logs -f gb28181-test-web`" / gb28181-test-server"
Write-Host " stop    : ssh $Target `"cd $RemoteDir; docker compose -p gb28181test down`""
Write-Host "=======================================================" -ForegroundColor Green
