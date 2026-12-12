# Builds Bassment and installs it to %LOCALAPPDATA%\Programs\Bassment, restarting it if it is running.
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$dest = Join-Path $env:LOCALAPPDATA 'Programs\Bassment'

dotnet publish -c Release -o build --nologo
if ($LASTEXITCODE -ne 0) { throw 'build failed' }

if (Test-Path "$dest\Bassment.exe") {
    & "$dest\Bassment.exe" --quit   # a clean quit hands the default output back first
    Start-Sleep -Seconds 2
}
New-Item -ItemType Directory -Force $dest | Out-Null
Copy-Item build\* $dest -Recurse -Force
Start-Process "$dest\Bassment.exe"
"Installed to $dest"
