# Generates Assets\going-dark.ico - a dark disc with an accent power glyph.
# Run once; the .ico is committed so a normal build does not need it.
Add-Type -AssemblyName System.Drawing

$outDir = Join-Path $PSScriptRoot '..\Assets'
$null = New-Item -ItemType Directory -Force -Path $outDir
$icoPath = Join-Path $outDir 'going-dark.ico'

$sizes = @(16, 24, 32, 48, 64, 128, 256)
$pngs = @()

foreach ($size in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap -ArgumentList $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)

    $s = [single]$size
    $pad = [single]($s * 0.06)
    $discX = $pad
    $discY = $pad
    $discW = [single]($s - ($pad * 2))
    $discH = $discW

    $body = New-Object System.Drawing.SolidBrush -ArgumentList ([System.Drawing.Color]::FromArgb(255, 6, 10, 13))
    $g.FillEllipse($body, $discX, $discY, $discW, $discH)

    # accent ring
    $ringWidth = [single][Math]::Max(1.0, $s * 0.055)
    $inset = [single]($ringWidth / 2.0)
    $ringPen = New-Object System.Drawing.Pen -ArgumentList ([System.Drawing.Color]::FromArgb(255, 0, 255, 156)), $ringWidth
    $g.DrawEllipse($ringPen, [single]($discX + $inset), [single]($discY + $inset),
        [single]($discW - ($inset * 2)), [single]($discH - ($inset * 2)))

    # power glyph: broken arc + stem
    $glyphPad = [single]($s * 0.30)
    $glyphSize = [single]($s - ($glyphPad * 2))
    if ($glyphSize -gt 2) {
        $glyphWidth = [single][Math]::Max(1.0, $s * 0.085)
        $glyphPen = New-Object System.Drawing.Pen -ArgumentList ([System.Drawing.Color]::FromArgb(255, 0, 255, 156)), $glyphWidth
        $glyphPen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
        $glyphPen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
        $g.DrawArc($glyphPen, $glyphPad, $glyphPad, $glyphSize, $glyphSize, -60, 300)
        $cx = [single]($s / 2.0)
        $g.DrawLine($glyphPen, $cx, [single]($s * 0.20), $cx, [single]($s * 0.48))
        $glyphPen.Dispose()
    }

    # Sizes the tray and window chrome ask for are stored as classic DIB entries, because
    # System.Drawing.Icon cannot decode PNG-compressed entries. Only the 256 px entry - which
    # just Explorer uses - is PNG, to keep the file from ballooning by a quarter of a megabyte.
    if ($size -ge 256) {
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $pngs += , $ms.ToArray()
        $ms.Dispose(); $g.Dispose(); $bmp.Dispose(); $body.Dispose(); $ringPen.Dispose()
        continue
    }

    $rect = New-Object System.Drawing.Rectangle -ArgumentList 0, 0, $size, $size
    $data = $bmp.LockBits($rect, [System.Drawing.Imaging.ImageLockMode]::ReadOnly,
        [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $stride = $data.Stride
    $pixels = New-Object byte[] ($stride * $size)
    [System.Runtime.InteropServices.Marshal]::Copy($data.Scan0, $pixels, 0, $pixels.Length)
    $bmp.UnlockBits($data)

    $maskStride = [int](([int](($size + 31) / 32)) * 4)
    $entry = New-Object System.IO.MemoryStream
    $ew = New-Object System.IO.BinaryWriter($entry)
    $ew.Write([UInt32]40)                       # biSize
    $ew.Write([Int32]$size)                     # biWidth
    $ew.Write([Int32]($size * 2))               # biHeight = XOR + AND
    $ew.Write([UInt16]1)                        # biPlanes
    $ew.Write([UInt16]32)                       # biBitCount
    $ew.Write([UInt32]0)                        # BI_RGB
    $ew.Write([UInt32]($size * $size * 4 + $maskStride * $size))
    $ew.Write([Int32]0); $ew.Write([Int32]0)    # pels per metre
    $ew.Write([UInt32]0); $ew.Write([UInt32]0)  # colours used / important

    for ($row = $size - 1; $row -ge 0; $row--) {
        $ew.Write($pixels, $row * $stride, $size * 4)
    }
    $ew.Write((New-Object byte[] ($maskStride * $size)))
    $ew.Flush()
    $pngs += , $entry.ToArray()

    $ew.Dispose(); $entry.Dispose()
    $g.Dispose(); $bmp.Dispose(); $body.Dispose(); $ringPen.Dispose()
}

# ICO container with PNG-compressed entries (supported from Windows Vista onwards)
$fs = [System.IO.File]::Create($icoPath)
$bw = New-Object System.IO.BinaryWriter($fs)
$bw.Write([UInt16]0)                 # reserved
$bw.Write([UInt16]1)                 # type: icon
$bw.Write([UInt16]$sizes.Count)

$offset = 6 + (16 * $sizes.Count)
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = $sizes[$i]
    if ($dim -ge 256) { $dimByte = 0 } else { $dimByte = $dim }
    $bw.Write([Byte]$dimByte)
    $bw.Write([Byte]$dimByte)
    $bw.Write([Byte]0)               # palette
    $bw.Write([Byte]0)               # reserved
    $bw.Write([UInt16]1)             # colour planes
    $bw.Write([UInt16]32)            # bits per pixel
    $bw.Write([UInt32]$pngs[$i].Length)
    $bw.Write([UInt32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($png in $pngs) { $bw.Write($png) }
$bw.Flush(); $bw.Close(); $fs.Close()

Write-Output "wrote $icoPath ($((Get-Item $icoPath).Length) bytes)"
