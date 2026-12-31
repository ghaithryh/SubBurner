# Builds "SubBurner.exe" with the compiler that comes with Windows.
param([string]$Out = (Join-Path (Split-Path $PSScriptRoot) 'SubBurner.exe'), [string]$TestSource)
$ErrorActionPreference = 'Stop'
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
# The layout is only read when the app starts, so check it here: a mistake must stop the build.
Add-Type -AssemblyName PresentationFramework
$s = [IO.File]::OpenRead("$PSScriptRoot\Window.xaml")
try { [void][Windows.Markup.XamlReader]::Load($s) } finally { $s.Close() }
$tmp = Join-Path $env:TEMP "tvbuild-$([guid]::NewGuid().ToString('N'))"
[void](New-Item -ItemType Directory $tmp)
try {
    # Icon: a TV with two subtitle lines, drawn at each size.
    Add-Type -AssemblyName System.Drawing
    $pngs = foreach ($s in 256, 64, 48, 32, 16) {
        $bmp = New-Object Drawing.Bitmap $s, $s
        $g = [Drawing.Graphics]::FromImage($bmp); $g.SmoothingMode = 'AntiAlias'; $g.ScaleTransform($s / 64, $s / 64)
        $sun = New-Object Drawing.Drawing2D.LinearGradientBrush ((New-Object Drawing.PointF 0, 0), (New-Object Drawing.PointF 64, 64), [Drawing.Color]::FromArgb(255, 106, 92), [Drawing.Color]::FromArgb(255, 184, 84))
        $night = New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(24, 24, 48))
        $p = New-Object Drawing.Drawing2D.GraphicsPath
        $p.AddArc(2, 7, 12, 12, 180, 90); $p.AddArc(50, 7, 12, 12, 270, 90); $p.AddArc(50, 38, 12, 12, 0, 90); $p.AddArc(2, 38, 12, 12, 90, 90); $p.CloseFigure()
        $g.FillPath($sun, $p); $g.FillRectangle($sun, 18, 54, 28, 5)
        $g.FillRectangle($night, 13, 29, 38, 5); $g.FillRectangle($night, 20, 38, 24, 5)
        $m = New-Object IO.MemoryStream; $bmp.Save($m, [Drawing.Imaging.ImageFormat]::Png); $g.Dispose(); $bmp.Dispose()
        [pscustomobject]@{ Size = $s; Data = $m.ToArray() }
    }
    $f = New-Object IO.MemoryStream; $w = New-Object IO.BinaryWriter $f
    $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$pngs.Count); $at = 6 + 16 * $pngs.Count
    foreach ($p in $pngs) { $w.Write([byte]($p.Size % 256)); $w.Write([byte]($p.Size % 256)); $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$p.Data.Length); $w.Write([uint32]$at); $at += $p.Data.Length }
    foreach ($p in $pngs) { $w.Write([byte[]]$p.Data) }
    [IO.File]::WriteAllBytes("$tmp\app.ico", $f.ToArray())

    [IO.File]::WriteAllText("$tmp\app.manifest", @'
<?xml version="1.0" encoding="utf-8"?>
<assembly manifestVersion="1.0" xmlns="urn:schemas-microsoft-com:asm.v1">
  <trustInfo xmlns="urn:schemas-microsoft-com:asm.v3"><security><requestedPrivileges><requestedExecutionLevel level="asInvoker" uiAccess="false"/></requestedPrivileges></security></trustInfo>
  <compatibility xmlns="urn:schemas-microsoft-com:compatibility.v1"><application><supportedOS Id="{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}"/></application></compatibility>
  <application xmlns="urn:schemas-microsoft-com:asm.v3"><windowsSettings>
    <dpiAware xmlns="http://schemas.microsoft.com/SMI/2005/WindowsSettings">true/pm</dpiAware>
    <longPathAware xmlns="http://schemas.microsoft.com/SMI/2016/WindowsSettings">true</longPathAware>
  </windowsSettings></application>
</assembly>
'@)
    $a = @('/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/warn:4', "/out:$Out", "/win32icon:$tmp\app.ico", "/win32manifest:$tmp\app.manifest",
        "/resource:$PSScriptRoot\Window.xaml,Window.xaml", "/resource:$tmp\app.ico,app.ico", "/lib:$fw,$fw\WPF",
        '/r:System.dll,System.Core.dll,System.Xaml.dll,WindowsBase.dll,PresentationCore.dll,PresentationFramework.dll,System.Web.Extensions.dll,System.Windows.Forms.dll,System.Drawing.dll')
    if ($TestSource) { $a += '/define:TEST', $TestSource }
    & "$fw\csc.exe" @a "$PSScriptRoot\Engine.cs" "$PSScriptRoot\App.cs"
    if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
    "Built $Out ($([int]((Get-Item -LiteralPath $Out).Length / 1KB)) KB)"
} finally { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
