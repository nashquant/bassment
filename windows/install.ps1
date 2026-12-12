# Builds Bassment, installs it to %LOCALAPPDATA%\Programs\Bassment and starts it (restarting it if it is running).
# Run it as windows\install from anywhere: install.cmd calls this whatever the script policy is.
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'The .NET SDK (6 or later) is needed to build Bassment: https://dotnet.microsoft.com/download'
}
$dest = Join-Path $env:LOCALAPPDATA 'Programs\Bassment'

# The result is one file, build\Bassment.exe, with the .NET runtime inside.
dotnet publish -c Release -o build --nologo
if ($LASTEXITCODE -ne 0) { throw 'build failed' }

if (Test-Path "$dest\Bassment.exe") {
    & "$dest\Bassment.exe" --quit   # a clean quit hands the default output back first
    Start-Sleep -Seconds 2
}
New-Item -ItemType Directory -Force $dest | Out-Null
Copy-Item build\Bassment.exe $dest -Force
# Earlier versions installed a folder of files; the single exe replaces them.
'Bassment.dll', 'Bassment.pdb', 'Bassment.deps.json', 'Bassment.runtimeconfig.json', 'NAudio.Core.dll', 'NAudio.Wasapi.dll' |
    ForEach-Object { Join-Path $dest $_ } | Where-Object { Test-Path $_ } | Remove-Item
Start-Process "$dest\Bassment.exe"
"Installed to $dest"
