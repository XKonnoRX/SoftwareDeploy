<#
.SYNOPSIS
  Собирает папку с установщиком агента, который запускается двойным кликом. Адрес сервера вписан внутрь.

.EXAMPLE
  .\New-AgentInstaller.ps1 -ServerUrl http://deploy01.corp.local:5080

.EXAMPLE
  # Сразу открыть папку по сети только для чтения (запускать от имени администратора)
  .\New-AgentInstaller.ps1 -ServerUrl http://deploy01.corp.local:5080 -Output C:\AgentSetup -ShareName 'agent$'
#>
param(
    [Parameter(Mandatory)] [ValidatePattern('^https?://[A-Za-z0-9.\-]+(:\d+)?/?$')] [string]$ServerUrl,
    [string]$Output,
    [string]$ShareName
)

# Не в param: при запуске через powershell -File $PSScriptRoot там ещё пуст.
if (-not $Output) { $Output = Join-Path $PSScriptRoot 'AgentSetup' }

$ErrorActionPreference = 'Stop'

$agentDir = Join-Path $PSScriptRoot 'Agent'
if (-not (Test-Path (Join-Path $agentDir 'SoftwareDeploy.Agent.exe'))) {
    throw "Не найден $agentDir\SoftwareDeploy.Agent.exe. Запускайте скрипт из папки publish после build.ps1."
}

$cmdName = 'Установить агент.cmd'
$Output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
# Не трогаем чужую папку: ниже меняются файлы и права.
if ((Test-Path -LiteralPath $Output) -and (Get-ChildItem -LiteralPath $Output -Force) -and
    -not (Test-Path -LiteralPath (Join-Path $Output $cmdName))) {
    throw "Папка $Output не пуста. Укажите новую папку в -Output."
}

if ($ShareName) {
    $me = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    if (-not $me.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Чтобы создать сетевую папку, запустите PowerShell от имени администратора.'
    }
    $share = Get-SmbShare -Name $ShareName -ErrorAction SilentlyContinue
    if ($share -and $share.Path.TrimEnd('\') -ne $Output.TrimEnd('\')) {
        throw "Сетевая папка $ShareName уже есть и указывает на $($share.Path). Выберите другое имя."
    }
}

New-Item -ItemType Directory -Force (Join-Path $Output 'Agent') | Out-Null
Copy-Item (Join-Path $agentDir '*') (Join-Path $Output 'Agent') -Recurse -Force
Copy-Item (Join-Path $PSScriptRoot 'Install-Agent.ps1') $Output -Force

# Внутри только ASCII: cmd читает файл в кодировке консоли.
$cmd = @(
    '@echo off'
    'powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-Agent.ps1" -Interactive -ServerUrl ' + $ServerUrl.TrimEnd('/')
    'if errorlevel 1 pause'
) -join "`r`n"
[IO.File]::WriteAllText((Join-Path $Output $cmdName), $cmd + "`r`n", [Text.Encoding]::ASCII)

if ($ShareName) {
    # Установщик запускают с правами администратора, поэтому менять его могут только администраторы.
    icacls $Output /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-11:(OI)(CI)RX' | Out-Null
    if ($LASTEXITCODE) { throw "Не удалось выставить права на $Output" }
    if (-not $share) {
        $readers = ([Security.Principal.SecurityIdentifier]'S-1-5-11').Translate([Security.Principal.NTAccount]).Value
        New-SmbShare -Name $ShareName -Path $Output -ReadAccess $readers | Out-Null
    }
    "Готово: \\$env:COMPUTERNAME\$ShareName\$cmdName"
}
else {
    "Готово: $Output\$cmdName"
    'Если откроете папку по сети, разрешите запись в неё только администраторам.'
}
