# Draws the app icon (green rounded square, white replay arrow + play mark)
# and writes a multi-size .ico with PNG-compressed entries.
param([string]$Out = (Join-Path $PSScriptRoot 'app.ico'))

Add-Type -AssemblyName System.Drawing

function New-IconBitmap([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'

    # Rounded square background
    $r = [single]($s * 0.22); $m = [single]($s * 0.03); $w = [single]($s - 2 * $m)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc($m, $m, 2 * $r, 2 * $r, 180, 90)
    $path.AddArc($m + $w - 2 * $r, $m, 2 * $r, 2 * $r, 270, 90)
    $path.AddArc($m + $w - 2 * $r, $m + $w - 2 * $r, 2 * $r, 2 * $r, 0, 90)
    $path.AddArc($m, $m + $w - 2 * $r, 2 * $r, 2 * $r, 90, 90)
    $path.CloseFigure()
    $rect = New-Object System.Drawing.RectangleF $m, $m, $w, $w
    $c1 = [System.Drawing.Color]::FromArgb(255, 52, 168, 83)
    $c2 = [System.Drawing.Color]::FromArgb(255, 22, 110, 60)
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, $c1, $c2, 90
    $g.FillPath($brush, $path)

    # Circular arrow, counter-clockwise from -30 deg to 60 deg (gap on the right)
    $cx = $s / 2.0; $cy = $s / 2.0; $rad = $s * 0.27
    $pw = [Math]::Max(1.5, $s * 0.085)
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), ([single]$pw)
    $pen.StartCap = 'Round'; $pen.EndCap = 'Flat'
    $g.DrawArc($pen, [single]($cx - $rad), [single]($cy - $rad), [single](2 * $rad), [single](2 * $rad), -30, -270)

    # Arrow head at the end of the arc (angle 60 deg), pointing along travel
    $t = 60 * [Math]::PI / 180
    $px = $cx + $rad * [Math]::Cos($t); $py = $cy + $rad * [Math]::Sin($t)
    $dx = [Math]::Sin($t); $dy = -[Math]::Cos($t)       # travel direction
    $nx = [Math]::Cos($t); $ny = [Math]::Sin($t)        # radial direction
    $h = $s * 0.21; $hw = $s * 0.105
    $px -= $dx * $s * 0.03; $py -= $dy * $s * 0.03   # tuck the base onto the arc end
    $pts = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF ([single]($px + $dx * $h)), ([single]($py + $dy * $h))),
        (New-Object System.Drawing.PointF ([single]($px + $nx * $hw)), ([single]($py + $ny * $hw))),
        (New-Object System.Drawing.PointF ([single]($px - $nx * $hw)), ([single]($py - $ny * $hw)))
    )
    $g.FillPolygon([System.Drawing.Brushes]::White, $pts)

    # Play triangle in the middle
    $ts = $s * 0.19
    $tri = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF ([single]($cx - $ts * 0.38)), ([single]($cy - $ts * 0.5))),
        (New-Object System.Drawing.PointF ([single]($cx + $ts * 0.55)), ([single]$cy)),
        (New-Object System.Drawing.PointF ([single]($cx - $ts * 0.38)), ([single]($cy + $ts * 0.5)))
    )
    $g.FillPolygon([System.Drawing.Brushes]::White, $tri)

    $g.Dispose()
    return $bmp
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$images = foreach ($s in $sizes) {
    $bmp = New-IconBitmap $s
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    , $ms.ToArray()
}

$fs = [System.IO.File]::Create($Out)
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $len = $images[$i].Length
    $dim = if ($s -ge 256) { 0 } else { $s }
    $bw.Write([byte]$dim); $bw.Write([byte]$dim); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([UInt16]1); $bw.Write([UInt16]32); $bw.Write([UInt32]$len); $bw.Write([UInt32]$offset)
    $offset += $len
}
foreach ($img in $images) { $bw.Write($img) }
$bw.Close()

# Preview PNG for checking
$prev = New-IconBitmap 256
$prev.Save((Join-Path (Split-Path $Out) 'icon-preview.png'), [System.Drawing.Imaging.ImageFormat]::Png)
$prev.Dispose()
"icon written: $Out"
