# CI on Windows: opens LumeRGB.exe for real (no RGB hardware on the runner) and checks that it starts,
# stays running and writes no error. Usage: ci-smoke.ps1 <path to LumeRGB.exe>
param([Parameter(Mandatory = $true)][string]$Exe)
$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path -LiteralPath $Exe).Path
$log = Join-Path $env:LOCALAPPDATA 'LumeRGBStandalone\erro.log'
if (Test-Path -LiteralPath $log) { Remove-Item -LiteralPath $log -Force }
Get-ChildItem -LiteralPath (Split-Path -Parent $Exe) -Recurse -File | Unblock-File -ErrorAction SilentlyContinue
# A build without version.json is "unknown" to the updater, which would replace it with main within seconds.
# Mark it as a local build (like a COMPILAR.bat build) so the test sees this exact exe.
$version = Join-Path (Split-Path -Parent $Exe) 'version.json'
if (-not (Test-Path -LiteralPath $version)) { Set-Content -LiteralPath $version -Value '{"commit":"ci","localBuild":true}' -Encoding ASCII; Write-Output 'version.json ausente: marcado como build local.' }
else { Write-Output ("version.json: " + (Get-Content -LiteralPath $version -Raw)) }
Write-Output "Abrindo: $Exe"
$process = Start-Process -FilePath $Exe -ArgumentList '--background' -WorkingDirectory (Split-Path -Parent $Exe) -PassThru
Start-Sleep -Seconds 25
$process.Refresh()
$problems = @()
if ($process.HasExited)
{
    $others = Get-Process -Name LumeRGB -ErrorAction SilentlyContinue | ForEach-Object { "PID $($_.Id) $($_.Path)" }
    $problems += "O Lume fechou sozinho (código $($process.ExitCode)). Outros LumeRGB rodando: $($others -join '; ')"
}
else
{
    # An error dialog ("O Lume RGB encontrou um erro") keeps the process alive: look at its windows too.
    $titles = Get-Process -Id $process.Id | ForEach-Object { $_.MainWindowTitle } | Where-Object { $_ }
    Write-Output "Janelas: $($titles -join ', ')"
}
if (Test-Path -LiteralPath $log)
{
    $text = Get-Content -LiteralPath $log -Raw
    Write-Output '--- erro.log ---'; Write-Output $text; Write-Output '----------------'
    if ($text -match 'Exception|encontrou um erro') { $problems += 'O registro de erros tem uma exceção.' }
}
if ($process.HasExited -and $process.ExitCode -ne 0)
{
    # The CLR writes the unhandled exception and its stack to the Application event log (.NET Runtime, 1026).
    Write-Output '--- Visualizador de Eventos (Aplicativo) ---'
    Get-WinEvent -LogName Application -MaxEvents 30 -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -in '.NET Runtime', 'Application Error' -and $_.TimeCreated -gt (Get-Date).AddMinutes(-5) } |
        ForEach-Object { Write-Output ("[" + $_.ProviderName + " " + $_.Id + "]"); Write-Output $_.Message; Write-Output '' }
    Write-Output '--------------------------------------------'
}
if (-not $process.HasExited) { Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue }
Get-Process -Name LumeRGB -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
if ($problems.Count -gt 0) { throw ($problems -join ' ') }
Write-Output 'O Lume abriu e ficou rodando 25 s sem erros.'
