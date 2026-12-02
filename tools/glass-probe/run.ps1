# build ipglass -> build probe -> copy dll -> run
# ASCII only: Windows PowerShell 5.1 reads BOM-less UTF-8 as ANSI.
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path))

Push-Location (Join-Path $root 'src\ipglass')
try { cargo build --release } finally { Pop-Location }

Push-Location (Join-Path $root 'tools\glass-probe')
try { dotnet build -c Release -v q --nologo } finally { Pop-Location }

$out = Join-Path $root 'tools\glass-probe\bin\Release\net10.0-windows\win-x64'
Copy-Item (Join-Path $root 'src\ipglass\target\release\ipglass.dll') $out -Force

& (Join-Path $out 'GlassProbe.exe') (Join-Path $root 'tools\glass-probe\probe-out')
