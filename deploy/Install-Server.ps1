<#
.SYNOPSIS
  Устанавливает сервер SoftwareDeploy как службу Windows.

.EXAMPLE
  .\Install-Server.ps1 -AdminGroup 'CORP\SoftwareDeploy Admins'

.EXAMPLE
  # HTTPS с сертификатом из хранилища LocalMachine\My
  .\Install-Server.ps1 -AdminGroup 'CORP\SD Admins' -HttpsPort 5443 -CertThumbprint 'AB12...'
#>
param(
    [Parameter(Mandatory)] [string]$AdminGroup,
    [string]$InstallDir = "$env:ProgramFiles\SoftwareDeploy Server",
    [string]$SourceDir,
    [int]$HttpPort = 5080,
    [int]$HttpsPort = 0,
    [string]$CertThumbprint,
    [string]$ServiceName = 'SoftwareDeployServer'
)

# Не в param: при запуске через powershell -File $PSScriptRoot там ещё пуст.
if (-not $SourceDir) { $SourceDir = Join-Path $PSScriptRoot 'Server' }

$ErrorActionPreference = 'Stop'
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Запустите от имени администратора'
}

$svc = Get-Service $ServiceName -ErrorAction SilentlyContinue
if ($svc) { Stop-Service $ServiceName -Force }

New-Item -ItemType Directory -Force $InstallDir | Out-Null
# data\ (БД и пакеты) не трогаем при обновлении
Get-ChildItem $SourceDir | Where-Object Name -ne 'data' | Copy-Item -Destination $InstallDir -Recurse -Force

$endpoints = [ordered]@{}
if ($HttpPort -gt 0) { $endpoints.Http = @{ Url = "http://*:$HttpPort" } }
if ($HttpsPort -gt 0) {
    if (-not $CertThumbprint) { throw 'Для HTTPS укажите -CertThumbprint' }
    $endpoints.Https = @{ Url = "https://*:$HttpsPort"; Certificate = @{ Subject = (Get-Item "Cert:\LocalMachine\My\$CertThumbprint").GetNameInfo('SimpleName', $false); Store = 'My'; Location = 'LocalMachine'; AllowInvalid = $false } }
}
$prod = @{
    Kestrel = @{ Endpoints = $endpoints }
    Deploy  = @{ DevMode = $false; AdminGroups = @($AdminGroup) }
}
$prod | ConvertTo-Json -Depth 6 | Set-Content -Encoding utf8 (Join-Path $InstallDir 'appsettings.Production.json')

$exe = Join-Path $InstallDir 'SoftwareDeploy.Server.exe'
if (-not $svc) {
    # LocalSystem: сервер работает под учётной записью компьютера, поэтому
    # Kerberos для HTTP/<сервер> работает без отдельной регистрации SPN.
    New-Service -Name $ServiceName -BinaryPathName "`"$exe`"" -DisplayName 'SoftwareDeploy Server' `
        -Description 'Централизованная установка и мониторинг ПО' -StartupType Automatic | Out-Null
    sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/30000/restart/60000 | Out-Null
}

foreach ($p in @($HttpPort, $HttpsPort) | Where-Object { $_ -gt 0 }) {
    $rule = "SoftwareDeploy Server $p"
    if (-not (Get-NetFirewallRule -DisplayName $rule -ErrorAction SilentlyContinue)) {
        New-NetFirewallRule -DisplayName $rule -Direction Inbound -Protocol TCP -LocalPort $p -Action Allow -Profile Domain | Out-Null
    }
}

Start-Service $ServiceName
Write-Host "Сервер установлен: $InstallDir" -ForegroundColor Green
Write-Host "Консоль: http://$($env:COMPUTERNAME):$HttpPort/" -ForegroundColor Green
