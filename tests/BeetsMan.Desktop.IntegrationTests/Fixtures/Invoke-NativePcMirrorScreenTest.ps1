<#
.SYNOPSIS
    Runs the PC Mirrors and Sync Overview tests against two disposable native Syncthing instances.
.DESCRIPTION
    2026-11-27: Capture the acknowledged STB10 controls for TEST-FILESYNC-001 and FR-FILESYNC-001#ac-mirror.
    Run from the repository root on Linux with Syncthing available on PATH.
#>
[CmdletBinding(SupportsShouldProcess)]
param()

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (-not $IsLinux) { throw 'The native mirror screen fixture runs on Linux.' }
$workspace = (Resolve-Path -LiteralPath '.').Path
$runId = 'native-mirror-screen-' + (Get-Date -Format yyyyMMddTHHmmss)
$run = Join-Path $workspace "TestResults/$runId"
$syncthing = (Get-Command syncthing -CommandType Application -ErrorAction Stop).Source
$source = Join-Path $run 'source'
$received = Join-Path $run 'receiver'
$fixture = Join-Path $workspace 'tests/BeetsMan.Desktop.IntegrationTests/Fixtures'
$seed = Join-Path $fixture 'tone-44100-mono.m4a'
$pending = Join-Path $fixture 'tone-44100-stereo.m4a'
$folderId = 'beets-man-native-pc-mirror'
$group = 'BeetsMan.Desktop.IntegrationTests'
if (-not (Test-Path -LiteralPath $seed -PathType Leaf) -or -not (Test-Path -LiteralPath $pending -PathType Leaf) -or
    (Test-Path -LiteralPath $run)) { throw 'The isolated run needs both media fixtures and a new test directory.' }
if (-not $PSCmdlet.ShouldProcess($run, 'Run isolated native Syncthing sender and receiver with production PC mirror controls')) { return }

function New-MirrorPeer {
    [CmdletBinding(SupportsShouldProcess)]
    param([string]$Name, [string]$Folder, [string]$Mode)
    $base = Join-Path $run $Name
    if (-not $PSCmdlet.ShouldProcess($base, 'Create a dedicated Syncthing test profile')) { return }
    $null = New-Item -Type Directory -Path $base
    [IO.File]::SetUnixFileMode($base, [IO.UnixFileMode]'UserRead,UserWrite,UserExecute')
    & $syncthing generate "--home=$base" --no-port-probing | Out-Null
    $path = Join-Path $base 'config.xml'
    $config = [xml][IO.File]::ReadAllText($path)
    [pscustomobject]@{Name=$Name; Home=$base; Folder=$Folder; Mode=$Mode; Path=$path; Config=$config;
        Id=$config.SelectSingleNode('/configuration/device').GetAttribute('id'); GuiPort=0; ListenPort=0; Process=$null}
}

function Set-MirrorXml {
    [CmdletBinding(SupportsShouldProcess)]
    param([xml]$Config, [string]$Name, [string]$Value)
    $node = $Config.SelectSingleNode("/configuration/$Name")
    if (-not $node) { throw "The generated Syncthing configuration lacks $Name." }
    if ($PSCmdlet.ShouldProcess($Name, 'Set a value in the dedicated in-memory test profile')) { $node.InnerText = $Value }
}

function Initialize-MirrorPeer($Peer, $Other) {
    $config = $Peer.Config
    foreach ($node in $config.SelectNodes('/configuration/folder')) { $null = $node.ParentNode.RemoveChild($node) }
    $device = $config.CreateElement('device')
    $device.SetAttribute('id', $Other.Id)
    $device.SetAttribute('name', $Other.Name)
    $address = $config.CreateElement('address')
    $address.InnerText = "tcp://127.0.0.1:$($Other.ListenPort)"
    $null = $device.AppendChild($address)
    $null = $config.DocumentElement.AppendChild($device)
    $folder = $config.CreateElement('folder')
    $folder.SetAttribute('id', $folderId)
    $folder.SetAttribute('path', $Peer.Folder)
    $folder.SetAttribute('type', $Peer.Mode)
    $folder.SetAttribute('fsWatcherEnabled', 'false')
    $folder.SetAttribute('rescanIntervalS', '0')
    foreach ($id in $Peer.Id,$Other.Id) {
        $member = $config.CreateElement('device')
        $member.SetAttribute('id', $id)
        $null = $folder.AppendChild($member)
    }
    $null = $config.DocumentElement.AppendChild($folder)
    Set-MirrorXml $config 'gui/address' "127.0.0.1:$($Peer.GuiPort)"
    Set-MirrorXml $config 'options/listenAddress' "tcp://127.0.0.1:$($Peer.ListenPort)"
    foreach ($option in 'globalAnnounceEnabled','localAnnounceEnabled','relaysEnabled','natEnabled','crashReportingEnabled') {
        Set-MirrorXml $config "options/$option" 'false'
    }
    Set-MirrorXml $config 'options/urAccepted' '-1'
    $config.Save($Peer.Path)
    [IO.File]::SetUnixFileMode($Peer.Path, [IO.UnixFileMode]'UserRead,UserWrite')
}

function Stop-MirrorPeer {
    [CmdletBinding(SupportsShouldProcess)]
    param($Peer)
    if (-not $Peer.Process) { return }
    if (-not $PSCmdlet.ShouldProcess($Peer.Home, 'Stop the case-owned Syncthing test process')) { return }
    try {
        if (-not $Peer.Process.HasExited) {
            $key = $Peer.Config.SelectSingleNode('/configuration/gui/apikey').InnerText
            try {
                $null = Invoke-RestMethod -Uri "http://127.0.0.1:$($Peer.GuiPort)/rest/system/shutdown" -Method Post `
                    -Headers @{'X-API-Key'=$key} -NoProxy -OperationTimeoutSeconds 2
            } catch [System.Net.Http.HttpRequestException] {
                if (-not $Peer.Process.HasExited) { $Peer.Process.Kill($true) }
            } catch [System.Threading.Tasks.TaskCanceledException] {
                if (-not $Peer.Process.HasExited) { $Peer.Process.Kill($true) }
            }
            if (-not $Peer.Process.WaitForExit(5000)) {
                $Peer.Process.Kill($true)
                if (-not $Peer.Process.WaitForExit(5000)) { throw 'A dedicated Syncthing test instance did not exit.' }
            }
        }
    } finally { $Peer.Process.Dispose() }
}

foreach ($variable in Get-ChildItem Env: | Where-Object Name -CMatch '^ST[A-Z_]+$') {
    [Environment]::SetEnvironmentVariable($variable.Name, $null, 'Process')
}
$null = New-Item -Type Directory -Path $source,$received
[IO.File]::Copy($seed, (Join-Path $source '01 Seed.m4a'))
[IO.File]::Copy($pending, (Join-Path $run '02 Pending.m4a'))
$senderPeer = New-MirrorPeer 'send-config' $source 'sendonly'
$receiverPeer = New-MirrorPeer 'receive-config' $received 'receiveonly'
$listeners = [Collections.Generic.List[Net.Sockets.TcpListener]]::new()
try {
    foreach ($peer in $senderPeer,$receiverPeer) {
        foreach ($property in 'GuiPort','ListenPort') {
            $socket = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
            $listeners.Add($socket)
            $socket.Start()
            $peer.$property = $socket.LocalEndpoint.Port
        }
    }
    Initialize-MirrorPeer $senderPeer $receiverPeer
    Initialize-MirrorPeer $receiverPeer $senderPeer
} finally { foreach ($socket in $listeners) { $socket.Stop() } }

try {
    foreach ($peer in $senderPeer,$receiverPeer) {
        $peer.Process = Start-Process -FilePath $syncthing -ArgumentList @('serve', "--home=$($peer.Home)", '--no-restart',
            '--no-browser', '--no-upgrade', '--no-port-probing') -PassThru -RedirectStandardOutput (Join-Path $peer.Home 'stdout.log') `
            -RedirectStandardError (Join-Path $peer.Home 'stderr.log')
    }
    $env:BEETSMAN_TEST_NATIVE_PC_MIRROR = $run
    $env:BEETSMAN_TEST_UI_FRAMES = Join-Path $run 'frames'
    ./build.ps1 TestGroups --test-groups "${group}:PcMirrorScreenTests,SyncOverviewScreenTests" --test-run-id $runId
    $trx = Join-Path $run "groups/$group/$group.trx"
    $counts = ([xml](Get-Content -LiteralPath $trx -Raw)).TestRun.ResultSummary.Counters
    if ([int]$counts.passed -ne 11 -or $counts.passed -ne $counts.total -or [int]$counts.failed -or [int]$counts.notExecuted) {
        throw 'The focused live PC mirror run must pass all 11 cases.'
    }
    $receipt = Get-Content -LiteralPath (Join-Path $run 'mirror-result.json') -Raw | ConvertFrom-Json
    if ($receipt.ResumeRevision -le $receipt.PauseRevision -or $receipt.SeedFiles -ne 1 -or $receipt.ReceivedFiles -ne 2 -or
        $receipt.ReceiverScanEvent -le 0 -or $receipt.PendingSha256 -cne (Get-FileHash -LiteralPath $pending).Hash -or
        $receipt.SeedSha256 -cne (Get-FileHash -LiteralPath $seed).Hash) { throw 'The live receiver receipt differs from its fixture.' }
    $frames = @(Get-ChildItem -LiteralPath $env:BEETSMAN_TEST_UI_FRAMES -Filter '*.png' -File | ForEach-Object {
        @{name=$_.Name; sha256=(Get-FileHash -LiteralPath $_.FullName).Hash; bytes=$_.Length}
    })
    if ($frames.Count -ne 4) { throw 'Expected four rendered transition frames.' }
    $result = [ordered]@{ TestRun=$runId; Passed=11; Trx=$trx; Native=& $syncthing --version; Observations=$receipt; Screens=$frames }
} finally {
    try { Stop-MirrorPeer $receiverPeer } finally { Stop-MirrorPeer $senderPeer }
}
$result.PeersStopped = $true
$result | ConvertTo-Json -Depth 8 | Tee-Object -FilePath (Join-Path $run 'result.json')
