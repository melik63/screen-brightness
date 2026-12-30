# Builds dist\screen-brightness-setup-<Version>.exe
# Needs .NET Framework 4.x (part of Windows 10/11) and Inno Setup 6.
param(
    [ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version = '0.0.1',
    [string]$Iscc
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$build = Join-Path $root 'build'
$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force $build, $dist | Out-Null

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "C# compiler not found: $csc" }

if (-not $Iscc) {
    $command = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    $candidates = @(
        $(if ($command) { $command.Source })
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
    )
    $Iscc = $candidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
}
if (-not $Iscc) { throw 'ISCC.exe not found. Install Inno Setup 6: winget install JRSoftware.InnoSetup' }

$info = Join-Path $build 'AssemblyInfo.cs'
@"
using System.Reflection;
[assembly: AssemblyTitle("Screen Brightness")]
[assembly: AssemblyProduct("Screen Brightness")]
[assembly: AssemblyVersion("$Version.0")]
[assembly: AssemblyFileVersion("$Version.0")]
"@ | Out-File $info -Encoding utf8

& $csc /nologo /target:winexe /optimize+ /codepage:65001 "/win32icon:$root\src\screen-brightness.ico" "/out:$build\screen-brightness.exe" "$root\src\screen-brightness.cs" $info
if ($LASTEXITCODE -ne 0) { throw "csc failed: $LASTEXITCODE" }

& $Iscc /Qp "/DAppVersion=$Version" "$root\installer\screen-brightness.iss"
if ($LASTEXITCODE -ne 0) { throw "ISCC failed: $LASTEXITCODE" }

Get-FileHash (Join-Path $dist "screen-brightness-setup-$Version.exe") -Algorithm SHA256 | Format-List Path, Hash
