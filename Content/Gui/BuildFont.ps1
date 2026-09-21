param([string]$Text = '地形轮廓原始编号 · 调试')

# Bake UI glyphs on Windows. The game ships only the resulting atlas and BMFont metadata.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$chars = @((32..126 | ForEach-Object { [char]$_ }) + $Text.ToCharArray() | Sort-Object -Unique)
$cell = 32
$width = 512
$height = [int]([Math]::Ceiling($chars.Count / 16.0) * $cell)
$bitmap = [System.Drawing.Bitmap]::new($width, $height)
$graphics = [System.Drawing.Graphics]::FromImage($bitmap)
$font = [System.Drawing.Font]::new('Microsoft YaHei', 14, [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Pixel)
$format = [System.Drawing.StringFormat]::GenericTypographic.Clone()
$format.FormatFlags = $format.FormatFlags -bor [System.Drawing.StringFormatFlags]::MeasureTrailingSpaces
try {
    $graphics.Clear([System.Drawing.Color]::Transparent)
    $graphics.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit
    $lines = [System.Collections.Generic.List[string]]::new()
    $lineHeight = [int][Math]::Ceiling($font.GetHeight($graphics))
    $baseline = [int][Math]::Ceiling($font.Size * $font.FontFamily.GetCellAscent($font.Style) / $font.FontFamily.GetEmHeight($font.Style))
    $lines.Add('info face="Microsoft YaHei" size=14 bold=0 italic=0 charset="" unicode=1 stretchH=100 smooth=1 aa=1 padding=0,0,0,0 spacing=0,0')
    $lines.Add("common lineHeight=$lineHeight base=$baseline scaleW=$width scaleH=$height pages=1 packed=0")
    $lines.Add('page id=0 file="font.png"')
    $lines.Add("chars count=$($chars.Count)")
    for ($i = 0; $i -lt $chars.Count; $i++) {
        $x = ($i % 16) * $cell
        $y = [int][Math]::Floor($i / 16.0) * $cell
        $glyph = [string]$chars[$i]
        $advance = [int][Math]::Ceiling($graphics.MeasureString($glyph, $font, 1000, $format).Width)
        $graphics.DrawString($glyph, $font, [System.Drawing.Brushes]::White, [single]($x + 2), [single]$y, $format)
        # Gum measures the last glyph by its pixel bounds, not its advance.
        # Exclude transparent cell padding while preserving the glyph's origin.
        $left = $top = $cell
        $right = $bottom = -1
        for ($py = 0; $py -lt $cell; $py++) {
            for ($px = 0; $px -lt $cell; $px++) {
                if ($bitmap.GetPixel($x + $px, $y + $py).A -eq 0) { continue }
                $left = [Math]::Min($left, $px)
                $top = [Math]::Min($top, $py)
                $right = [Math]::Max($right, $px)
                $bottom = [Math]::Max($bottom, $py)
            }
        }
        if ($right -lt 0) {
            $lines.Add("char id=$([int][char]$chars[$i]) x=$x y=$y width=0 height=0 xoffset=0 yoffset=0 xadvance=$advance page=0 chnl=15")
        }
        else {
            $lines.Add("char id=$([int][char]$chars[$i]) x=$($x + $left) y=$($y + $top) width=$($right - $left + 1) height=$($bottom - $top + 1) xoffset=$($left - 2) yoffset=$top xadvance=$advance page=0 chnl=15")
        }
    }
    $bitmap.Save((Join-Path $PSScriptRoot 'font.png'), [System.Drawing.Imaging.ImageFormat]::Png)
    [System.IO.File]::WriteAllLines((Join-Path $PSScriptRoot 'font.fnt'), $lines)
}
finally {
    $format.Dispose()
    $font.Dispose()
    $graphics.Dispose()
    $bitmap.Dispose()
}
