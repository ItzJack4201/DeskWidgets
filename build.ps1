# Builds DeskWidgets.exe with the C# compiler that ships with Windows (.NET Framework 4.8).
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (-not (Test-Path "$fw\csc.exe")) { $fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319' }

# ---- app icon: four colored rounded tiles, PNG entries in an .ico container
Add-Type -AssemblyName System.Drawing
function New-LogoPng([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([System.Drawing.Color]::Transparent)
    $pad = $s * 0.04; $gap = $s * 0.1; $tile = ($s - 2 * $pad - $gap) / 2; $r = $tile * 0.3; $d = $r * 2
    $colors = @(@(10, 132, 255), @(255, 159, 10), @(48, 209, 88), @(191, 90, 242))
    for ($i = 0; $i -lt 4; $i++) {
        $x = $pad + ($i % 2) * ($tile + $gap); $y = $pad + [math]::Floor($i / 2) * ($tile + $gap)
        $p = New-Object System.Drawing.Drawing2D.GraphicsPath
        $p.AddArc($x, $y, $d, $d, 180, 90); $p.AddArc($x + $tile - $d, $y, $d, $d, 270, 90)
        $p.AddArc($x + $tile - $d, $y + $tile - $d, $d, $d, 0, 90); $p.AddArc($x, $y + $tile - $d, $d, $d, 90, 90)
        $p.CloseFigure()
        $c = $colors[$i]
        $b = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb($c[0], $c[1], $c[2]))
        $g.FillPath($b, $p); $b.Dispose(); $p.Dispose()
    }
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    return , $ms.ToArray()
}
$sizes = 16, 24, 32, 48, 64, 256
$pngs = @(); foreach ($s in $sizes) { $pngs += , (New-LogoPng $s) }
$ico = New-Object System.IO.MemoryStream
$bw = New-Object System.IO.BinaryWriter $ico
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $dim = if ($s -ge 256) { 0 } else { $s }
    $bw.Write([byte]$dim); $bw.Write([byte]$dim); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32); $bw.Write([uint32]$pngs[$i].Length); $bw.Write([uint32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $bw.Write($p) }
$bw.Flush()
[System.IO.File]::WriteAllBytes((Join-Path $here 'app.ico'), $ico.ToArray())

# ---- compile
$refs = @(
    "$fw\WPF\PresentationFramework.dll", "$fw\WPF\PresentationCore.dll", "$fw\WPF\WindowsBase.dll",
    "$fw\System.Xaml.dll", "$fw\System.Web.Extensions.dll", "$fw\System.Windows.Forms.dll", "$fw\System.Drawing.dll",
    # Windows media controls (Now Playing / Spotify)
    "$fw\System.Runtime.dll", "$env:WINDIR\System32\WinMetadata\Windows.Foundation.winmd",
    "$env:WINDIR\System32\WinMetadata\Windows.Media.winmd", "$env:WINDIR\System32\WinMetadata\Windows.Storage.winmd"
) | ForEach-Object { "/r:$_" }
& "$fw\csc.exe" /nologo /target:winexe /optimize+ /platform:anycpu "/out:$here\DeskWidgets.exe" "/win32icon:$here\app.ico" @refs "$here\DeskWidgets.cs"
if ($LASTEXITCODE -ne 0) { throw "Build failed" }
Write-Host "Built $here\DeskWidgets.exe"
