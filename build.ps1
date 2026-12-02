# Builds ShotFrame.exe with the .NET Framework 4 compiler that ships with Windows,
# checks it starts, and packs the release zip.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
#
# Output goes to .\dist: ShotFrame.exe, ShotFrame-<version>.zip and badge PNGs.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dist = Join-Path $root 'dist'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
if (-not (Test-Path $csc)) { throw 'The .NET Framework 4 compiler (csc.exe) was not found.' }

$source = Join-Path $root 'src\ShotFrame.cs'
$icon = Join-Path $root 'assets\shotframe.ico'
$version = [regex]::Match((Get-Content $source -Raw), 'AssemblyInformationalVersion\("([^"]+)"\)').Groups[1].Value
if (-not $version) { throw 'No AssemblyInformationalVersion in src\ShotFrame.cs' }

if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }
New-Item -ItemType Directory $dist | Out-Null
$exe = Join-Path $dist 'ShotFrame.exe'

& $csc /nologo /target:winexe /platform:anycpu /optimize+ /warnaserror+ `
  "/out:$exe" "/win32icon:$icon" `
  /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll `
  $source
if ($LASTEXITCODE -ne 0) { throw "csc failed ($LASTEXITCODE)" }

# Smoke test: the exe must start and draw every badge state without a window.
$render = Join-Path $dist 'badges'
$p = Start-Process $exe -ArgumentList '--render', "`"$render`"" -PassThru -Wait
if ($p.ExitCode -ne 0) { throw "render check failed ($($p.ExitCode))" }
$pngs = @(Get-ChildItem $render -Filter "badge-*.png")
if ($pngs.Count -ne 6) { throw "expected 6 badge images, got $($pngs.Count)" }

$stage = Join-Path $dist 'stage'
New-Item -ItemType Directory $stage | Out-Null
Copy-Item $exe, (Join-Path $root 'README.md'), (Join-Path $root 'LICENSE'), (Join-Path $root 'CHANGELOG.md') $stage
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath (Join-Path $dist "ShotFrame-$version.zip")
Remove-Item $stage -Recurse -Force

Write-Output "built ShotFrame $version"
Write-Output $version > (Join-Path $dist 'version.txt')
