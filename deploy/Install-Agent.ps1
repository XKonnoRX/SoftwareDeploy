<#
.SYNOPSIS
  Устанавливает (или обновляет) агент SoftwareDeploy локально или на удалённые компьютеры.

.EXAMPLE
  # Локально
  .\Install-Agent.ps1 -ServerUrl http://deploy01.corp.local:5080

.EXAMPLE
  # На список машин через WinRM (нужен доступ администратора к ним)
  .\Install-Agent.ps1 -ServerUrl http://deploy01:5080 -ComputerName PC01,PC02,PC03

.EXAMPLE
  # На все включённые компьютеры OU (нужен модуль ActiveDirectory)
  $pcs = Get-ADComputer -SearchBase 'OU=Workstations,DC=corp,DC=local' -Filter 'Enabled -eq $true' | Select-Object -Expand Name
  .\Install-Agent.ps1 -ServerUrl http://deploy01:5080 -ComputerName $pcs

.NOTES
  Разово агент можно раздать и через GPO (скрипт автозагрузки компьютера с этим файлом и -ServerUrl):
  дальше всё ПО ставится уже агентом, без ожидания GPO.
#>
param(
    [Parameter(Mandatory)] [string]$ServerUrl,
    [string[]]$ComputerName,
    [string]$SourceDir,
    [string]$InstallDir = "$env:ProgramFiles\SoftwareDeploy Agent",
    # Запуск двойным кликом: сам запрашивает права администратора и оставляет окно открытым.
    [switch]$Interactive
)

# Не в param: при запуске через powershell -File $PSScriptRoot там ещё пуст.
if (-not $SourceDir) { $SourceDir = Join-Path $PSScriptRoot 'Agent' }

$ErrorActionPreference = 'Stop'

$installBlock = {
    param([string]$Src, [string]$Dir, [string]$Url)
    $ErrorActionPreference = 'Stop'
    $name = 'SoftwareDeployAgent'
    $svc = Get-Service $name -ErrorAction SilentlyContinue
    if ($svc -and $svc.Status -ne 'Stopped') { Stop-Service $name -Force; Start-Sleep 2 }

    New-Item -ItemType Directory -Force $Dir | Out-Null
    Copy-Item (Join-Path $Src '*') $Dir -Recurse -Force

    $cfgPath = Join-Path $Dir 'appsettings.json'
    $cfg = Get-Content $cfgPath -Raw | ConvertFrom-Json
    $cfg.Agent.ServerUrl = $Url
    $cfg | ConvertTo-Json -Depth 6 | Set-Content -Encoding utf8 $cfgPath

    # Только SYSTEM и администраторы могут менять файлы агента и его данные.
    icacls $Dir /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX' | Out-Null
    $data = Join-Path $env:ProgramData 'SoftwareDeploy'
    New-Item -ItemType Directory -Force $data | Out-Null
    icacls $data /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' | Out-Null

    $exe = Join-Path $Dir 'SoftwareDeploy.Agent.exe'
    if (-not $svc) {
        New-Service -Name $name -BinaryPathName "`"$exe`"" -DisplayName 'SoftwareDeploy Agent' `
            -Description 'Установка и мониторинг ПО по назначениям сервера SoftwareDeploy' -StartupType Automatic | Out-Null
        sc.exe config $name start= delayed-auto | Out-Null
        sc.exe failure $name reset= 86400 actions= restart/5000/restart/30000/restart/60000 | Out-Null
    }
    Start-Service $name
    "$($env:COMPUTERNAME): агент установлен и запущен"
}

# Сетевой диск (Z:) в окне администратора не виден, поэтому берём настоящий путь \\сервер\папка.
function Get-RealPath([string]$Path) {
    if ($Path -match '^([A-Za-z]:)(.*)$') {
        $tail = $Matches[2]
        $disk = Get-CimInstance Win32_LogicalDisk -Filter "DeviceID='$($Matches[1])'" -ErrorAction SilentlyContinue
        if ($disk.DriveType -eq 4 -and $disk.ProviderName) { return $disk.ProviderName.TrimEnd('\') + $tail }
    }
    $Path
}

# Команда для окна администратора. EncodedCommand избавляет от проблем с кавычками и пробелами в пути.
function Get-ElevatedCommand([string]$Script, [string]$Url) {
    $q = { param($s) "'" + $s.Replace("'", "''") + "'" }
    $text = @"
`$f = $(& $q $Script)
if (Test-Path -LiteralPath `$f) { & `$f -Interactive -ServerUrl $(& $q $Url) }
else {
    Write-Host "Учётная запись администратора `$env:USERNAME не видит `$f" -ForegroundColor Red
    Write-Host 'Скопируйте папку установщика на этот компьютер и запустите оттуда.'
    Read-Host 'Нажмите Enter, чтобы закрыть'
}
"@
    [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($text))
}

if ($Interactive) {
    $me = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    if (-not $me.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        try {
            Start-Process powershell.exe -Verb RunAs -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass',
                '-EncodedCommand', (Get-ElevatedCommand (Get-RealPath $PSCommandPath) $ServerUrl)
        }
        catch {
            Write-Host "Агент не установлен: нужны права администратора. $($_.Exception.Message)" -ForegroundColor Red
            exit 1
        }
        exit 0
    }

    try {
        Write-Host 'Устанавливаю агент SoftwareDeploy…'
        Write-Host (& $installBlock $SourceDir $InstallDir $ServerUrl) -ForegroundColor Green
        try {
            Invoke-WebRequest "$ServerUrl/health" -UseBasicParsing -TimeoutSec 10 | Out-Null
            Write-Host "Сервер $ServerUrl доступен. Компьютер скоро появится в консоли."
        }
        catch {
            Write-Host "Сервер $ServerUrl с этого компьютера не отвечает: $($_.Exception.Message)" -ForegroundColor Yellow
            Write-Host 'Агент подключится сам, когда сервер станет доступен. Проверьте адрес и брандмауэр.'
        }
    }
    catch { Write-Host "Ошибка установки: $($_.Exception.Message)" -ForegroundColor Red }
    Read-Host 'Нажмите Enter, чтобы закрыть' | Out-Null
    return
}

if (-not $ComputerName) {
    & $installBlock $SourceDir $InstallDir $ServerUrl
    return
}

foreach ($pc in $ComputerName) {
    try {
        $s = New-PSSession -ComputerName $pc
        try {
            $remoteTmp = Invoke-Command -Session $s { $p = Join-Path $env:TEMP 'SoftwareDeployAgentSetup'; Remove-Item $p -Recurse -Force -ErrorAction SilentlyContinue; New-Item -ItemType Directory $p | Select-Object -Expand FullName }
            Copy-Item (Join-Path $SourceDir '*') -Destination $remoteTmp -ToSession $s -Recurse -Force
            Invoke-Command -Session $s -ScriptBlock $installBlock -ArgumentList $remoteTmp, $InstallDir, $ServerUrl
            Invoke-Command -Session $s { param($p) Remove-Item $p -Recurse -Force -ErrorAction SilentlyContinue } -ArgumentList $remoteTmp
        }
        finally { Remove-PSSession $s }
    }
    catch { Write-Warning "${pc}: $($_.Exception.Message)" }
}
