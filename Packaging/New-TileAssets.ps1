# Rebuild the Windows 10 Start assets from the app icon on Windows.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$assets = Join-Path $PSScriptRoot '..\App\Assets'
$logo = [Drawing.Bitmap]::FromFile((Join-Path $assets 'Logo.png'))
try {
    # Map the original icon's near-black background to the tile's solid black.
    # Preserve the white point and the colored edges of the music note.
    $base = $logo.GetPixel(1, [int]($logo.Height / 2))
    $matrix = [Drawing.Imaging.ColorMatrix]::new()
    $matrix.Matrix00 = 255 / (255 - $base.R)
    $matrix.Matrix11 = 255 / (255 - $base.G)
    $matrix.Matrix22 = 255 / (255 - $base.B)
    $matrix.Matrix40 = 1 - $matrix.Matrix00
    $matrix.Matrix41 = 1 - $matrix.Matrix11
    $matrix.Matrix42 = 1 - $matrix.Matrix22
    $attributes = [Drawing.Imaging.ImageAttributes]::new()
    $attributes.SetColorMatrix($matrix)
    $family = [Drawing.FontFamily]::new('Microsoft YaHei UI')

    function Write-StartTile([int]$width, [int]$height) {
        $tile = [Drawing.Bitmap]::new($width, $height, [Drawing.Imaging.PixelFormat]::Format24bppRgb)
        $g = [Drawing.Graphics]::FromImage($tile)
        $word = [Drawing.Drawing2D.GraphicsPath]::new()
        try {
            $g.Clear([Drawing.Color]::Black)
            $g.InterpolationMode = 'HighQualityBicubic'
            $g.SmoothingMode = 'AntiAlias'
            $g.PixelOffsetMode = 'HighQuality'
            $size = [int]($height * .72)
            $x = [int](($width - $size) / 2)
            if ($width -gt $height) {
                $word.AddString('抖音', $family, [int][Drawing.FontStyle]::Bold, 59,
                    [Drawing.PointF]::Empty, [Drawing.StringFormat]::GenericTypographic)
                $bounds = $word.GetBounds()
                $noteWidth = $size * .68
                $x = [int](($width - $size - 18 - $bounds.Width) / 2)
                $g.TranslateTransform($x + ($size + $noteWidth) / 2 + 18 - $bounds.X,
                    ($height - $bounds.Height) / 2 - $bounds.Y)
                $g.FillPath([Drawing.Brushes]::White, $word)
                $g.ResetTransform()
            }
            $dest = [Drawing.Rectangle]::new($x, [int](($height-$size)/2), $size, $size)
            $g.DrawImage($logo, $dest, 0, 0, $logo.Width, $logo.Height, [Drawing.GraphicsUnit]::Pixel, $attributes)
            $tile.Save((Join-Path $assets "Tile$($width)x$height.png"), [Drawing.Imaging.ImageFormat]::Png)
        } finally {
            $word.Dispose()
            $g.Dispose()
            $tile.Dispose()
        }
    }

    foreach ($side in 70, 71, 150, 310) { Write-StartTile $side $side }
    Write-StartTile 310 150
} finally {
    if ($family) { $family.Dispose() }
    if ($attributes) { $attributes.Dispose() }
    $logo.Dispose()
}
