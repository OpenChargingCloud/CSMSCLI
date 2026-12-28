<#
.SYNOPSIS
Startup smoke test for the CSMS on Windows CI legs.

Verifies --help exits 0, then starts the built CSMS in an isolated temporary
directory and checks:
  1. GET /               returns 200 with the embedded web interface (<title>CSMS</title>)
  2. GET /api/v1/status  returns 401 (JSON API locked without sign-in)
  3. SSH port            greets with an SSH-2.0-* banner
  4. "built from"        is present and (when -RequireCleanProvenance is set)
                         free of "unknown" or "-dirty" stamps.
#>
param(
    [string] $DllPath = "CSMSCLI\bin\Release\net11.0\cloud.charging.open.CSMS.dll",
    [int]    $HttpPort = 18125,
    [int]    $SshPort = 22125,
    [switch] $RequireCleanProvenance
)

$ErrorActionPreference = "Stop"

& dotnet $DllPath --help | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "CSMS --help exited with code $LASTEXITCODE."
}

$tmp = Join-Path ([System.IO.Path]::GetTempPath()) ("csms-smoke-" + [System.Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $tmp | Out-Null

$stdoutLog = Join-Path $tmp "stdout.log"
$stderrLog = Join-Path $tmp "stderr.log"
$proc = $null

try {
    $args = @(
        $DllPath,
        "--port",      $HttpPort,
        "--ssh-port",  $SshPort,
        "--accounts",  (Join-Path $tmp "accounts"),
        "--config",    (Join-Path $tmp "configuration.json"),
        "--no-log-file"
    )

    $proc = Start-Process -FilePath "dotnet" `
                          -ArgumentList $args `
                          -RedirectStandardOutput $stdoutLog `
                          -RedirectStandardError  $stderrLog `
                          -NoNewWindow `
                          -PassThru

    $http = [System.Net.Http.HttpClient]::new()
    $http.Timeout = [TimeSpan]::FromSeconds(5)

    try {
        $rootCode = 0
        $rootBody = ""
        for ($i = 0; $i -lt 60; $i++) {
            try {
                $resp = $http.GetAsync("http://127.0.0.1:$HttpPort/").GetAwaiter().GetResult()
                $rootCode = [int]$resp.StatusCode
                $rootBody = $resp.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                break
            }
            catch {
                if ($proc.HasExited) { break }
                Start-Sleep -Seconds 1
            }
        }

        $apiCode = 0
        try {
            $apiResp = $http.GetAsync("http://127.0.0.1:$HttpPort/api/v1/status").GetAwaiter().GetResult()
            $apiCode = [int]$apiResp.StatusCode
        }
        catch {
            $apiCode = 0
        }
    }
    finally {
        $http.Dispose()
    }

    $sshBanner = ""
    for ($i = 0; $i -lt 10; $i++) {
        $client = $null
        try {
            $client = [System.Net.Sockets.TcpClient]::new()
            $connectTask = $client.ConnectAsync("127.0.0.1", $SshPort)
            if ($connectTask.Wait(5000)) {
                $stream = $client.GetStream()
                $stream.ReadTimeout = 5000
                $reader = [System.IO.StreamReader]::new($stream, [System.Text.Encoding]::ASCII)
                $line = $reader.ReadLine()
                if ($line -and $line.StartsWith("SSH-2.0-")) {
                    $sshBanner = $line.Trim()
                    break
                }
            }
        }
        catch { }
        finally {
            if ($client) { $client.Dispose() }
        }
        if ($proc.HasExited) { break }
        Start-Sleep -Seconds 1
    }

    # The banner comes last, after every server is up: a CSMS stopped as soon as
    # they answered may not have said yet what it was built from. So it is waited
    # for, up to the first entry below that one, which is when it is said in full.
    for ($i = 0; $i -lt 40; $i++) {
        $said = @(Get-Content $stdoutLog -ErrorAction SilentlyContinue) -join "`n"
        if ($said -match '(?m)^  built from[^\n]*\n(?:   [^\n]*\n)*  \S') { break }
        if ($proc.HasExited) { break }
        Start-Sleep -Milliseconds 500
    }

    $wasRunning = -not $proc.HasExited
    if ($wasRunning) {
        $proc.Kill($true)
        $proc.WaitForExit(10000) | Out-Null
    }
    $proc = $null

    Write-Host "GET /                -> $rootCode"
    Write-Host "GET /api/v1/status   -> $apiCode"
    Write-Host "SSH $SshPort            -> $(if ($sshBanner) { $sshBanner } else { 'nothing' })"

    $logLines = @()
    if (Test-Path $stdoutLog) { $logLines += Get-Content $stdoutLog }
    if (Test-Path $stderrLog) { $logLines += Get-Content $stderrLog }

    $provenance = @()
    $inProv = $false
    foreach ($line in $logLines) {
        if ($line -match '^  built from') { $inProv = $true }
        elseif ($inProv -and $line -notmatch '^                 ') { $inProv = $false }
        if ($inProv) { $provenance += $line }
    }

    foreach ($line in $provenance) { Write-Host $line }

    $fault = $false
    if ($rootCode -ne 200) {
        Write-Host "The web interface did not answer."
        $fault = $true
    }
    elseif ($rootBody -notlike "*<title>CSMS</title>*") {
        Write-Host "Something answered, but it is not the embedded web interface."
        $fault = $true
    }

    if ($apiCode -ne 401) {
        Write-Host "The JSON API answered $apiCode where 401 was expected: it is supposed to be shut to anyone not signed in."
        $fault = $true
    }

    if (-not $sshBanner.StartsWith("SSH-2.0-")) {
        Write-Host "The SSH server did not answer on $SshPort."
        $fault = $true
    }

    if ($provenance.Count -eq 0) {
        Write-Host "The startup banner did not report any 'built from' provenance."
        $fault = $true
    }
    elseif ($RequireCleanProvenance -and (($provenance -join "`n") -match '(^|\s)unknown(\s|$)|-dirty')) {
        Write-Host "Build provenance contains 'unknown' or '-dirty' in a clean CI build."
        $fault = $true
    }

    if ($fault) {
        Write-Host ""
        if ($wasRunning) {
            Write-Host "It was still running when it was asked."
        }
        else {
            Write-Host "It was no longer running when it was asked."
        }
        Write-Host "What it said, without first-start secrets:"
        $logLines | Where-Object { $_ -notmatch 'password|private key' } | ForEach-Object { Write-Host $_ }
        exit 1
    }
}
finally {
    if ($proc -and -not $proc.HasExited) {
        try { $proc.Kill($true); $proc.WaitForExit(5000) | Out-Null } catch { }
    }
    if (Test-Path $tmp) {
        Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
    }
}
