# Draws rewind.ico: a pixel rewind symbol with a violet block shadow. Run again after changing the drawing.
Add-Type -AssemblyName System.Drawing
$sizes = 16, 20, 24, 32, 48, 64, 128, 256
$images = foreach ($size in $sizes) {
    $bitmap = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bitmap)
    $g.Clear([System.Drawing.Color]::FromArgb(255, 10, 10, 11))
    # Whole pixels per cell, so the edges stay sharp at every size.
    $cell = [int][Math]::Max(1, [Math]::Round($size / 15.0))
    $left = [int][Math]::Floor(($size - 10 * $cell) / 2)
    $top = [int][Math]::Floor(($size - 10 * $cell) / 2)
    $violet = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 181, 155, 255))
    $white = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 244, 244, 245))
    # Two triangles pointing left, first their shadow one cell below.
    foreach ($layer in @(@($violet, 1), @($white, 0))) {
        for ($column = 0; $column -lt 10; $column++) {
            $half = $column % 5
            $g.FillRectangle($layer[0], $left + $column * $cell, $top + (4 - $half + $layer[1]) * $cell, $cell, (2 * $half + 1) * $cell)
        }
    }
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
