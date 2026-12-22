<#
.SYNOPSIS
  Собирает сервер и агент в папку .\publish (self-contained, .NET на клиентах не нужен).
#>
param(
    [string]$Output,
    # Версия сервера и агента, например 1.2.0. Пусто — из файлов .csproj.
    [ValidatePattern('^(\d+\.\d+\.\d+)?$')] [string]$Version
)

# Не в param: при запуске через powershell -File $PSScriptRoot там ещё пуст.
if (-not $Output) { $Output = Join-Path $PSScriptRoot 'publish' }

$ErrorActionPreference = 'Stop'
[string[]]$ver = if ($Version) { @("-p:Version=$Version") } else { @() }
Push-Location $PSScriptRoot
try {
    dotnet publish src\SoftwareDeploy.Server -c Release -r win-x64 --self-contained true @ver -o "$Output\Server"
    if ($LASTEXITCODE) { throw 'Сборка сервера не удалась' }

    dotnet publish src\SoftwareDeploy.Agent -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true @ver -o "$Output\Agent"
    if ($LASTEXITCODE) { throw 'Сборка агента не удалась' }

    Copy-Item deploy\Install-Agent.ps1, deploy\New-AgentInstaller.ps1, deploy\Install-Server.ps1 $Output -Force
    Write-Host "Готово: $Output" -ForegroundColor Green
}
finally { Pop-Location }
