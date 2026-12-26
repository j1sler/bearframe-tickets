<#
.SYNOPSIS
  Makes a certificate for the lab server, and the lab's own certificate authority if there is none yet.
.DESCRIPTION
  Run it again to renew the certificate. A running server uses the new one within a minute.

  The authority can only vouch for names under lab.test, which do not exist on the internet. Its key stays in the folder
  "ca" and must never go to another machine. This script does not make this PC trust it, and there is no need to.

  Needs no administrator, changes nothing in Windows, and uses the server's own Docker image without a network.
.PARAMETER Name
  The name people type into the browser. It has to end with .lab.test.
.PARAMETER Root
  Where the folders "ca" and "tls" are kept. Not inside a git repository, because these are keys.
#>
[CmdletBinding()]
param(
    [string]$Name = 'tickets.lab.test',
    [string]$Root = (Join-Path $env:LOCALAPPDATA 'TicketWeave')
)
$ErrorActionPreference = 'Stop'
# The same setting as in compose.yaml.
$image = if ($env:TW_IMAGE) { $env:TW_IMAGE } else { 'ticketweave-server:lab' }

$Root = [IO.Path]::GetFullPath($Root)
$ca = Join-Path $Root 'ca'
$tls = Join-Path $Root 'tls'
. (Join-Path $PSScriptRoot 'key-folder.ps1')
$ca, $tls | ForEach-Object { Assert-KeyFolder $_ }
New-Item -ItemType Directory -Force -Path $ca, $tls | Out-Null
$ca, $tls | ForEach-Object { Protect-KeyFolder $_ }

# One at a time. Windows removes the file when this script ends, however it ends.
try { $lock = New-Object IO.FileStream((Join-Path $Root 'certificate.lock'), 'OpenOrCreate', 'ReadWrite', 'None', 1, 'DeleteOnClose') }
catch { throw 'Another run is making a certificate right now. Try again in a moment.' }

try {
    docker run --rm --pull never --network none --read-only --cap-drop ALL --security-opt no-new-privileges:true -v "${ca}:/ca" -v "${tls}:/tls" $image lab-certificate $Name /ca /tls
}
finally { $lock.Dispose() }
if ($LASTEXITCODE -ne 0) { throw 'No certificate was made. If the image is missing, run "docker compose build" first.' }
Write-Host "Server files: $tls"
Write-Host "For browsers in the lab, never for this PC: $(Join-Path $ca 'ca.crt')"
