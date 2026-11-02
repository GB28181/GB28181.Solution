<#
  Local desktop test environment for GB28181 (server + WinTool + simulator).

  Usage:
    powershell -NoProfile -ExecutionPolicy Bypass -File start-local.ps1 -Action start
    powershell -NoProfile -ExecutionPolicy Bypass -File start-local.ps1 -Action stop
    powershell -NoProfile -ExecutionPolicy Bypass -File start-local.ps1 -Action status

  What it starts:
    1) GB28181.Server  (published to %TEMP%\gb28181-local, http://0.0.0.0:82, SIP 5061)
    2) GB28181.WebAdmin (published to %TEMP%\gb28181-local-webadmin, http://0.0.0.0:60501,
                        serves web/ and proxies /v1 + /swagger to GB28181.Server)
    3) WinTool         (SIP 5063, local RTP receive on 9000, auto-clicks the "Start" button)
    4) Simulator       (python, registers to WinTool 5063, pushes PS to <local-ip>:9000)

  Notes:
    - WinTool's SIP port is 5063 because another local GB28181.Server may already hold 5061.
    - Runtime config files are patched only inside the publish/Release folders, never in the repo.
    - ASCII-only on purpose: Windows PowerShell 5.1 parses .ps1 as ANSI unless it has a BOM.
#>
param(
    [ValidateSet('start', 'stop', 'status')]
    [string]$Action = 'start',

    [int]$HttpPort       = 60501,
    [int]$ServerPort     = 82,
    [int]$ServerSipPort  = 5061,
    [int]$WinToolSipPort = 5063,
    [int]$MediaPort      = 9000,
    [int]$SimLocalPort   = 5064,
    [string]$DeviceId    = '34020000001320000001'
)

$ErrorActionPreference = 'Stop'

$Root        = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$Solution    = Join-Path $Root 'GB28181.Solution'
$ServerProj  = Join-Path $Solution 'GB28181.Server\GB28181.Server.csproj'
$PublishDir  = Join-Path $env:TEMP 'gb28181-local'
$WebProj     = Join-Path $Root 'GB28181.WebAdmin\GB28181.WebAdmin.csproj'
$WebPublish  = Join-Path $env:TEMP 'gb28181-local-webadmin'
$WinToolDir  = Join-Path $Solution 'GB28181.WinTool\bin\Release\net10.0-windows'
$WinToolExe  = Join-Path $WinToolDir 'GB28181.WinTool.exe'
$SimScript   = Join-Path $Root 'GB28181.WebAdmin\deploy\simulator\gb28181_sim.py'
$PsSample    = Join-Path $env:TEMP 'sample.ps'
$SimLog      = Join-Path $env:TEMP 'sim-local.log'

function Get-LocalIp {
    $ip = Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue |
          Where-Object { $_.IPAddress -notlike '127.*' -and $_.IPAddress -notlike '169.254*' } |
          Select-Object -First 1 -ExpandProperty IPAddress
    if (-not $ip) { $ip = '127.0.0.1' }
    return $ip
}

function Stop-ByCommandLine([string]$ProcessName, [string]$Pattern) {
    # Match BOTH the image name and the command line: a bare command-line match would also
    # hit PowerShell/terminal processes that merely mention the pattern (and kill the session).
    $procs = Get-CimInstance Win32_Process |
             Where-Object { $_.Name -eq $ProcessName -and $_.CommandLine -and $_.CommandLine -like $Pattern }
    foreach ($p in $procs) {
        try { Stop-Process -Id $p.ProcessId -Force -ErrorAction Stop; Write-Host ("  stopped " + $p.Name + " pid " + $p.ProcessId) } catch { }
    }
}

function Invoke-Button([int]$ProcessId, [string]$Name) {
    Add-Type -AssemblyName UIAutomationClient
    Add-Type -AssemblyName UIAutomationTypes
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $ProcessId)
    $win = $root.FindFirst([System.Windows.Automation.TreeScope]::Children, $cond)
    if (-not $win) { return $false }
    $bc = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::NameProperty, $Name)
    $btn = $win.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $bc)
    if (-not $btn) { return $false }
    $btn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    return $true
}

function Patch-XmlValue([string]$Path, [string]$Element, [string]$Value) {
    if (-not (Test-Path $Path)) { return }
    # MUST use explicit UTF-8 (no BOM): PowerShell 5.1's Get-Content/Set-Content default to ANSI,
    # which corrupts the Chinese text in this XML and makes the server fail with
    # "Invalid character in the given encoding".
    $raw = [System.IO.File]::ReadAllText($Path, [System.Text.Encoding]::UTF8)
    $raw = $raw -replace ("<" + $Element + ">[^<]*</" + $Element + ">"), ("<" + $Element + ">" + $Value + "</" + $Element + ">")
    [System.IO.File]::WriteAllText($Path, $raw, (New-Object System.Text.UTF8Encoding($false)))
}

function Show-Status {
    Write-Host ''
    Write-Host '--- processes ---'
    Get-CimInstance Win32_Process |
        Where-Object { ($_.Name -eq 'dotnet.exe' -and $_.CommandLine -like '*GB28181.Server.dll*') -or
                       ($_.Name -eq 'dotnet.exe' -and $_.CommandLine -like '*GB28181.WebAdmin.dll*') -or
                       ($_.Name -eq 'python.exe' -and $_.CommandLine -like '*gb28181_sim.py*') -or
                       $_.Name -eq 'GB28181.WinTool.exe' } |
        Select-Object ProcessId, Name, @{n = 'Cmd'; e = { $_.CommandLine.Substring(0, [Math]::Min(90, $_.CommandLine.Length)) } } |
        Format-Table -AutoSize
    Write-Host '--- listening ---'
    (netstat -ano | Select-String -Pattern (":" + $HttpPort + " |:" + $ServerPort + " |:" + $ServerSipPort + " |:" + $WinToolSipPort + " |:" + $MediaPort + " ")) |
        Select-Object -First 12
}

switch ($Action) {

    'stop' {
        Write-Host 'Stopping local environment...'
        Get-CimInstance Win32_Process |
            Where-Object { $_.Name -eq 'GB28181.WinTool.exe' } |
            ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue; Write-Host ("  stopped WinTool pid " + $_.ProcessId) }
        Stop-ByCommandLine 'python.exe' '*gb28181_sim.py*'
        Stop-ByCommandLine 'dotnet.exe' '*GB28181.WebAdmin.dll*'
        Stop-ByCommandLine 'dotnet.exe' '*GB28181.Server.dll*'
        Start-Sleep -Seconds 1
        Show-Status
    }

    'status' {
        Show-Status
    }

    'start' {
        $localIp = Get-LocalIp
        Write-Host ("Local IP: " + $localIp)

        # ---- 1) server ----------------------------------------------------
        if (-not (Test-Path (Join-Path $PublishDir 'GB28181.Server.dll'))) {
            Write-Host 'Publishing GB28181.Server...'
            dotnet publish $ServerProj -c Release -o $PublishDir --nologo -v q
            if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }
        }
        $serverCfg = Join-Path $PublishDir 'Config\gb28181.xml'
        Patch-XmlValue $serverCfg 'LocalIP'   $localIp
        Patch-XmlValue $serverCfg 'LocalPort' $ServerSipPort
        Patch-XmlValue $serverCfg 'MediaIP'   $localIp
        Patch-XmlValue $serverCfg 'MediaPort' $MediaPort

        Write-Host ("Starting server on http://0.0.0.0:" + $ServerPort + " ...")
        Start-Process -FilePath 'dotnet' `
            -ArgumentList @((Join-Path $PublishDir 'GB28181.Server.dll'), '--urls', ('http://0.0.0.0:' + $ServerPort)) `
            -WorkingDirectory $PublishDir -WindowStyle Hidden | Out-Null
        Start-Sleep -Seconds 8

        # ---- 2) webadmin console ------------------------------------------
        Write-Host 'Publishing GB28181.WebAdmin...'
        dotnet publish $WebProj -c Release -o $WebPublish --nologo -v q
        if ($LASTEXITCODE -ne 0) { throw 'dotnet publish webadmin failed' }

        Write-Host ("Starting web console on http://0.0.0.0:" + $HttpPort + " ...")
        Start-Process -FilePath 'dotnet' `
            -ArgumentList @(
                (Join-Path $WebPublish 'GB28181.WebAdmin.dll'),
                '--urls', ('http://0.0.0.0:' + $HttpPort),
                '--Backend', ('http://127.0.0.1:' + $ServerPort)) `
            -WorkingDirectory $WebPublish -WindowStyle Hidden | Out-Null
        Start-Sleep -Seconds 5

        # ---- 3) WinTool ---------------------------------------------------
        if (-not (Test-Path $WinToolExe)) { throw ("WinTool not built: " + $WinToolExe) }
        $wtCfg = Join-Path $WinToolDir 'Config\gb28181.xml'
        if (-not (Test-Path $wtCfg)) {
            Copy-Item -Recurse -Force (Join-Path $Solution 'GB28181.WinTool\Config') (Join-Path $WinToolDir 'Config')
        }
        Patch-XmlValue $wtCfg 'LocalIP'   '127.0.0.1'
        Patch-XmlValue $wtCfg 'LocalPort' $WinToolSipPort
        Patch-XmlValue $wtCfg 'MediaIP'   $localIp
        Patch-XmlValue $wtCfg 'MediaPort' $MediaPort

        Write-Host 'Starting WinTool...'
        $wt = Start-Process -FilePath $WinToolExe -WorkingDirectory $WinToolDir -PassThru
        # Wait until the main window handle exists, then click [Start]. Clicking too early
        # (or before the window is automation-visible) silently fails.
        for ($i = 0; $i -lt 40 -and $wt.MainWindowHandle -eq 0; $i++) {
            Start-Sleep -Milliseconds 500
            $wt.Refresh()
        }
        Start-Sleep -Seconds 2
        # Button caption is U+542F U+52A8 ("start"). Do NOT put the literal in this file:
        # Windows PowerShell 5.1 parses .ps1 as ANSI unless it has a BOM, so non-ASCII text
        # would be mangled and the lookup would never match.
        $startText = [string]([char]0x542F) + [string]([char]0x52A8)
        $clicked = $false
        for ($i = 0; $i -lt 10 -and -not $clicked; $i++) {
            $clicked = Invoke-Button $wt.Id $startText
            if (-not $clicked) { Start-Sleep -Seconds 1 }
        }
        if ($clicked) { Write-Host '  clicked [Start]' }
        else { Write-Host '  WARNING: could not click [Start] - please click it manually in WinTool' }
        Start-Sleep -Seconds 3

        # ---- 4) simulator -------------------------------------------------
        $simArgs = @(
            $SimScript,
            '--platform-host', '127.0.0.1',
            '--platform-port', $WinToolSipPort,
            '--platform-id', '34020000002000000001',
            '--local-ip', '127.0.0.1',
            '--local-port', $SimLocalPort,
            '--device-id', $DeviceId,
            '--device-name', 'desktop-camera',
            '--media-ip', $localIp
        )
        if (Test-Path $PsSample) {
            $simArgs += @('--stream-file', $PsSample, '--stream-duration', '3')
            Write-Host 'Simulator: streaming enabled'
        }
        else {
            $simArgs += '--no-stream'
            Write-Host ('Simulator: no PS sample at ' + $PsSample + ' -> signalling only')
        }
        Start-Process -FilePath 'python' -ArgumentList $simArgs `
            -RedirectStandardOutput $SimLog -RedirectStandardError ($SimLog + '.err') -WindowStyle Hidden | Out-Null

        Start-Sleep -Seconds 5
        Start-Process ('http://127.0.0.1:' + $HttpPort + '/') | Out-Null
        Write-Host ''
        Write-Host 'Environment started.'
        Write-Host ('  Console : http://127.0.0.1:' + $HttpPort + '/')
        Write-Host ('  Server  : http://127.0.0.1:' + $ServerPort + '/ (internal)')
        Write-Host ('  WinTool : SIP 127.0.0.1:' + $WinToolSipPort + ', RTP udp/' + $MediaPort)
        Write-Host ('  Sim log : ' + $SimLog)
        Show-Status
    }
}
