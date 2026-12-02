# Builds ReplayGuard.exe next to this folder using the .NET Framework compiler
# that ships with Windows. No SDK needed.
$ErrorActionPreference = 'Stop'
$src = $PSScriptRoot
$out = Join-Path (Split-Path $src) 'ReplayGuard.exe'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'

& (Join-Path $src 'make-icon.ps1') -Out (Join-Path $src 'app.ico')

& $csc /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 `
    /win32icon:"$(Join-Path $src 'app.ico')" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll `
    /out:"$out" "$(Join-Path $src 'ReplayGuard.cs')"
if ($LASTEXITCODE -ne 0) { throw "build failed" }
"built: $out"
