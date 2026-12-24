# Draws the Encore icon: an amber replay arrow around a play triangle. discord.png is the large one for Discord profiles.
Add-Type -AssemblyName System.Drawing
$dir = Split-Path $MyInvocation.MyCommand.Path
$pngs = foreach ($n in 16, 24, 32, 48, 64, 128, 256, 1024) {
  $b = New-Object Drawing.Bitmap $n, $n; $g = [Drawing.Graphics]::FromImage($b); $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'
  $k = $n / 64.0; $r = 14 * $k
  $p = New-Object Drawing.Drawing2D.GraphicsPath; $d = 2 * $r; $e = $n - $d
  $p.AddArc(0, 0, $d, $d, 180, 90); $p.AddArc($e, 0, $d, $d, 270, 90); $p.AddArc($e, $e, $d, $d, 0, 90); $p.AddArc(0, $e, $d, $d, 90, 90); $p.CloseFigure()
  $g.FillPath((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(255, 176, 32))), $p)
  $ink = [Drawing.Color]::FromArgb(20, 17, 10); $pen = New-Object Drawing.Pen $ink, (6 * $k); $pen.StartCap = 'Round'
  $g.DrawArc($pen, 13 * $k, 13 * $k, 38 * $k, 38 * $k, 0, 285)
  $br = New-Object Drawing.SolidBrush $ink
  $g.FillPolygon($br, [Drawing.PointF[]]@((New-Object Drawing.PointF (35 * $k), (4 * $k)), (New-Object Drawing.PointF (35 * $k), (24 * $k)), (New-Object Drawing.PointF (49 * $k), (14 * $k))))
  $g.FillPolygon($br, [Drawing.PointF[]]@((New-Object Drawing.PointF (27 * $k), (24 * $k)), (New-Object Drawing.PointF (27 * $k), (41 * $k)), (New-Object Drawing.PointF (41 * $k), (32.5 * $k))))
  $g.Dispose(); if ($n -eq 1024) { $b.Save("$dir\discord.png", 'Png'); continue }
  $ms = New-Object IO.MemoryStream; $b.Save($ms, 'Png'); if ($n -eq 256) { $b.Save("$dir\encore.png", 'Png') }; , @($n, $ms.ToArray())
}
$fs = [IO.File]::Create("$dir\encore.ico"); $w = New-Object IO.BinaryWriter $fs
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$pngs.Count); $off = 6 + 16 * $pngs.Count
foreach ($x in $pngs) { $w.Write([byte]($x[0] % 256)); $w.Write([byte]($x[0] % 256)); $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$x[1].Length); $w.Write([uint32]$off); $off += $x[1].Length }
foreach ($x in $pngs) { $w.Write([byte[]]$x[1]) }; $w.Close()
