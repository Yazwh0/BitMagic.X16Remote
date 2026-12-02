# Makes icon.png (the extension's and the NuGet packages'): BitMagic's butterfly with "Remote" on it, as the
# BASIC extension's has "BASIC". Needs Windows (System.Drawing) and a BitMagic checkout next to this repo.
#   pwsh vscode/scripts/make-icon.ps1
Add-Type -AssemblyName System.Drawing

$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$butterfly = [System.Drawing.Image]::FromFile((Join-Path $root '..\BitMagic\BitMagic.VSC\Bitmagic.VscExtension\package\butterfly.png'))
$bmp = New-Object System.Drawing.Bitmap 128, 128, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = 'AntiAlias'
$g.InterpolationMode = 'HighQualityBicubic'
$g.DrawImage($butterfly, 0, 0, 128, 128)

# white Arial Black with a black outline, on the same baseline as the BASIC icon's (its text is Arial Black 30);
# "Remote" is longer than "BASIC", so it's the largest size up to 30 that fits the width the way Oscar64's does
$font = New-Object System.Drawing.FontFamily 'Arial Black'
for ($size = 30.0; $size -gt 10; $size -= 0.5) {
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddString('Remote', $font, [int][System.Drawing.FontStyle]::Regular, $size, (New-Object System.Drawing.PointF 0, 0), [System.Drawing.StringFormat]::GenericTypographic)
    $bounds = $path.GetBounds()
    if ($bounds.Width -le 118) { break }
}
Write-Output "Text size $size, $([int]$bounds.Width) wide"
$move = New-Object System.Drawing.Drawing2D.Matrix
$move.Translate(64 - $bounds.X - $bounds.Width / 2, 123 - $bounds.Bottom)
$path.Transform($move)
$pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::Black), 4
$pen.LineJoin = 'Round'
$g.DrawPath($pen, $path)
$g.FillPath([System.Drawing.Brushes]::White, $path)

foreach ($file in @((Join-Path $root 'icon.png'), (Join-Path $root 'vscode\icon.png'))) {
    $bmp.Save($file, [System.Drawing.Imaging.ImageFormat]::Png)
    Write-Output "Wrote $file"
}
$g.Dispose(); $bmp.Dispose(); $butterfly.Dispose()
