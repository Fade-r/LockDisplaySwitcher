$ErrorActionPreference = 'Stop'

$candidates = @(
    (Join-Path ([Runtime.InteropServices.RuntimeEnvironment]::GetRuntimeDirectory()) 'csc.exe'),
    (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'),
    (Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe')
)
$compiler = $candidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
if (-not $compiler) {
    throw 'Could not find the .NET Framework C# compiler (csc.exe).'
}

$source = Join-Path $PSScriptRoot 'Program.cs'
$icon = Join-Path $PSScriptRoot 'icon.ico'
$output = Join-Path $PSScriptRoot 'LockDisplaySwitcher.exe'
$arguments = @(
    '/nologo'
    '/target:winexe'
    '/reference:System.Windows.Forms.dll'
    '/reference:System.Drawing.dll'
    ('/win32icon:' + $icon)
    ('/resource:' + $icon + ',LockDisplaySwitcher.icon.ico')
    ('/out:' + $output)
    $source
)

& $compiler @arguments
if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed with exit code $LASTEXITCODE."
}

Write-Host ('Built ' + $output)
