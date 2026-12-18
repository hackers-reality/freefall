# Build the native desktop front end using the .NET Framework included with Windows.
[CmdletBinding()]
param([switch]$Install, [switch]$SmokeTest, [switch]$DesktopShortcut)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
$out = Join-Path $root 'dist\Freefall Desktop'
$name = 'Freefall Desktop.exe'
$exe = Join-Path $out $name
$runtime = Join-Path $env:ProgramFiles 'Freefall\brain\python\python.exe'
$net = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (!(Test-Path $runtime)) { throw 'Install the Freefall x64 MSI first.' }
New-Item -ItemType Directory -Path $out -Force | Out-Null
$icon = Join-Path $out 'Freefall.ico'
& $runtime -I -B -c "import sys; from PIL import Image; Image.open(sys.argv[1]).save(sys.argv[2], format='ICO')" (Join-Path $root 'app\Resources\AppIcon.icns') $icon
if ($LASTEXITCODE) { throw 'Could not convert the repository icon.' }
$refs = @('System.dll', 'System.Core.dll', 'System.Drawing.dll', 'System.Windows.Forms.dll', 'System.Web.Extensions.dll', 'System.Xaml.dll', 'WPF\PresentationCore.dll', 'WPF\PresentationFramework.dll', 'WPF\WindowsBase.dll', 'WPF\System.Speech.dll')
$flags = @('/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/warnaserror+', '/codepage:65001', "/out:$exe", "/win32icon:$icon", "/resource:$PSScriptRoot\Main.xaml,Main.xaml")
foreach ($r in $refs) { $flags += "/reference:$net\$r" }
$sources = @(Get-ChildItem $PSScriptRoot -Filter '*.cs' -File | ForEach-Object { $_.FullName })
& "$net\csc.exe" @flags @sources
if ($LASTEXITCODE) { throw 'Desktop compilation failed.' }
Copy-Item (Join-Path $PSScriptRoot 'bridge.py') $out -Force
Copy-Item (Join-Path $root 'LICENSE') (Join-Path $out 'LICENSE.txt') -Force
Write-Host "Built $exe"
if ($SmokeTest) {
    $test = Start-Process -FilePath $exe -ArgumentList '--smoke-test' -PassThru
    if (!$test.WaitForExit(45000)) { $test.Kill(); throw 'Desktop smoke test timed out.' }
    $report = Join-Path $out 'smoke.txt'
    if (Test-Path $report) { Get-Content $report }
    if ($test.ExitCode -ne 0) { throw 'Desktop smoke test failed.' }
}
if ($Install) {
    $dest = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs\Freefall Desktop'
    $target = Join-Path $dest $name
    $folders = @([Environment]::GetFolderPath('Programs'))
    if ($DesktopShortcut) { $folders += [Environment]::GetFolderPath('DesktopDirectory') }
    $shell = New-Object -ComObject WScript.Shell
    $shortcuts = foreach ($folder in $folders) {
        $link = Join-Path $folder 'Freefall Desktop.lnk'
        $shortcut = $shell.CreateShortcut($link)
        if ((Test-Path -LiteralPath $link) -and $shortcut.TargetPath -ne $target) { throw "An unrelated shortcut exists at $link" }
        $shortcut
    }
    New-Item -ItemType Directory -Path $dest -Force | Out-Null
    foreach ($file in @($name, 'bridge.py', 'LICENSE.txt')) { Copy-Item (Join-Path $out $file) $dest -Force }
    foreach ($shortcut in $shortcuts) {
        $shortcut.TargetPath = $target
        $shortcut.WorkingDirectory = $dest
        $shortcut.IconLocation = "$target,0"
        $shortcut.Description = 'Ask Freefall with text or voice'
        $shortcut.Save()
        Write-Host "Created $($shortcut.FullName)"
    }
    Write-Host "Installed $target"
}
