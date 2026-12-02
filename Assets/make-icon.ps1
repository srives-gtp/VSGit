# Generates Assets\vsg.ico (multi-size) and Assets\vsg-32.png from a vector design:
# three pages - left (blue) and right (green) tilted behind, the middle (purple) page in front being merged in,
# carrying a white git-merge symbol. Run:  pwsh -File Assets\make-icon.ps1
Add-Type -AssemblyName System.Drawing
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path

function New-PagePath([float]$x, [float]$y, [float]$w, [float]$h, [float]$fold) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    [System.Drawing.PointF[]]$pts = @(
        (New-Object System.Drawing.PointF($x, $y)),
        (New-Object System.Drawing.PointF(($x + $w - $fold), $y)),
        (New-Object System.Drawing.PointF(($x + $w), ($y + $fold))),
        (New-Object System.Drawing.PointF(($x + $w), ($y + $h))),
        (New-Object System.Drawing.PointF($x, ($y + $h))))
    $p.AddPolygon($pts)
    return $p
}

function Draw-Page($g, [float]$x, [float]$y, [float]$angle, [System.Drawing.Color]$fill, [bool]$lines, [bool]$small) {
    $w = 118; $h = 150; $fold = 32
    $state = $g.Save()
    $g.TranslateTransform($x + $w / 2, $y + $h / 2)
    $g.RotateTransform($angle)
    $g.TranslateTransform(-($x + $w / 2), -($y + $h / 2))
    $page = New-PagePath $x $y $w $h $fold
    $outline = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 24, 24, 24), ($(if ($small) { 14 } else { 8 })))
    $outline.LineJoin = 'Round'
    $g.DrawPath($outline, $page)
    $g.FillPath((New-Object System.Drawing.SolidBrush($fill)), $page)
    [System.Drawing.PointF[]]$foldPts = @(
        (New-Object System.Drawing.PointF(($x + $w - $fold), $y)),
        (New-Object System.Drawing.PointF(($x + $w - $fold), ($y + $fold))),
        (New-Object System.Drawing.PointF(($x + $w), ($y + $fold))))
    $g.FillPolygon((New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(110, 255, 255, 255))), $foldPts)
    if ($lines -and -not $small) {
        $lp = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(150, 255, 255, 255), 9)
        $lp.StartCap = 'Round'; $lp.EndCap = 'Round'
        foreach ($i in 0..3) {
            $ly = $y + 62 + $i * 22
            $g.DrawLine($lp, ($x + 20), $ly, ($x + $w - 22 - ($i % 2) * 22), $ly)
        }
    }
    $g.Restore($state)
}

function Draw-Icon([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)
    $g.ScaleTransform($size / 256.0, $size / 256.0)
    $small = $size -le 24

    Draw-Page $g 14 74 (-12) ([System.Drawing.Color]::FromArgb(255, 77, 141, 230)) $true $small    # left, blue
    Draw-Page $g 124 74 12 ([System.Drawing.Color]::FromArgb(255, 72, 178, 112)) $true $small      # right, green
    Draw-Page $g 69 36 0 ([System.Drawing.Color]::FromArgb(255, 145, 132, 238)) $false $small      # middle, purple, in front

    # git-merge symbol on the middle page
    $pen = New-Object System.Drawing.Pen([System.Drawing.Color]::White, ($(if ($small) { 16 } else { 11 })))
    $pen.StartCap = 'Round'; $pen.EndCap = 'Round'
    $r = $(if ($small) { 13 } else { 11 })
    $g.DrawLine($pen, 106, 92, 106, 160)
    $curve = New-Object System.Drawing.Drawing2D.GraphicsPath
    $curve.AddBezier(150, 112, 150, 138, 106, 128, 106, 152)
    $g.DrawPath($pen, $curve)
    $white = [System.Drawing.Brushes]::White
    $g.FillEllipse($white, 106 - $r, 82 - $r, 2 * $r, 2 * $r)
    $g.FillEllipse($white, 106 - $r, 168 - $r, 2 * $r, 2 * $r)
    $g.FillEllipse($white, 150 - $r, 104 - $r, 2 * $r, 2 * $r)

    $g.Dispose()
    return $bmp
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$pngs = @()
foreach ($s in $sizes) {
    $bmp = Draw-Icon $s
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngs += , $ms.ToArray()
    if ($s -eq 32) { $bmp.Save((Join-Path $dir 'vsg-32.png'), [System.Drawing.Imaging.ImageFormat]::Png) }
    if ($s -eq 256) { $bmp.Save((Join-Path $dir 'vsg-256.png'), [System.Drawing.Imaging.ImageFormat]::Png) }
    $bmp.Dispose()
}

# ICO container with PNG-compressed entries
$out = New-Object System.IO.MemoryStream
$bw = New-Object System.IO.BinaryWriter($out)
$bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $len = $pngs[$i].Length
    $bw.Write([byte]($(if ($s -ge 256) { 0 } else { $s }))); $bw.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $bw.Write([byte]0); $bw.Write([byte]0); $bw.Write([UInt16]1); $bw.Write([UInt16]32)
    $bw.Write([UInt32]$len); $bw.Write([UInt32]$offset)
    $offset += $len
}
foreach ($p in $pngs) { $bw.Write($p) }
$bw.Flush()
[System.IO.File]::WriteAllBytes((Join-Path $dir 'vsg.ico'), $out.ToArray())
"wrote vsg.ico ($($sizes -join ', ')), vsg-32.png, vsg-256.png"
