# Draws Norn's icon and packs it as src\Norn.App\Assets\Norn.ico.
#
# The design (design doc: "The tray", Icon): a rust-red ball of yarn, for the Norns who weave
# fate, with the rune ᚾ (naudiz, "N") hand-drawn on it in parchment cream.
#
# Each size is drawn for its size rather than scaled down from the large one: fewer strands as it
# shrinks, no shading at 32 px and below, and below 40 px the rune is straight strokes on the pixel
# grid (at 16 and 20 px each pixel of it is rounded to full, half or none, so it stays crisp).
#
# Windows PowerShell 5.1 (System.Drawing):
#   powershell -File tools\make-icon.ps1                    # writes the .ico
#   powershell -File tools\make-icon.ps1 -Preview out.png  # also a sheet of every size on dark and light
param(
    [string]$Out = (Join-Path $PSScriptRoot '..\src\Norn.App\Assets\Norn.ico'),
    [string]$Preview
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function C($hex) { [System.Drawing.ColorTranslator]::FromHtml($hex) }
function Pen($color, $width) { $p = New-Object System.Drawing.Pen $color, ([float]$width); $p.StartCap = 'Round'; $p.EndCap = 'Round'; $p.LineJoin = 'Round'; $p }
function Brush($color) { New-Object System.Drawing.SolidBrush $color }

$ball = C '#8A3A2B'      # rust
$lit = C '#AE5640'       # where the light falls (upper left)
$strand = C '#5A2219'    # the wound strands and the rim
$rune = C '#F1E2C2'      # parchment cream
$runeEdge = C '#3E140D'  # a thin dark edge, so the rune stands off the strands

# A hand-drawn stroke from (x1,y1) to (x2,y2): the centre line wavers a little, the width swells
# and thins, and the ends taper unevenly. $seed varies the wobble between strokes; $grow widens
# the stroke and lengthens its ends (for the edge drawn under it). Deterministic: every run matches.
function BrushStroke($x1, $y1, $x2, $y2, [double]$w, [double]$seed, [double]$grow) {
    $dx = $x2 - $x1; $dy = $y2 - $y1; $len = [Math]::Sqrt($dx * $dx + $dy * $dy)
    $ux = $dx / $len; $uy = $dy / $len; $nx = -$uy; $ny = $ux
    $x1 -= $ux * $grow; $y1 -= $uy * $grow; $x2 += $ux * $grow; $y2 += $uy * $grow
    $n = 28; $left = @(); $right = @()
    for ($i = 0; $i -le $n; $i++) {
        $t = $i / $n
        $wobble = $w * (0.035 * [Math]::Sin(2 * [Math]::PI * (1.1 * $t + $seed)) + 0.015 * [Math]::Sin(2 * [Math]::PI * (2.7 * $t + 2 * $seed)))
        $taper = 0.86 + 0.14 * [Math]::Pow([Math]::Sin([Math]::PI * $t), 0.3)
        $half = ($w / 2 * (0.95 + 0.05 * [Math]::Sin(2 * [Math]::PI * (1.6 * $t + $seed + 0.3))) * $taper) + $grow
        $px = $x1 + ($x2 - $x1) * $t + $nx * $wobble; $py = $y1 + ($y2 - $y1) * $t + $ny * $wobble
        $left += New-Object System.Drawing.PointF ([float]($px + $nx * $half)), ([float]($py + $ny * $half))
        $right += New-Object System.Drawing.PointF ([float]($px - $nx * $half)), ([float]($py - $ny * $half))
    }
    $bulge = $w * 0.08 + $grow * 0.5
    $capEnd = New-Object System.Drawing.PointF ([float]($x2 + $ux * $bulge + $nx * $w * 0.08)), ([float]($y2 + $uy * $bulge + $ny * $w * 0.08))
    $capStart = New-Object System.Drawing.PointF ([float]($x1 - $ux * $bulge * 0.6 - $nx * $w * 0.06)), ([float]($y1 - $uy * $bulge * 0.6 - $ny * $w * 0.06))
    [array]::Reverse($right)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddClosedCurve([System.Drawing.PointF[]](@($left) + @($capEnd) + @($right) + @($capStart)), 0.15)
    $path
}

# One size, $n pixels. Per size: wound strands per family (0: a plain disc), their width, the
# rune's width and edge (on the 256 grid's proportions), and whether the ball is shaded.
function Draw($g, [int]$n, [int]$strands, [double]$strandWidth, [double]$runeWidth, [double]$edgeWidth, [bool]$shade) {
    $k = $n / 256
    $cx = 128 * $k; $cy = 128 * $k; $r = 120 * $k
    $f = $r / (104 * $k) # the rune was drawn against a 104 px ball

    $disc = New-Object System.Drawing.Drawing2D.GraphicsPath
    $disc.AddEllipse([float]($cx - $r), [float]($cy - $r), [float](2 * $r), [float](2 * $r))
    if ($shade) {
        $b = New-Object System.Drawing.Drawing2D.PathGradientBrush $disc
        $b.CenterPoint = New-Object System.Drawing.PointF ([float]($cx - $r * 0.38)), ([float]($cy - $r * 0.42))
        $b.CenterColor = $lit; $b.SurroundColors = [System.Drawing.Color[]]@($ball)
        $g.FillPath($b, $disc)
    } else { $g.FillPath((Brush $ball), $disc) }

    # Wound strands: each the visible half of a loop around the ball, which shows as half an
    # ellipse ending on the rim. Three families at different angles, alternating halves, so the
    # strands sweep evenly round the ball.
    if ($strands -gt 0) {
        $state = $g.Save(); $g.SetClip($disc); $pen = Pen $strand $strandWidth
        foreach ($family in @(@(20, 0), @(80, 180), @(140, 0))) {
            for ($i = 0; $i -lt $strands; $i++) {
                $m = if ($strands -eq 1) { 0.5 } else { 0.28 + 0.5 * $i / ($strands - 1) } # how open the loop looks
                $t = $g.Transform; $g.TranslateTransform([float]$cx, [float]$cy); $g.RotateTransform([float]$family[0])
                $g.DrawArc($pen, [float](-$r), [float](-$r * $m), [float](2 * $r), [float](2 * $r * $m), [float]$family[1], 180)
                $g.Transform = $t
            }
        }
        $g.Restore($state)
    }
    $g.DrawEllipse((Pen $strand ([Math]::Max(1, 4 * $k))), [float]($cx - $r), [float]($cy - $r), [float](2 * $r), [float](2 * $r))

    # The rune: a stem, and a cross-bar falling left to right.
    $runeWidth *= $f; $edgeWidth *= $f; $s = $k * $f
    $stem = @($cx, ($cy - 76 * $s), ($cx + 3 * $s), ($cy + 78 * $s))
    $bar = @(($cx - 44 * $s), ($cy - 26 * $s), ($cx + 46 * $s), ($cy + 24 * $s))
    if ($n -ge 40) {
        foreach ($grow in @($edgeWidth, 0)) {
            $fill = if ($grow -gt 0) { Brush $runeEdge } else { Brush $rune }
            $g.FillPath($fill, (BrushStroke $stem[0] $stem[1] $stem[2] $stem[3] $runeWidth 0.15 $grow))
            $g.FillPath($fill, (BrushStroke $bar[0] $bar[1] $bar[2] $bar[3] ($runeWidth * 0.92) 0.62 $grow))
        }
        return
    }
    # Small: too few pixels for a wobble. A straight stem on whole pixels, and the bar.
    $w = [Math]::Max(1, [Math]::Round($runeWidth))
    $x = [Math]::Round($cx - $w / 2) + $w / 2
    $stemPen = New-Object System.Drawing.Pen $rune, ([float]$w)
    $g.DrawLine($stemPen, [float]$x, [float][Math]::Round($stem[1]), [float]$x, [float][Math]::Round($stem[3]))
    if ($n -gt 20) {
        $g.DrawLine((New-Object System.Drawing.Pen $rune, ([float]$w)), [float]$bar[0], [float]$bar[1], [float]$bar[2], [float]$bar[3])
        return
    }
    # 16 and 20 px: the bar drawn 8x larger, then each pixel's coverage rounded to full, half or
    # none, so its stair-steps are crisp rather than a smudge.
    $scale = 8
    $mask = New-Object System.Drawing.Bitmap ($n * $scale), ($n * $scale)
    $mg = [System.Drawing.Graphics]::FromImage($mask); $mg.SmoothingMode = 'AntiAlias'; $mg.Clear([System.Drawing.Color]::Transparent)
    $mg.DrawLine((New-Object System.Drawing.Pen ([System.Drawing.Color]::White), ([float]($runeWidth * $scale))),
        [float]($bar[0] * $scale), [float]($bar[1] * $scale), [float]($bar[2] * $scale), [float]($bar[3] * $scale))
    $mg.Dispose()
    for ($py = 0; $py -lt $n; $py++) {
        for ($px = 0; $px -lt $n; $px++) {
            $sum = 0
            for ($sy = 0; $sy -lt $scale; $sy++) { for ($sx = 0; $sx -lt $scale; $sx++) { $sum += $mask.GetPixel($px * $scale + $sx, $py * $scale + $sy).A } }
            $cover = $sum / ($scale * $scale * 255)
            $alpha = if ($cover -ge 0.6) { 255 } elseif ($cover -ge 0.25) { 128 } else { 0 }
            if ($alpha -gt 0) { $g.FillRectangle((Brush ([System.Drawing.Color]::FromArgb($alpha, $rune))), $px, $py, 1, 1) }
        }
    }
    $mask.Dispose()
}

# Size: strands, strand width, rune width, rune edge, shading.
$specs = [ordered]@{
    '256' = @(3, 4.5, 30, 5, $true)
    '64'  = @(2, 1.6, 8.5, 1.4, $true)
    '48'  = @(2, 1.3, 6.8, 1.1, $true)
    '40'  = @(1, 1.2, 5.8, 1, $true)
    '32'  = @(1, 1, 4.4, 0, $false)
    '24'  = @(1, 0.8, 3.4, 0, $false)
    '20'  = @(0, 0, 2.8, 0, $false)
    '16'  = @(0, 0, 2.4, 0, $false)
}
$images = [ordered]@{}
foreach ($size in $specs.Keys) {
    $n = [int]$size; $sp = $specs[$size]
    $b = New-Object System.Drawing.Bitmap $n, $n
    $g = [System.Drawing.Graphics]::FromImage($b); $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'; $g.Clear([System.Drawing.Color]::Transparent)
    Draw $g $n $sp[0] $sp[1] $sp[2] $sp[3] $sp[4]
    $g.Dispose(); $images[$size] = $b
}

# The .ico: one PNG entry per size, smallest first (Windows Vista and later read PNG entries).
$order = $images.Keys | Sort-Object { [int]$_ }
$pngs = foreach ($size in $order) { $ms = New-Object System.IO.MemoryStream; $images[$size].Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); , $ms.ToArray() }
$ico = New-Object System.IO.MemoryStream; $w = New-Object System.IO.BinaryWriter $ico
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$pngs.Count)
$offset = 6 + 16 * $pngs.Count; $i = 0
foreach ($size in $order) {
    $dim = if ([int]$size -ge 256) { 0 } else { [int]$size }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$pngs[$i].Length); $w.Write([uint32]$offset)
    $offset += $pngs[$i].Length; $i++
}
foreach ($png in $pngs) { $w.Write($png) }
$Out = [IO.Path]::GetFullPath($Out)
[IO.File]::WriteAllBytes($Out, $ico.ToArray())
"wrote $Out ($($ico.Length) bytes; $($order -join ', ') px)"

if ($Preview) {
    $sheet = New-Object System.Drawing.Bitmap 980, 560
    $g = [System.Drawing.Graphics]::FromImage($sheet); $g.Clear((C '#202020')); $g.TextRenderingHint = 'AntiAlias'
    $light = C '#F3F3F3'; $font = New-Object System.Drawing.Font 'Segoe UI', 9
    $g.FillRectangle((Brush $light), 490, 0, 490, 280)
    $g.DrawImage($images['256'], 117, 12, 256, 256); $g.DrawImage($images['256'], 607, 12, 256, 256)
    foreach ($row in @(@{ Y = 292; Dark = $true }, @{ Y = 425; Dark = $false })) {
        if (-not $row.Dark) { $g.FillRectangle((Brush $light), 0, $row.Y - 8, 980, 143) }
        $fg = if ($row.Dark) { [System.Drawing.Brushes]::Silver } else { [System.Drawing.Brushes]::DimGray }
        $x = 14
        foreach ($size in '64', '48', '40', '32', '24', '20', '16') {
            $n = [int]$size
            $g.DrawString($size, $font, $fg, $x, $row.Y); $g.DrawImage($images[$size], $x, $row.Y + 18, $n, $n); $x += $n + 10
            if ($n -le 24) {
                $g.InterpolationMode = 'NearestNeighbor'; $g.PixelOffsetMode = 'Half'
                $z = [int](96 / $n) * $n; $g.DrawImage($images[$size], $x, $row.Y + 18, $z, $z); $x += $z + 18
                $g.InterpolationMode = 'Default'; $g.PixelOffsetMode = 'Default'
            } else { $x += 12 }
        }
    }
    $g.Dispose(); $sheet.Save($Preview); "preview $Preview"
}
