# CI on Windows: opens LumeRGB.exe for real (no RGB hardware on the runner) and checks that it starts,
# stays running and writes no error. Usage: ci-smoke.ps1 <path to LumeRGB.exe>
param([Parameter(Mandatory = $true)][string]$Exe)
$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path -LiteralPath $Exe).Path
$log = Join-Path $env:LOCALAPPDATA 'LumeRGBStandalone\erro.log'
if (Test-Path -LiteralPath $log) { Remove-Item -LiteralPath $log -Force }
Get-ChildItem -LiteralPath (Split-Path -Parent $Exe) -Recurse -File | Unblock-File -ErrorAction SilentlyContinue
Write-Output "Abrindo: $Exe"
$process = Start-Process -FilePath $Exe -ArgumentList '--background' -WorkingDirectory (Split-Path -Parent $Exe) -PassThru
Start-Sleep -Seconds 25
$process.Refresh()
$problems = @()
if ($process.HasExited) { $problems += "O Lume fechou sozinho (código $($process.ExitCode))." }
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
if (-not $process.HasExited) { Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue }
Get-Process -Name LumeRGB -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
if ($problems.Count -gt 0) { throw ($problems -join ' ') }
Write-Output 'O Lume abriu e ficou rodando 25 s sem erros.'
