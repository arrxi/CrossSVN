<#
.SYNOPSIS
    Generates crisp, 100% transparent-background, TortoiseSVN-style desktop icons
    (21 multi-size .ico files + app.png + AppIcon.icns + visual preview contact sheet).
#>
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing

$repoRoot = Split-Path -Parent $PSScriptRoot
$iconsDir = Join-Path $repoRoot "src\CrossSvn.Gui\Assets\Icons"
New-Item -ItemType Directory -Force -Path $iconsDir | Out-Null

function New-Color([int]$a, [int]$r, [int]$g, [int]$b) {
    return [System.Drawing.Color]::FromArgb($a, $r, $g, $b)
}

function New-RoundedRectPath([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    if ($d -gt $w) { $d = $w }
    if ($d -gt $h) { $d = $h }
    if ($d -le 0.5) {
        $path.AddRectangle([System.Drawing.RectangleF]::new($x, $y, $w, $h))
        return $path
    }
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $path.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $path.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function Draw-Folder($g, [float]$x, [float]$y, [float]$w, [float]$h) {
    # Back tab
    $back = New-Object System.Drawing.Drawing2D.GraphicsPath
    $tabW = $w * 0.42
    $tabH = $h * 0.16
    $back.AddPolygon(@(
        [System.Drawing.PointF]::new($x, $y + $tabH),
        [System.Drawing.PointF]::new($x + $w * 0.06, $y),
        [System.Drawing.PointF]::new($x + $tabW, $y),
        [System.Drawing.PointF]::new($x + $tabW + $w * 0.08, $y + $tabH),
        [System.Drawing.PointF]::new($x + $w, $y + $tabH),
        [System.Drawing.PointF]::new($x + $w, $y + $h),
        [System.Drawing.PointF]::new($x, $y + $h)
    ))
    $b1 = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        [System.Drawing.PointF]::new($x, $y),
        [System.Drawing.PointF]::new($x, $y + $h),
        (New-Color 255 247 210 92),
        (New-Color 255 218 158 34))
    $g.FillPath($b1, $back)
    $p1 = New-Object System.Drawing.Pen((New-Color 255 158 108 18), [Math]::Max(1.0, $w * 0.045))
    $p1.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
    $g.DrawPath($p1, $back)

    # Front flap
    $front = New-RoundedRectPath ($x + $w * 0.02) ($y + $h * 0.24) ($w * 0.96) ($h * 0.74) ($w * 0.06)
    $b2 = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        [System.Drawing.PointF]::new($x, $y + $h * 0.24),
        [System.Drawing.PointF]::new($x, $y + $h),
        (New-Color 255 255 232 135),
        (New-Color 255 238 180 48))
    $g.FillPath($b2, $front)
    $g.DrawPath($p1, $front)

    # Top gloss highlight
    $hl = New-Object System.Drawing.Pen((New-Color 150 255 255 255), [Math]::Max(1.0, $w * 0.035))
    $g.DrawLine($hl, $x + $w * 0.08, $y + $h * 0.29, $x + $w * 0.92, $y + $h * 0.29)

    $hl.Dispose(); $b1.Dispose(); $b2.Dispose(); $p1.Dispose(); $back.Dispose(); $front.Dispose()
}

function Draw-Document($g, [float]$x, [float]$y, [float]$w, [float]$h, [bool]$withLines = $true) {
    $fold = $w * 0.26
    $doc = New-Object System.Drawing.Drawing2D.GraphicsPath
    $doc.AddPolygon(@(
        [System.Drawing.PointF]::new($x, $y),
        [System.Drawing.PointF]::new($x + $w - $fold, $y),
        [System.Drawing.PointF]::new($x + $w, $y + $fold),
        [System.Drawing.PointF]::new($x + $w, $y + $h),
        [System.Drawing.PointF]::new($x, $y + $h)
    ))
    $b = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        [System.Drawing.PointF]::new($x, $y),
        [System.Drawing.PointF]::new($x, $y + $h),
        (New-Color 255 255 255 255),
        (New-Color 255 228 235 245))
    $g.FillPath($b, $doc)
    $p = New-Object System.Drawing.Pen((New-Color 255 96 116 142), [Math]::Max(1.0, $w * 0.05))
    $p.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
    $g.DrawPath($p, $doc)

    # Folded corner
    $corner = New-Object System.Drawing.Drawing2D.GraphicsPath
    $corner.AddPolygon(@(
        [System.Drawing.PointF]::new($x + $w - $fold, $y),
        [System.Drawing.PointF]::new($x + $w - $fold, $y + $fold),
        [System.Drawing.PointF]::new($x + $w, $y + $fold)
    ))
    $cb = New-Object System.Drawing.SolidBrush((New-Color 255 208 220 236))
    $g.FillPath($cb, $corner)
    $g.DrawPath($p, $corner)

    if ($withLines) {
        $lp = New-Object System.Drawing.Pen((New-Color 255 128 148 172), [Math]::Max(1.0, $h * 0.05))
        foreach ($row in @(0.34, 0.50, 0.66, 0.80)) {
            $len = if ($row -eq 0.80) { 0.48 } else { 0.68 }
            $g.DrawLine($lp, $x + $w * 0.15, $y + $h * $row, $x + $w * (0.15 + $len), $y + $h * $row)
        }
        $lp.Dispose()
    }
    $cb.Dispose(); $corner.Dispose(); $b.Dispose(); $p.Dispose(); $doc.Dispose()
}

function Draw-BlockArrow($g, [float]$cx, [float]$cy, [float]$w, [float]$h, [string]$dir, $cTop, $cBot, $cBorder) {
    $hw = $w / 2.0
    $hh = $h / 2.0
    $sw = $w * 0.24
    $pts = switch ($dir) {
        "down" {
            @(
                [System.Drawing.PointF]::new($cx - $sw, $cy - $hh),
                [System.Drawing.PointF]::new($cx + $sw, $cy - $hh),
                [System.Drawing.PointF]::new($cx + $sw, $cy + $hh * 0.05),
                [System.Drawing.PointF]::new($cx + $hw, $cy + $hh * 0.05),
                [System.Drawing.PointF]::new($cx, $cy + $hh),
                [System.Drawing.PointF]::new($cx - $hw, $cy + $hh * 0.05),
                [System.Drawing.PointF]::new($cx - $sw, $cy + $hh * 0.05)
            )
        }
        "up" {
            @(
                [System.Drawing.PointF]::new($cx, $cy - $hh),
                [System.Drawing.PointF]::new($cx + $hw, $cy - $hh * 0.05),
                [System.Drawing.PointF]::new($cx + $sw, $cy - $hh * 0.05),
                [System.Drawing.PointF]::new($cx + $sw, $cy + $hh),
                [System.Drawing.PointF]::new($cx - $sw, $cy + $hh),
                [System.Drawing.PointF]::new($cx - $sw, $cy - $hh * 0.05),
                [System.Drawing.PointF]::new($cx - $hw, $cy - $hh * 0.05)
            )
        }
        "right" {
            $rsw = $h * 0.24
            @(
                [System.Drawing.PointF]::new($cx - $hw, $cy - $rsw),
                [System.Drawing.PointF]::new($cx + $hw * 0.05, $cy - $rsw),
                [System.Drawing.PointF]::new($cx + $hw * 0.05, $cy - $hh),
                [System.Drawing.PointF]::new($cx + $hw, $cy),
                [System.Drawing.PointF]::new($cx + $hw * 0.05, $cy + $hh),
                [System.Drawing.PointF]::new($cx + $hw * 0.05, $cy + $rsw),
                [System.Drawing.PointF]::new($cx - $hw, $cy + $rsw)
            )
        }
    }
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddPolygon($pts)
    $b = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        [System.Drawing.PointF]::new($cx, $cy - $hh),
        [System.Drawing.PointF]::new($cx, $cy + $hh),
        $cTop, $cBot)
    $g.FillPath($b, $path)
    $p = New-Object System.Drawing.Pen($cBorder, [Math]::Max(1.0, [Math]::Min($w, $h) * 0.065))
    $p.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
    $g.DrawPath($p, $path)
    $b.Dispose(); $p.Dispose(); $path.Dispose()
}

function Draw-Magnifier($g, [float]$cx, [float]$cy, [float]$r) {
    # Handle
    $hp = New-Object System.Drawing.Pen((New-Color 255 68 78 92), [Math]::Max(1.8, $r * 0.42))
    $hp.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $hp.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $g.DrawLine($hp, $cx + $r * 0.65, $cy + $r * 0.65, $cx + $r * 1.55, $cy + $r * 1.55)
    # Lens fill
    $lb = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        [System.Drawing.PointF]::new($cx - $r, $cy - $r),
        [System.Drawing.PointF]::new($cx + $r, $cy + $r),
        (New-Color 235 205 238 255),
        (New-Color 235 120 190 245))
    $g.FillEllipse($lb, $cx - $r, $cy - $r, $r * 2, $r * 2)
    # Rim
    $rp = New-Object System.Drawing.Pen((New-Color 255 34 86 150), [Math]::Max(1.3, $r * 0.26))
    $g.DrawEllipse($rp, $cx - $r, $cy - $r, $r * 2, $r * 2)
    # Shine
    $sb = New-Object System.Drawing.SolidBrush((New-Color 175 255 255 255))
    $g.FillEllipse($sb, $cx - $r * 0.52, $cy - $r * 0.56, $r * 0.48, $r * 0.34)
    $hp.Dispose(); $lb.Dispose(); $rp.Dispose(); $sb.Dispose()
}

function Draw-Padlock($g, [float]$s, [bool]$unlocked) {
    # Shackle
    $shacklePen = New-Object System.Drawing.Pen((New-Color 255 110 124 140), [Math]::Max(1.6, $s * 0.11))
    $shacklePen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $shacklePen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $sx = if ($unlocked) { $s * 0.42 } else { $s * 0.28 }
    $sy = if ($unlocked) { $s * 0.08 } else { $s * 0.12 }
    $g.DrawArc($shacklePen, $sx, $sy, $s * 0.44, $s * 0.44, 180, 180)
    $g.DrawLine($shacklePen, $sx, $sy + $s * 0.22, $sx, $s * 0.46)
    if (-not $unlocked) {
        $g.DrawLine($shacklePen, $sx + $s * 0.44, $sy + $s * 0.22, $sx + $s * 0.44, $s * 0.46)
    }

    # Body
    $bx = if ($unlocked) { $s * 0.14 } else { $s * 0.18 }
    $bw = $s * 0.64
    $by = $s * 0.42
    $bh = $s * 0.48
    $body = New-RoundedRectPath $bx $by $bw $bh ($s * 0.08)
    $c1 = if ($unlocked) { New-Color 255 225 232 240 } else { New-Color 255 255 224 102 }
    $c2 = if ($unlocked) { New-Color 255 168 180 196 } else { New-Color 255 218 152 24 }
    $cb = if ($unlocked) { New-Color 255 88 100 118 } else { New-Color 255 152 100 14 }
    $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        [System.Drawing.PointF]::new($bx, $by),
        [System.Drawing.PointF]::new($bx, $by + $bh), $c1, $c2)
    $g.FillPath($grad, $body)
    $bp = New-Object System.Drawing.Pen($cb, [Math]::Max(1.0, $s * 0.04))
    $g.DrawPath($bp, $body)

    # Keyhole
    $kh = New-Object System.Drawing.SolidBrush((New-Color 255 85 58 14))
    $kcx = $bx + $bw * 0.5
    $kcy = $by + $bh * 0.42
    $g.FillEllipse($kh, $kcx - $s * 0.06, $kcy - $s * 0.06, $s * 0.12, $s * 0.12)
    $g.FillRectangle($kh, $kcx - $s * 0.03, $kcy, $s * 0.06, $s * 0.16)
    $kh.Dispose(); $bp.Dispose(); $grad.Dispose(); $body.Dispose(); $shacklePen.Dispose()
}

function Render-IconBitmap([string]$name, [int]$size) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.Clear([System.Drawing.Color]::Transparent)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality

    [float]$s = $size
    $stroke = [Math]::Max(1.2, $s * 0.05)

    switch ($name) {
        "app" {
            # Transparent-background TortoiseSVN-inspired floating blue/teal SVN version tree emblem (no square card!)
            $penOutline = New-Object System.Drawing.Pen((New-Color 255 18 68 130), [Math]::Max(1.8, $s * 0.16))
            $penOutline.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
            $penOutline.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
            $penFill = New-Object System.Drawing.Pen((New-Color 255 56 154 242), [Math]::Max(1.2, $s * 0.10))
            $penFill.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
            $penFill.EndCap = [System.Drawing.Drawing2D.LineCap]::Round

            # Trunk + branch curve
            $g.DrawLine($penOutline, $s * 0.30, $s * 0.80, $s * 0.30, $s * 0.20)
            $g.DrawBezier($penOutline, $s * 0.30, $s * 0.62, $s * 0.30, $s * 0.45, $s * 0.72, $s * 0.50, $s * 0.72, $s * 0.30)
            $g.DrawLine($penFill, $s * 0.30, $s * 0.80, $s * 0.30, $s * 0.20)
            $g.DrawBezier($penFill, $s * 0.30, $s * 0.62, $s * 0.30, $s * 0.45, $s * 0.72, $s * 0.50, $s * 0.72, $s * 0.30)

            # 3 crisp glossy nodes (bottom blue, top blue, branch green)
            $nodes = @(
                @{ X = 0.30; Y = 0.80; C1 = (New-Color 255 96 184 255); C2 = (New-Color 255 24 102 198); CB = (New-Color 255 16 58 118) },
                @{ X = 0.30; Y = 0.20; C1 = (New-Color 255 96 184 255); C2 = (New-Color 255 24 102 198); CB = (New-Color 255 16 58 118) },
                @{ X = 0.72; Y = 0.28; C1 = (New-Color 255 112 224 136); C2 = (New-Color 255 26 156 64); CB = (New-Color 255 14 96 38) }
            )
            $nr = $s * 0.145
            foreach ($n in $nodes) {
                $nx = $s * $n.X; $ny = $s * $n.Y
                $nb = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
                    [System.Drawing.PointF]::new($nx, $ny - $nr),
                    [System.Drawing.PointF]::new($nx, $ny + $nr), $n.C1, $n.C2)
                $np = New-Object System.Drawing.Pen($n.CB, [Math]::Max(1.0, $s * 0.04))
                $g.FillEllipse($nb, $nx - $nr, $ny - $nr, $nr * 2, $nr * 2)
                $g.DrawEllipse($np, $nx - $nr, $ny - $nr, $nr * 2, $nr * 2)
                $hi = New-Object System.Drawing.SolidBrush((New-Color 180 255 255 255))
                $g.FillEllipse($hi, $nx - $nr * 0.5, $ny - $nr * 0.55, $nr * 0.5, $nr * 0.35)
                $hi.Dispose(); $nb.Dispose(); $np.Dispose()
            }
            $penOutline.Dispose(); $penFill.Dispose()
        }
        "checkout" {
            Draw-Folder $g ($s * 0.08) ($s * 0.22) ($s * 0.76) ($s * 0.68)
            Draw-BlockArrow $g ($s * 0.68) ($s * 0.38) ($s * 0.52) ($s * 0.58) "down" (New-Color 255 112 226 112) (New-Color 255 24 148 42) (New-Color 255 14 92 26)
        }
        "update" {
            # Crisp emerald green down arrow (classic TortoiseSVN / VCS Update palette)
            Draw-BlockArrow $g ($s * 0.50) ($s * 0.50) ($s * 0.72) ($s * 0.78) "down" (New-Color 255 96 220 126) (New-Color 255 20 150 62) (New-Color 255 12 96 38)
        }
        "commit" {
            # Crisp cobalt blue up arrow (calm, modern VCS Commit palette)
            Draw-BlockArrow $g ($s * 0.50) ($s * 0.50) ($s * 0.72) ($s * 0.78) "up" (New-Color 255 96 184 255) (New-Color 255 24 104 214) (New-Color 255 14 62 142)
        }
        "log" {
            Draw-Document $g ($s * 0.12) ($s * 0.08) ($s * 0.64) ($s * 0.80) $true
            # Small clock badge bottom-right
            $cx = $s * 0.68; $cy = $s * 0.68; $cr = $s * 0.24
            $cb = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
                [System.Drawing.PointF]::new($cx, $cy - $cr),
                [System.Drawing.PointF]::new($cx, $cy + $cr),
                (New-Color 255 255 255 255), (New-Color 255 210 230 250))
            $cp = New-Object System.Drawing.Pen((New-Color 255 28 96 178), [Math]::Max(1.2, $s * 0.055))
            $g.FillEllipse($cb, $cx - $cr, $cy - $cr, $cr * 2, $cr * 2)
            $g.DrawEllipse($cp, $cx - $cr, $cy - $cr, $cr * 2, $cr * 2)
            $hp = New-Object System.Drawing.Pen((New-Color 255 24 64 128), [Math]::Max(1.1, $s * 0.045))
            $g.DrawLine($hp, $cx, $cy, $cx, $cy - $cr * 0.58)
            $g.DrawLine($hp, $cx, $cy, $cx + $cr * 0.45, $cy + $cr * 0.25)
            $cb.Dispose(); $cp.Dispose(); $hp.Dispose()
        }
        "repobrowser" {
            # Classic blue globe + small yellow folder
            $gx = $s * 0.44; $gy = $s * 0.44; $gr = $s * 0.34
            $gb = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
                [System.Drawing.PointF]::new($gx - $gr, $gy - $gr),
                [System.Drawing.PointF]::new($gx + $gr, $gy + $gr),
                (New-Color 255 112 204 255), (New-Color 255 24 102 188))
            $g.FillEllipse($gb, $gx - $gr, $gy - $gr, $gr * 2, $gr * 2)
            $gp = New-Object System.Drawing.Pen((New-Color 255 18 72 138), [Math]::Max(1.0, $s * 0.04))
            $g.DrawEllipse($gp, $gx - $gr, $gy - $gr, $gr * 2, $gr * 2)
            $gridP = New-Object System.Drawing.Pen((New-Color 170 255 255 255), [Math]::Max(0.9, $s * 0.03))
            $g.DrawEllipse($gridP, $gx - $gr * 0.48, $gy - $gr, $gr * 0.96, $gr * 2)
            $g.DrawLine($gridP, $gx - $gr, $gy, $gx + $gr, $gy)
            $gb.Dispose(); $gp.Dispose(); $gridP.Dispose()
            Draw-Folder $g ($s * 0.42) ($s * 0.46) ($s * 0.50) ($s * 0.44)
        }
        "repostatus" {
            Draw-Document $g ($s * 0.10) ($s * 0.08) ($s * 0.62) ($s * 0.78) $true
            Draw-Magnifier $g ($s * 0.56) ($s * 0.54) ($s * 0.21)
        }
        "resolve" {
            # Warning triangle + green check badge
            $tri = New-Object System.Drawing.Drawing2D.GraphicsPath
            $tri.AddPolygon(@(
                [System.Drawing.PointF]::new($s * 0.46, $s * 0.10),
                [System.Drawing.PointF]::new($s * 0.84, $s * 0.80),
                [System.Drawing.PointF]::new($s * 0.08, $s * 0.80)
            ))
            $tb = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
                [System.Drawing.PointF]::new($s * 0.46, $s * 0.10),
                [System.Drawing.PointF]::new($s * 0.46, $s * 0.80),
                (New-Color 255 255 232 96), (New-Color 255 235 162 20))
            $tp = New-Object System.Drawing.Pen((New-Color 255 166 102 10), [Math]::Max(1.2, $s * 0.045))
            $tp.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
            $g.FillPath($tb, $tri)
            $g.DrawPath($tp, $tri)
            $ex = New-Object System.Drawing.SolidBrush((New-Color 255 110 54 0))
            $g.FillRectangle($ex, $s * 0.425, $s * 0.34, $s * 0.07, $s * 0.24)
            $g.FillEllipse($ex, $s * 0.42, $s * 0.64, $s * 0.08, $s * 0.08)
            $tb.Dispose(); $tp.Dispose(); $ex.Dispose(); $tri.Dispose()

            # Green check circle bottom-right
            $cx = $s * 0.72; $cy = $s * 0.72; $cr = $s * 0.22
            $gb = New-Object System.Drawing.SolidBrush((New-Color 255 34 168 68))
            $gp = New-Object System.Drawing.Pen((New-Color 255 16 104 38), [Math]::Max(1.0, $s * 0.04))
            $g.FillEllipse($gb, $cx - $cr, $cy - $cr, $cr * 2, $cr * 2)
            $g.DrawEllipse($gp, $cx - $cr, $cy - $cr, $cr * 2, $cr * 2)
            $ck = New-Object System.Drawing.Pen((New-Color 255 255 255 255), [Math]::Max(1.4, $s * 0.06))
            $ck.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
            $ck.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
            $g.DrawLines($ck, @(
                [System.Drawing.PointF]::new($cx - $cr * 0.48, $cy + $cr * 0.04),
                [System.Drawing.PointF]::new($cx - $cr * 0.12, $cy + $cr * 0.42),
                [System.Drawing.PointF]::new($cx + $cr * 0.52, $cy - $cr * 0.36)
            ))
            $gb.Dispose(); $gp.Dispose(); $ck.Dispose()
        }
        "revert" {
            # Classic curved counter-clockwise blue undo arrow
            $pOut = New-Object System.Drawing.Pen((New-Color 255 18 76 148), [Math]::Max(2.0, $s * 0.19))
            $pIn = New-Object System.Drawing.Pen((New-Color 255 72 166 248), [Math]::Max(1.2, $s * 0.11))
            $pOut.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
            $pIn.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
            $g.DrawArc($pOut, $s * 0.18, $s * 0.22, $s * 0.64, $s * 0.60, 210, 235)
            $g.DrawArc($pIn, $s * 0.18, $s * 0.22, $s * 0.64, $s * 0.60, 210, 235)
            # Arrowhead pointing left-down
            $head = New-Object System.Drawing.Drawing2D.GraphicsPath
            $head.AddPolygon(@(
                [System.Drawing.PointF]::new($s * 0.08, $s * 0.44),
                [System.Drawing.PointF]::new($s * 0.42, $s * 0.46),
                [System.Drawing.PointF]::new($s * 0.24, $s * 0.16)
            ))
            $hb = New-Object System.Drawing.SolidBrush((New-Color 255 52 148 238))
            $hp = New-Object System.Drawing.Pen((New-Color 255 18 76 148), [Math]::Max(1.0, $s * 0.04))
            $hp.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
            $g.FillPath($hb, $head)
            $g.DrawPath($hp, $head)
            $pOut.Dispose(); $pIn.Dispose(); $hb.Dispose(); $hp.Dispose(); $head.Dispose()
        }
        "cleanup" {
            # Classic TortoiseSVN diagonal broom
            $handle = New-Object System.Drawing.Pen((New-Color 255 150 96 42), [Math]::Max(1.8, $s * 0.10))
            $handle.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
            $handle.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
            $g.DrawLine($handle, $s * 0.80, $s * 0.12, $s * 0.44, $s * 0.50)

            # Bristles
            $br = New-Object System.Drawing.Drawing2D.GraphicsPath
            $br.AddPolygon(@(
                [System.Drawing.PointF]::new($s * 0.36, $s * 0.42),
                [System.Drawing.PointF]::new($s * 0.56, $s * 0.60),
                [System.Drawing.PointF]::new($s * 0.34, $s * 0.90),
                [System.Drawing.PointF]::new($s * 0.08, $s * 0.68)
            ))
            $bb = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
                [System.Drawing.PointF]::new($s * 0.45, $s * 0.45),
                [System.Drawing.PointF]::new($s * 0.15, $s * 0.88),
                (New-Color 255 248 206 88), (New-Color 255 204 142 32))
            $bp = New-Object System.Drawing.Pen((New-Color 255 142 88 18), [Math]::Max(1.0, $s * 0.04))
            $bp.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
            $g.FillPath($bb, $br)
            $g.DrawPath($bp, $br)

            # Red tie band
            $band = New-Object System.Drawing.Pen((New-Color 255 210 48 38), [Math]::Max(1.6, $s * 0.08))
            $g.DrawLine($band, $s * 0.35, $s * 0.45, $s * 0.54, $s * 0.62)
            $handle.Dispose(); $bb.Dispose(); $bp.Dispose(); $band.Dispose(); $br.Dispose()
        }
        "lock" {
            Draw-Padlock $g $s $false
        }
        "unlock" {
            Draw-Padlock $g $s $true
        }
        "branch" {
            # Forking arrows (blue straight + green branch right)
            $p1 = New-Object System.Drawing.Pen((New-Color 255 28 118 212), [Math]::Max(1.8, $s * 0.12))
            $p2 = New-Object System.Drawing.Pen((New-Color 255 34 166 68), [Math]::Max(1.8, $s * 0.12))
            $p1.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
            $p2.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
            $g.DrawLine($p1, $s * 0.28, $s * 0.84, $s * 0.28, $s * 0.24)
            $g.DrawBezier($p2, $s * 0.28, $s * 0.66, $s * 0.28, $s * 0.46, $s * 0.72, $s * 0.50, $s * 0.72, $s * 0.28)
            # Heads
            Draw-BlockArrow $g ($s * 0.28) ($s * 0.22) ($s * 0.34) ($s * 0.32) "up" (New-Color 255 88 180 255) (New-Color 255 24 106 202) (New-Color 255 16 62 128)
            Draw-BlockArrow $g ($s * 0.72) ($s * 0.24) ($s * 0.34) ($s * 0.32) "up" (New-Color 255 110 222 120) (New-Color 255 26 152 54) (New-Color 255 16 92 32)
            $p1.Dispose(); $p2.Dispose()
        }
        "switch" {
            # Two opposite horizontal arrows (blue right, green left)
            Draw-BlockArrow $g ($s * 0.52) ($s * 0.30) ($s * 0.76) ($s * 0.38) "right" (New-Color 255 88 180 255) (New-Color 255 22 104 202) (New-Color 255 14 62 126)
            $g.TranslateTransform($s, $s)
            $g.RotateTransform(180)
            Draw-BlockArrow $g ($s * 0.52) ($s * 0.30) ($s * 0.76) ($s * 0.38) "right" (New-Color 255 112 224 118) (New-Color 255 28 156 54) (New-Color 255 16 96 34)
            $g.ResetTransform()
        }
        "merge" {
            # Two streams converging into one upward arrow
            $p1 = New-Object System.Drawing.Pen((New-Color 255 28 118 212), [Math]::Max(1.8, $s * 0.12))
            $p2 = New-Object System.Drawing.Pen((New-Color 255 34 166 68), [Math]::Max(1.8, $s * 0.12))
            $p1.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
            $p2.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
            $g.DrawBezier($p1, $s * 0.22, $s * 0.84, $s * 0.22, $s * 0.56, $s * 0.50, $s * 0.58, $s * 0.50, $s * 0.36)
            $g.DrawBezier($p2, $s * 0.78, $s * 0.84, $s * 0.78, $s * 0.56, $s * 0.50, $s * 0.58, $s * 0.50, $s * 0.36)
            Draw-BlockArrow $g ($s * 0.50) ($s * 0.26) ($s * 0.44) ($s * 0.40) "up" (New-Color 255 128 192 255) (New-Color 255 32 114 210) (New-Color 255 18 68 136)
            $p1.Dispose(); $p2.Dispose()
        }
        "properties" {
            Draw-Document $g ($s * 0.10) ($s * 0.08) ($s * 0.64) ($s * 0.80) $true
            # Blue info circle badge
            $cx = $s * 0.70; $cy = $s * 0.70; $cr = $s * 0.23
            $ib = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
                [System.Drawing.PointF]::new($cx, $cy - $cr),
                [System.Drawing.PointF]::new($cx, $cy + $cr),
                (New-Color 255 88 180 255), (New-Color 255 20 96 196))
            $ip = New-Object System.Drawing.Pen((New-Color 255 14 60 128), [Math]::Max(1.0, $s * 0.04))
            $g.FillEllipse($ib, $cx - $cr, $cy - $cr, $cr * 2, $cr * 2)
            $g.DrawEllipse($ip, $cx - $cr, $cy - $cr, $cr * 2, $cr * 2)
            $w = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
            $g.FillEllipse($w, $cx - $cr * 0.16, $cy - $cr * 0.56, $cr * 0.32, $cr * 0.32)
            $g.FillRectangle($w, $cx - $cr * 0.14, $cy - $cr * 0.12, $cr * 0.28, $cr * 0.66)
            $ib.Dispose(); $ip.Dispose(); $w.Dispose()
        }
        "blame" {
            Draw-Document $g ($s * 0.10) ($s * 0.08) ($s * 0.64) ($s * 0.80) $false
            # Colored author blame stripes on left of document
            $colors = @((New-Color 255 52 152 238), (New-Color 255 46 178 88), (New-Color 255 236 142 36), (New-Color 255 52 152 238))
            for ($i = 0; $i -lt 4; $i++) {
                $sb = New-Object System.Drawing.SolidBrush($colors[$i])
                $g.FillRectangle($sb, $s * 0.18, $s * (0.28 + $i * 0.14), $s * 0.14, $s * 0.09)
                $sb.Dispose()
                $lp = New-Object System.Drawing.Pen((New-Color 255 128 148 172), [Math]::Max(1.0, $s * 0.04))
                $g.DrawLine($lp, $s * 0.38, $s * (0.325 + $i * 0.14), $s * 0.64, $s * (0.325 + $i * 0.14))
                $lp.Dispose()
            }
            Draw-Magnifier $g ($s * 0.62) ($s * 0.60) ($s * 0.18)
        }
        "shelve" {
            # Cardboard shelf box + blue down arrow (put changes into shelf)
            $box = New-RoundedRectPath ($s * 0.10) ($s * 0.44) ($s * 0.80) ($s * 0.46) ($s * 0.06)
            $bb = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
                [System.Drawing.PointF]::new($s * 0.10, $s * 0.44),
                [System.Drawing.PointF]::new($s * 0.10, $s * 0.90),
                (New-Color 255 242 204 134), (New-Color 255 198 144 68))
            $bp = New-Object System.Drawing.Pen((New-Color 255 138 88 30), [Math]::Max(1.0, $s * 0.045))
            $g.FillPath($bb, $box)
            $g.DrawPath($bp, $box)
            $slot = New-Object System.Drawing.SolidBrush((New-Color 255 148 96 36))
            $g.FillRectangle($slot, $s * 0.36, $s * 0.60, $s * 0.28, $s * 0.08)
            $bb.Dispose(); $bp.Dispose(); $slot.Dispose(); $box.Dispose()
            Draw-BlockArrow $g ($s * 0.50) ($s * 0.29) ($s * 0.46) ($s * 0.46) "down" (New-Color 255 88 180 255) (New-Color 255 20 96 196) (New-Color 255 14 58 124)
        }
        "unshelve" {
            # Cardboard shelf box + emerald green up arrow (restore changes from shelf)
            $box = New-RoundedRectPath ($s * 0.10) ($s * 0.44) ($s * 0.80) ($s * 0.46) ($s * 0.06)
            $bb = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
                [System.Drawing.PointF]::new($s * 0.10, $s * 0.44),
                [System.Drawing.PointF]::new($s * 0.10, $s * 0.90),
                (New-Color 255 242 204 134), (New-Color 255 198 144 68))
            $bp = New-Object System.Drawing.Pen((New-Color 255 138 88 30), [Math]::Max(1.0, $s * 0.045))
            $g.FillPath($bb, $box)
            $g.DrawPath($bp, $box)
            $slot = New-Object System.Drawing.SolidBrush((New-Color 255 148 96 36))
            $g.FillRectangle($slot, $s * 0.36, $s * 0.60, $s * 0.28, $s * 0.08)
            $bb.Dispose(); $bp.Dispose(); $slot.Dispose(); $box.Dispose()
            Draw-BlockArrow $g ($s * 0.50) ($s * 0.29) ($s * 0.46) ($s * 0.46) "up" (New-Color 255 110 228 134) (New-Color 255 22 152 62) (New-Color 255 14 96 38)
        }
        "createpatch" {
            # TortoiseSVN-inspired green criss-cross bandage patch icon
            $state = $g.Save()
            $g.TranslateTransform($s * 0.50, $s * 0.50)
            foreach ($ang in @(45, -45)) {
                $st2 = $g.Save()
                $g.RotateTransform($ang)
                $rect = New-RoundedRectPath (-$s * 0.44) (-$s * 0.16) ($s * 0.88) ($s * 0.32) ($s * 0.12)
                $gb = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
                    [System.Drawing.PointF]::new(0, -$s * 0.16),
                    [System.Drawing.PointF]::new(0, $s * 0.16),
                    (New-Color 255 128 232 134), (New-Color 255 34 168 62))
                $gp = New-Object System.Drawing.Pen((New-Color 255 18 106 36), [Math]::Max(1.0, $s * 0.045))
                $g.FillPath($gb, $rect)
                $g.DrawPath($gp, $rect)
                $pad = New-Object System.Drawing.SolidBrush((New-Color 255 216 250 220))
                $g.FillRectangle($pad, -$s * 0.15, -$s * 0.10, $s * 0.30, $s * 0.20)
                $gb.Dispose(); $gp.Dispose(); $pad.Dispose(); $rect.Dispose()
                $g.Restore($st2)
            }
            $g.Restore($state)
        }
        "applypatch" {
            # TortoiseSVN-inspired blue/indigo criss-cross bandage patch icon
            $state = $g.Save()
            $g.TranslateTransform($s * 0.50, $s * 0.50)
            foreach ($ang in @(45, -45)) {
                $st2 = $g.Save()
                $g.RotateTransform($ang)
                $rect = New-RoundedRectPath (-$s * 0.44) (-$s * 0.16) ($s * 0.88) ($s * 0.32) ($s * 0.12)
                $gb = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
                    [System.Drawing.PointF]::new(0, -$s * 0.16),
                    [System.Drawing.PointF]::new(0, $s * 0.16),
                    (New-Color 255 134 172 252), (New-Color 255 56 96 206))
                $gp = New-Object System.Drawing.Pen((New-Color 255 28 54 134), [Math]::Max(1.0, $s * 0.045))
                $g.FillPath($gb, $rect)
                $g.DrawPath($gp, $rect)
                $pad = New-Object System.Drawing.SolidBrush((New-Color 255 218 232 255))
                $g.FillRectangle($pad, -$s * 0.15, -$s * 0.10, $s * 0.30, $s * 0.20)
                $gb.Dispose(); $gp.Dispose(); $pad.Dispose(); $rect.Dispose()
                $g.Restore($st2)
            }
            $g.Restore($state)
        }
        "graph" {
            # Revision graph connected nodes
            $ep = New-Object System.Drawing.Pen((New-Color 255 96 112 132), [Math]::Max(1.4, $s * 0.07))
            $g.DrawLine($ep, $s * 0.26, $s * 0.78, $s * 0.26, $s * 0.22)
            $g.DrawLine($ep, $s * 0.26, $s * 0.56, $s * 0.74, $s * 0.40)
            $g.DrawLine($ep, $s * 0.74, $s * 0.40, $s * 0.74, $s * 0.20)
            $ep.Dispose()
            $pts = @(
                @{ X = 0.26; Y = 0.78; C = (New-Color 255 42 132 224) },
                @{ X = 0.26; Y = 0.52; C = (New-Color 255 42 132 224) },
                @{ X = 0.26; Y = 0.22; C = (New-Color 255 42 132 224) },
                @{ X = 0.74; Y = 0.40; C = (New-Color 255 38 172 72) },
                @{ X = 0.74; Y = 0.20; C = (New-Color 255 236 142 32) }
            )
            $r = $s * 0.115
            foreach ($pt in $pts) {
                $b = New-Object System.Drawing.SolidBrush($pt.C)
                $p = New-Object System.Drawing.Pen((New-Color 255 28 44 64), [Math]::Max(1.0, $s * 0.035))
                $g.FillEllipse($b, $s * $pt.X - $r, $s * $pt.Y - $r, $r * 2, $r * 2)
                $g.DrawEllipse($p, $s * $pt.X - $r, $s * $pt.Y - $r, $r * 2, $r * 2)
                $b.Dispose(); $p.Dispose()
            }
        }
        "relocate" {
            Draw-Folder $g ($s * 0.06) ($s * 0.14) ($s * 0.48) ($s * 0.42)
            Draw-Folder $g ($s * 0.46) ($s * 0.48) ($s * 0.48) ($s * 0.42)
            Draw-BlockArrow $g ($s * 0.64) ($s * 0.30) ($s * 0.46) ($s * 0.34) "right" (New-Color 255 255 168 62) (New-Color 255 224 104 18) (New-Color 255 148 64 10)
        }
        "monitor" {
            # Crisp monitor display + green check pulse
            $scr = New-RoundedRectPath ($s * 0.08) ($s * 0.12) ($s * 0.84) ($s * 0.58) ($s * 0.06)
            $sb = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
                [System.Drawing.PointF]::new($s * 0.08, $s * 0.12),
                [System.Drawing.PointF]::new($s * 0.08, $s * 0.70),
                (New-Color 255 64 84 110), (New-Color 255 34 46 64))
            $sp = New-Object System.Drawing.Pen((New-Color 255 24 34 48), [Math]::Max(1.1, $s * 0.045))
            $g.FillPath($sb, $scr)
            $g.DrawPath($sp, $scr)
            # Inner screen
            $inB = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
                [System.Drawing.PointF]::new($s * 0.14, $s * 0.18),
                [System.Drawing.PointF]::new($s * 0.14, $s * 0.64),
                (New-Color 255 186 232 255), (New-Color 255 96 176 236))
            $g.FillRectangle($inB, $s * 0.14, $s * 0.18, $s * 0.72, $s * 0.46)
            # Pulse line
            $pp = New-Object System.Drawing.Pen((New-Color 255 18 142 54), [Math]::Max(1.4, $s * 0.065))
            $pp.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
            $pp.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
            $pp.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
            $g.DrawLines($pp, @(
                [System.Drawing.PointF]::new($s * 0.18, $s * 0.44),
                [System.Drawing.PointF]::new($s * 0.34, $s * 0.44),
                [System.Drawing.PointF]::new($s * 0.44, $s * 0.26),
                [System.Drawing.PointF]::new($s * 0.56, $s * 0.54),
                [System.Drawing.PointF]::new($s * 0.66, $s * 0.40),
                [System.Drawing.PointF]::new($s * 0.82, $s * 0.40)
            ))
            # Stand
            $st = New-Object System.Drawing.SolidBrush((New-Color 255 72 86 104))
            $g.FillRectangle($st, $s * 0.42, $s * 0.70, $s * 0.16, $s * 0.14)
            $g.FillRectangle($st, $s * 0.28, $s * 0.82, $s * 0.44, $s * 0.08)
            $sb.Dispose(); $sp.Dispose(); $inB.Dispose(); $pp.Dispose(); $st.Dispose(); $scr.Dispose()
        }
    }

    $g.Dispose()
    return $bmp
}

function Save-MultiSizeIco([string]$name, [string]$outPath) {
    $sizes = @(16, 24, 32, 48, 256)
    $pngBlobs = @()
    foreach ($sz in $sizes) {
        $bmp = Render-IconBitmap $name $sz
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $pngBlobs += ,($ms.ToArray())
        $ms.Dispose()
        $bmp.Dispose()
    }

    $fs = [System.IO.File]::Create($outPath)
    $bw = New-Object System.IO.BinaryWriter($fs)
    # ICONDIR header
    $bw.Write([UInt16]0)
    $bw.Write([UInt16]1)
    $bw.Write([UInt16]$sizes.Count)

    $offset = 6 + (16 * $sizes.Count)
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $sz = $sizes[$i]
        $blob = $pngBlobs[$i]
        $bw.Write([byte]($(if ($sz -ge 256) { 0 } else { $sz })))
        $bw.Write([byte]($(if ($sz -ge 256) { 0 } else { $sz })))
        $bw.Write([byte]0)
        $bw.Write([byte]0)
        $bw.Write([UInt16]1)
        $bw.Write([UInt16]32)
        $bw.Write([UInt32]$blob.Length)
        $bw.Write([UInt32]$offset)
        $offset += $blob.Length
    }
    foreach ($blob in $pngBlobs) {
        $bw.Write($blob)
    }
    $bw.Flush(); $bw.Dispose(); $fs.Dispose()
}

function Save-Icns([string]$pngPath, [string]$icnsPath) {
    $png = [System.IO.File]::ReadAllBytes($pngPath)
    $chunkLen = 8 + $png.Length
    $totalLen = 8 + $chunkLen
    $fs = [System.IO.File]::Create($icnsPath)
    $writeBE = {
        param([UInt32]$v)
        $b = [BitConverter]::GetBytes($v)
        [Array]::Reverse($b)
        $fs.Write($b, 0, 4)
    }
    $fs.Write([System.Text.Encoding]::ASCII.GetBytes("icns"), 0, 4)
    & $writeBE ([UInt32]$totalLen)
    $fs.Write([System.Text.Encoding]::ASCII.GetBytes("ic08"), 0, 4)
    & $writeBE ([UInt32]$chunkLen)
    $fs.Write($png, 0, $png.Length)
    $fs.Dispose()
}

$allIcons = @(
    "app", "checkout", "update", "commit", "log", "repobrowser", "repostatus",
    "resolve", "revert", "cleanup", "lock", "unlock", "branch", "switch",
    "merge", "properties", "blame", "shelve", "unshelve", "createpatch", "applypatch",
    "graph", "relocate", "monitor"
)

foreach ($icon in $allIcons) {
    Save-MultiSizeIco $icon (Join-Path $iconsDir "$icon.ico")
}

$appPngPath = Join-Path $iconsDir "app.png"
$appBmp = Render-IconBitmap "app" 256
$appBmp.Save($appPngPath, [System.Drawing.Imaging.ImageFormat]::Png)
$appBmp.Dispose()
Save-Icns $appPngPath (Join-Path $iconsDir "AppIcon.icns")

# Render visual preview contact sheet on Windows Explorer light context-menu gray (#F2F2F2)
$cols = 7
$rows = 4
$cellW = 110
$cellH = 92
$sheet = New-Object System.Drawing.Bitmap(($cols * $cellW), ($rows * $cellH), [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$sg = [System.Drawing.Graphics]::FromImage($sheet)
$sg.Clear((New-Color 255 242 242 242))
$sg.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$font = New-Object System.Drawing.Font("Segoe UI", 9)
$textBrush = New-Object System.Drawing.SolidBrush((New-Color 255 30 30 30))

for ($i = 0; $i -lt $allIcons.Count; $i++) {
    $c = $i % $cols
    $r = [int][Math]::Floor($i / $cols)
    $x = $c * $cellW
    $y = $r * $cellH

    $b48 = Render-IconBitmap $allIcons[$i] 48
    $b16 = Render-IconBitmap $allIcons[$i] 16
    $sg.DrawImage($b48, $x + 14, $y + 12, 48, 48)
    $sg.DrawImage($b16, $x + 74, $y + 28, 16, 16)
    $sg.DrawString($allIcons[$i], $font, $textBrush, $x + 12, $y + 66)
    $b48.Dispose(); $b16.Dispose()
}
$previewPath = Join-Path $repoRoot "docs\test_screenshots\icons_preview_sheet.png"
$sheet.Save($previewPath, [System.Drawing.Imaging.ImageFormat]::Png)
$font.Dispose(); $textBrush.Dispose(); $sg.Dispose(); $sheet.Dispose()

Write-Host "Generated $($allIcons.Count) transparent TortoiseSVN-style icons + app.png + AppIcon.icns + preview sheet!"
