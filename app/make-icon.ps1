<#
    Generates app/LegionVitals.ico from code.

    Kept as a script rather than a committed binary so the icon is reviewable in a
    diff and tweakable without an image editor.

    DESIGN
    ------
    A silicon die with an ECG heartbeat running through it. The name is "Vitals",
    and that is literally what the app does -- it takes the machine's pulse -- so
    the icon says that rather than falling back on the generic lightning bolt
    every second utility ships. The die (rounded square + edge pins) carries the
    "hardware" half, the trace carries the "live" half, and the trace is drawn on
    top so it reads as a signal passing through the chip.

    Every element is positioned in canvas fractions, so all sizes are the same
    artwork rather than several hand-tuned drawings.

    Multi-resolution because Windows picks different frames in different places:
    16px for the title bar, 32px for Alt-Tab and the taskbar, 48px for Explorer,
    256px for the Start tile. Supplying one size makes Windows scale it badly,
    which is why cheap icons look crisp in some places and blurry in others.
    Frames are PNG inside the ICO (supported since Vista) so the big frame stays
    small.

    Three quality details that matter at small sizes:
      * Every frame is rendered supersampled and then downscaled. GDI+
        antialiasing alone leaves visible stair-stepping on the trace's diagonals.
      * The die, its pins, the glow and the peak dot are all dropped below 48px,
        where they turn to mud; those frames render one bold pulse instead, at
        higher contrast and a much heavier stroke.
      * The trace never touches the die outline, so the two shapes stay
        separable instead of merging into a blob.
#>

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing

$OutFile = Join-Path $PSScriptRoot "LegionVitals.ico"
$Sizes = @(16, 20, 24, 32, 48, 64, 128, 256)

# Shared palette -- the same accents the dashboard itself paints with, so the
# icon and the running app read as one product.
$Cyan    = [System.Drawing.Color]::FromArgb(255, 34, 211, 238)
$CyanLit = [System.Drawing.Color]::FromArgb(255, 125, 240, 255)
$Magenta = [System.Drawing.Color]::FromArgb(255, 232, 121, 249)

function New-RoundRect([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function New-Frame([int]$px) {
    $ss = if ($px -le 64) { 4 } else { 2 }
    $big = $px * $ss

    $bmp = New-Object System.Drawing.Bitmap($big, $big, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality

    # Below 48px there is not enough room for the die AND a legible trace: the
    # outline eats the margins and the spike collapses into a smudge. Those
    # frames drop the chip entirely and show one bold pulse filling the tile,
    # which is the half of the idea that still reads at 16px. 32px is included
    # deliberately -- it is the taskbar and Alt-Tab size, so a clean bold mark
    # matters there far more than a complete-but-muddy one.
    $tiny = $px -lt 48
    $detail = -not $tiny

    # ---- rounded tile with a diagonal gradient ---------------------------------
    $inset = [int]($big * 0.045)
    $radius = [single]($big * 0.235)
    $rect = New-Object System.Drawing.Rectangle($inset, $inset, ($big - 2*$inset), ($big - 2*$inset))
    $tile = New-RoundRect $rect.X $rect.Y $rect.Width $rect.Height $radius

    $bg = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $rect,
        [System.Drawing.Color]::FromArgb(255, 38, 44, 66),
        [System.Drawing.Color]::FromArgb(255, 11, 13, 20), 55.0)
    $g.FillPath($bg, $tile)

    # Inner top highlight: reads as a light source above, giving the tile depth
    # instead of looking like a flat swatch.
    if ($detail) {
        $hr = New-Object System.Drawing.Rectangle($rect.X, $rect.Y, $rect.Width, [int]($rect.Height * 0.5))
        $hl = New-Object System.Drawing.Drawing2D.GraphicsPath
        $d = $radius * 2
        $hl.AddArc($hr.X, $hr.Y, $d, $d, 180, 90)
        $hl.AddArc($hr.Right - $d, $hr.Y, $d, $d, 270, 90)
        $hl.AddLine([single]$hr.Right, [single]$hr.Bottom, [single]$hr.X, [single]$hr.Bottom)
        $hl.CloseFigure()
        $hlBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
            $hr,
            [System.Drawing.Color]::FromArgb(38, 255, 255, 255),
            [System.Drawing.Color]::FromArgb(0, 255, 255, 255), 90.0)
        $g.FillPath($hlBrush, $hl)
        $hlBrush.Dispose(); $hl.Dispose()
    }

    # ---- die: rounded square + edge pins ---------------------------------------
    # The pins are what make this read as a chip rather than as a plain frame, but
    # they are the first thing to become noise when downscaled, so they only exist
    # on the detailed frames.
    $dieX = [single]($big * 0.215)
    $dieW = [single]($big * 0.570)
    $dieR = [single]($big * 0.075)
    $pinLen = [single]($big * 0.062)
    $pinW = [single]($big * 0.043)
    $pinR = [single]($big * 0.018)

    if ($detail) {
        $pinBrush = New-Object System.Drawing.SolidBrush(
            [System.Drawing.Color]::FromArgb(190, 34, 211, 238))
        foreach ($f in @(0.34, 0.50, 0.66)) {
            $c = [single]($big * $f)
            # top / bottom
            $p1 = New-RoundRect ($c - $pinW/2) ($dieX - $pinLen) $pinW $pinLen $pinR
            $g.FillPath($pinBrush, $p1); $p1.Dispose()
            $p2 = New-RoundRect ($c - $pinW/2) ($dieX + $dieW) $pinW $pinLen $pinR
            $g.FillPath($pinBrush, $p2); $p2.Dispose()
            # left / right
            $p3 = New-RoundRect ($dieX - $pinLen) ($c - $pinW/2) $pinLen $pinW $pinR
            $g.FillPath($pinBrush, $p3); $p3.Dispose()
            $p4 = New-RoundRect ($dieX + $dieW) ($c - $pinW/2) $pinLen $pinW $pinR
            $g.FillPath($pinBrush, $p4); $p4.Dispose()
        }
        $pinBrush.Dispose()
    }

    $die = New-RoundRect $dieX $dieX $dieW $dieW $dieR
    if (-not $tiny) {
        $dieFill = New-Object System.Drawing.SolidBrush(
            [System.Drawing.Color]::FromArgb(70, 12, 30, 44))
        $g.FillPath($dieFill, $die)
        $dieFill.Dispose()

        $diePen = New-Object System.Drawing.Pen(
            [System.Drawing.Color]::FromArgb(215, 34, 211, 238), [single]($big * 0.030))
        $diePen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
        $g.DrawPath($diePen, $die)
        $diePen.Dispose()
    }

    # ---- the heartbeat ---------------------------------------------------------
    # Baseline, a small warm-up wobble, then one tall spike and its undershoot --
    # the shape everyone recognises as a pulse. Kept inside the die's horizontal
    # span so it never collides with the outline.
    # Two versions of the same gesture. The detailed one has the warm-up wobble
    # before the spike; the tiny one is stripped to a single spike spanning the
    # whole tile, because at 16px every extra vertex costs a pixel of clarity.
    $trace = if ($tiny) {
        @(
            @(0.140, 0.520), @(0.360, 0.520), @(0.500, 0.215),
            @(0.640, 0.800), @(0.780, 0.520), @(0.870, 0.520)
        )
    } else {
        @(
            @(0.265, 0.500), @(0.345, 0.500), @(0.395, 0.425), @(0.445, 0.575),
            @(0.510, 0.255), @(0.575, 0.735), @(0.635, 0.500), @(0.735, 0.500)
        )
    }
    $tp = New-Object 'System.Drawing.PointF[]' $trace.Count
    for ($i = 0; $i -lt $trace.Count; $i++) {
        $tp[$i] = New-Object System.Drawing.PointF(
            [single]($trace[$i][0] * $big), [single]($trace[$i][1] * $big))
    }

    # Glow: stacked translucent strokes approximate a blur. Cheap, and it is what
    # stops the trace looking pasted on top of the die.
    if ($detail) {
        for ($i = 6; $i -ge 1; $i--) {
            $glow = New-Object System.Drawing.Pen(
                [System.Drawing.Color]::FromArgb([int](26 / $i), 34, 211, 238),
                [single]($big * 0.022 * $i))
            $glow.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
            $glow.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
            $glow.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
            $g.DrawLines($glow, $tp)
            $glow.Dispose()
        }
    }

    $traceRect = New-Object System.Drawing.Rectangle(
        [int]($big*0.24), [int]($big*0.24), [int]($big*0.53), [int]($big*0.53))
    $traceBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $traceRect, $CyanLit, $Magenta, 20.0)
    $traceW = if ($tiny) { $big * 0.105 } else { $big * 0.055 }
    $tpen = New-Object System.Drawing.Pen($traceBrush, [single]$traceW)
    $tpen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
    $tpen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $tpen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $g.DrawLines($tpen, $tp)
    $tpen.Dispose(); $traceBrush.Dispose()

    # Live dot at the apex of the spike -- the one bright, fully saturated pixel
    # cluster, which is what the eye lands on first.
    if ($detail) {
        $dotR = [single]($big * 0.052)
        $dotX = [single]($big * 0.510)
        $dotY = [single]($big * 0.255)
        $halo = New-Object System.Drawing.SolidBrush(
            [System.Drawing.Color]::FromArgb(70, 125, 240, 255))
        $g.FillEllipse($halo, $dotX - $dotR*1.9, $dotY - $dotR*1.9, $dotR*3.8, $dotR*3.8)
        $halo.Dispose()
        $dot = New-Object System.Drawing.SolidBrush(
            [System.Drawing.Color]::FromArgb(255, 240, 253, 255))
        $g.FillEllipse($dot, $dotX - $dotR, $dotY - $dotR, $dotR*2, $dotR*2)
        $dot.Dispose()
    }

    # ---- tile edge ------------------------------------------------------------
    $edge = New-Object System.Drawing.Pen(
        [System.Drawing.Color]::FromArgb(70, 148, 233, 255), [single]($big * 0.016))
    $g.DrawPath($edge, $tile)
    $edge.Dispose()

    $die.Dispose(); $bg.Dispose(); $tile.Dispose(); $g.Dispose()

    # ---- downscale to the target size ----------------------------------------
    $out = New-Object System.Drawing.Bitmap($px, $px, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $og = [System.Drawing.Graphics]::FromImage($out)
    $og.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $og.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $og.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $og.DrawImage($bmp, (New-Object System.Drawing.Rectangle(0, 0, $px, $px)))
    $og.Dispose(); $bmp.Dispose()
    return $out
}

$frames = @()
foreach ($px in $Sizes) {
    $bmp = New-Frame $px
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $frames += [pscustomobject]@{ Size = $px; Bytes = $ms.ToArray() }
    $ms.Dispose(); $bmp.Dispose()
}

# --- assemble the ICO container by hand (no .NET API writes multi-frame ICOs) ---
$fs = [System.IO.File]::Create($OutFile)
$bw = New-Object System.IO.BinaryWriter($fs)

$bw.Write([UInt16]0)               # reserved
$bw.Write([UInt16]1)               # type 1 = icon
$bw.Write([UInt16]$frames.Count)

$offset = 6 + (16 * $frames.Count)
foreach ($f in $frames) {
    $dim = if ($f.Size -ge 256) { 0 } else { $f.Size }   # 0 encodes 256
    $bw.Write([Byte]$dim)
    $bw.Write([Byte]$dim)
    $bw.Write([Byte]0)             # palette size (0 = truecolour)
    $bw.Write([Byte]0)             # reserved
    $bw.Write([UInt16]1)           # colour planes
    $bw.Write([UInt16]32)          # bits per pixel
    $bw.Write([UInt32]$f.Bytes.Length)
    $bw.Write([UInt32]$offset)
    $offset += $f.Bytes.Length
}
foreach ($f in $frames) { $bw.Write($f.Bytes) }

$bw.Flush(); $bw.Dispose(); $fs.Dispose()

$sz = (Get-Item $OutFile).Length
Write-Host ("wrote {0} ({1:N0} bytes, sizes: {2})" -f $OutFile, $sz, ($Sizes -join ", "))
