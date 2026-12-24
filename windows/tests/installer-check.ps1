param([string]$Releases, [string]$Shots)
$ErrorActionPreference = 'Stop'
$folder = Join-Path $env:LOCALAPPDATA 'AInautenVoice'
$exe = Join-Path $folder 'current\AInautenVoice.exe'
$setup = (Get-ChildItem $Releases -Filter '*Setup.exe').FullName

$install = Start-Process $setup -ArgumentList '--silent' -Wait -PassThru
if ($install.ExitCode -ne 0) { throw "The installer ended with code $($install.ExitCode)." }
if (-not (Test-Path $exe)) { throw 'The app was not installed.' }
Get-Process AInautenVoice -ErrorAction SilentlyContinue | Stop-Process -Force

$env:AINAUTEN_VOICE_DATA = Join-Path $env:RUNNER_TEMP 'fresh'
$app = Start-Process $exe -PassThru
foreach ($i in 1..60) { Start-Sleep -Milliseconds 500; $app.Refresh(); if ($app.HasExited) { throw "The app ended with code $($app.ExitCode)." }; if ($app.MainWindowTitle) { break } }
if ($app.MainWindowTitle -ne 'AInauten Voice') { throw "Unexpected window: '$($app.MainWindowTitle)'" }
Start-Sleep 3
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
$bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
$image = New-Object System.Drawing.Bitmap $bounds.Width, $bounds.Height
[System.Drawing.Graphics]::FromImage($image).CopyFromScreen(0, 0, 0, 0, $image.Size)
New-Item $Shots -ItemType Directory -Force | Out-Null
$image.Save((Join-Path (Resolve-Path $Shots) 'installed.jpg'), [System.Drawing.Imaging.ImageFormat]::Jpeg)

# A second start must bring up the first instance and end by itself.
$second = Start-Process $exe -PassThru
if (-not $second.WaitForExit(15000)) { throw 'A second instance kept running.' }
if ($second.ExitCode -ne 0) { throw "The second start ended with code $($second.ExitCode)." }
Stop-Process $app -Force

$remove = Start-Process (Join-Path $folder 'Update.exe') -ArgumentList 'uninstall', '--silent' -Wait -PassThru
if ($remove.ExitCode -ne 0) { throw "Removing the app ended with code $($remove.ExitCode)." }
Start-Sleep 3
if (Test-Path $exe) { throw 'The app was not removed.' }
Write-Output 'Installer check passed.'
