$ErrorActionPreference = 'Stop'

$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) {
    throw "Windows built-in C# compiler not found: $csc"
}

$src = Join-Path $PSScriptRoot 'RailTraySync.cs'
$distDir = Join-Path $PSScriptRoot 'dist'
$out = Join-Path $distDir 'RailTraySync.exe'

New-Item -ItemType Directory -Path $distDir -Force | Out-Null

& $csc /nologo /target:winexe /optimize+ /platform:anycpu `
    /reference:System.dll `
    /reference:System.Windows.Forms.dll `
    /out:$out $src

if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

$hash = (Get-FileHash $out -Algorithm SHA256).Hash
Write-Host "Built: $out"
Write-Host "SHA256: $hash"
