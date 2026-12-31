# Puts SubBurner in your user folder and adds Desktop and Start menu shortcuts.
# To remove it: delete those two shortcuts and the "SubBurner" folder in your user folder.
$ErrorActionPreference = 'Stop'
$dir = Join-Path $env:USERPROFILE 'SubBurner'
[void](New-Item -ItemType Directory -Force $dir)
$exe = Join-Path $dir 'SubBurner.exe'
# Windows can't replace an open app, but it can rename it. The open copy keeps working and the next start is the new version.
$old = Join-Path $dir 'SubBurner.old'
if (Test-Path -LiteralPath $old) { try { Remove-Item -LiteralPath $old -Force } catch { $old = Join-Path $dir ('SubBurner ' + (Get-Date -Format 'HHmmss') + '.old') } }
if (Test-Path -LiteralPath $exe) { Move-Item -LiteralPath $exe -Destination $old }
try { Copy-Item -LiteralPath (Join-Path (Split-Path $PSScriptRoot) 'SubBurner.exe') -Destination $exe }
catch { if ((Test-Path -LiteralPath $old) -and -not (Test-Path -LiteralPath $exe)) { Move-Item -LiteralPath $old -Destination $exe }; throw }
if (Test-Path -LiteralPath $old) { try { Remove-Item -LiteralPath $old -Force } catch { } }   # still open: the next install clears it

$shell = New-Object -ComObject WScript.Shell
foreach ($place in 'Desktop', 'Programs') {
    $folder = [Environment]::GetFolderPath($place)
    $l = $shell.CreateShortcut((Join-Path $folder 'SubBurner.lnk'))
    $l.TargetPath = $exe; $l.WorkingDirectory = $dir; $l.Description = 'Burn subtitles into videos for the TV'; $l.Save()
    "Shortcut: $($l.FullName)"
}
"Installed: $exe"