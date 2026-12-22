# Draws DesktopIconHider.ico: desktop tiles that light up around the pointer.
[CmdletBinding()]
param(
    [string]$OutputPath,
    [string]$PreviewPath
)

$ErrorActionPreference = 'Stop'
if (!$OutputPath) { $OutputPath = Join-Path $PSScriptRoot 'DesktopIconHider.ico' }
Add-Type -AssemblyName System.Drawing

function New-RoundedPath([single]$x, [single]$y, [single]$width, [single]$height, [single]$radius) {
    $path = New-Object Drawing.Drawing2D.GraphicsPath
    $d = [Math]::Max(0.5, 2 * $radius)
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc($x + $width - $d, $y, $d, $d, 270, 90)
    $path.AddArc($x + $width - $d, $y + $height - $d, $d, $d, 0, 90)
    $path.AddArc($x, $y + $height - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function New-IconImage([int]$size) {
    $image = New-Object Drawing.Bitmap $size, $size, ([Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [Drawing.Graphics]::FromImage($image)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'

    $edge = if ($size -le 24) { 0 } else { $size * 0.03 }
    $side = $size - 2 * $edge
    $back = New-RoundedPath $edge $edge $side $side ($size * 0.2)
    $fill = New-Object Drawing.Drawing2D.LinearGradientBrush (New-Object Drawing.PointF 0, 0), (New-Object Drawing.PointF $size, $size),
        ([Drawing.Color]::FromArgb(255, 30, 36, 58)), ([Drawing.Color]::FromArgb(255, 8, 9, 16))
    $g.FillPath($fill, $back)

    # Small sizes keep four bold tiles. Larger ones show the whole falloff.
    $count = if ($size -le 24) { 2 } else { 3 }
    $margin = $size * $(if ($count -eq 2) { 0.16 } else { 0.17 })
    $gap = $size * $(if ($count -eq 2) { 0.10 } else { 0.07 })
    $tile = ($size - 2 * $margin - ($count - 1) * $gap) / $count
    if ($size -le 24) { $tile = [Math]::Round($tile); $gap = [Math]::Round($gap); $margin = ($size - $count * $tile - ($count - 1) * $gap) / 2 }
    $lit = if ($count -eq 2) { 255, 150, 150, 55 } else { 255, 215, 105, 215, 150, 60, 105, 60, 26 }
    for ($row = 0; $row -lt $count; $row++) {
        for ($column = 0; $column -lt $count; $column++) {
            $alpha = $lit[$row * $count + $column]
            $x = $margin + $column * ($tile + $gap)
            $y = $margin + $row * ($tile + $gap)
            $shape = New-RoundedPath $x $y $tile $tile ($tile * 0.24)
            $brush = New-Object Drawing.Drawing2D.LinearGradientBrush (New-Object Drawing.PointF $x, ($y - 1)), (New-Object Drawing.PointF ($x + $tile), ($y + $tile + 1)),
                ([Drawing.Color]::FromArgb($alpha, 120, 226, 255)), ([Drawing.Color]::FromArgb($alpha, 66, 132, 255))
            $g.FillPath($brush, $shape)
            $brush.Dispose(); $shape.Dispose()
        }
    }

    if ($count -eq 3) {
        # Pointer resting on the brightest tile.
        $scale = $size * 0.40 / 19
        $origin = $margin + $tile * 0.52
        $outline = @((0, 0), (0, 16), (3.7, 12.6), (6.2, 18.4), (8.8, 17.3), (6.3, 11.6), (11.4, 11.3)) |
            ForEach-Object { New-Object Drawing.PointF ($origin + $_[0] * $scale), ($origin + $_[1] * $scale) }
        $pen = New-Object Drawing.Pen ([Drawing.Color]::FromArgb(255, 10, 12, 22)), ([Math]::Max(1.6, $size * 0.035))
        $pen.LineJoin = 'Round'
        $g.DrawPolygon($pen, [Drawing.PointF[]]$outline)
        $g.FillPolygon([Drawing.Brushes]::White, [Drawing.PointF[]]$outline)
        $pen.Dispose()
    }
    $fill.Dispose(); $back.Dispose(); $g.Dispose()
    return $image
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$frames = foreach ($size in $sizes) {
    $image = New-IconImage $size
    $stream = New-Object IO.MemoryStream
    $image.Save($stream, [Drawing.Imaging.ImageFormat]::Png)
    [pscustomobject]@{ Size = $size; Image = $image; Bytes = $stream.ToArray() }
}

$file = New-Object IO.MemoryStream
$writer = New-Object IO.BinaryWriter $file
$writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$frames.Count)
$offset = 6 + 16 * $frames.Count
foreach ($frame in $frames) {
    $byte = [byte]($frame.Size % 256) # 256 is stored as zero.
    $writer.Write($byte); $writer.Write($byte); $writer.Write([uint16]0)
    $writer.Write([uint16]1); $writer.Write([uint16]32)
    $writer.Write([uint32]$frame.Bytes.Length); $writer.Write([uint32]$offset)
    $offset += $frame.Bytes.Length
}
foreach ($frame in $frames) { $writer.Write($frame.Bytes) }
[IO.File]::WriteAllBytes($OutputPath, $file.ToArray())

if ($PreviewPath) {
    $sheet = New-Object Drawing.Bitmap 760, 300
    $g = [Drawing.Graphics]::FromImage($sheet)
    $g.Clear([Drawing.Color]::FromArgb(255, 45, 45, 48))
    $g.FillRectangle([Drawing.Brushes]::WhiteSmoke, 0, 270, 760, 30)
    $x = 10
    foreach ($frame in ($frames | Sort-Object Size -Descending)) { $g.DrawImageUnscaled($frame.Image, $x, 10); $x += $frame.Size + 14 }
    # Nearest-neighbour enlargement of the tray size.
    $g.InterpolationMode = 'NearestNeighbor'; $g.PixelOffsetMode = 'Half'
    $g.DrawImage($frames[0].Image, 420, 150, 112, 112)
    $g.DrawImage($frames[3].Image, 550, 150, 112, 112)
    $sheet.Save($PreviewPath, [Drawing.Imaging.ImageFormat]::Png)
}
Get-Item -LiteralPath $OutputPath
