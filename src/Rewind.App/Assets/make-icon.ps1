# Draws rewind.ico: a clock face with an arrow going backwards. Run again after changing the drawing.
Add-Type -AssemblyName System.Drawing
$sizes = 16, 20, 24, 32, 48, 64, 128, 256
$images = foreach ($size in $sizes) {
    $bitmap = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bitmap)
    $g.SmoothingMode = 'AntiAlias'
    $g.ScaleTransform($size / 256.0, $size / 256.0)
    $g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 0, 103, 192))), 4, 4, 248, 248)
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), 20
    $pen.StartCap = 'Round'; $pen.EndCap = 'Round'
    # The ring stops short at the upper left, where the arrow head points anticlockwise.
    $g.DrawArc($pen, 52, 52, 152, 152, 250, 325)
    $head = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF 42, 76), (New-Object System.Drawing.PointF 106, 34), (New-Object System.Drawing.PointF 112, 100))
    $g.FillPolygon([System.Drawing.Brushes]::White, $head)
    $g.DrawLine($pen, 128, 92, 128, 130)
    $g.DrawLine($pen, 128, 130, 160, 150)
    $g.Dispose()
    $stream = New-Object System.IO.MemoryStream
    $bitmap.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
    $bitmap.Dispose()
    if ($size -eq 256) { [System.IO.File]::WriteAllBytes((Join-Path $PSScriptRoot 'rewind.png'), $stream.ToArray()) }
    , $stream.ToArray()
}
$out = New-Object System.IO.MemoryStream
$writer = New-Object System.IO.BinaryWriter $out
$writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $writer.Write([byte]($sizes[$i] % 256)); $writer.Write([byte]($sizes[$i] % 256)); $writer.Write([byte]0); $writer.Write([byte]0)
    $writer.Write([uint16]1); $writer.Write([uint16]32); $writer.Write([uint32]$images[$i].Length); $writer.Write([uint32]$offset)
    $offset += $images[$i].Length
}
foreach ($image in $images) { $writer.Write([byte[]]$image) }
[System.IO.File]::WriteAllBytes((Join-Path $PSScriptRoot 'rewind.ico'), $out.ToArray())
