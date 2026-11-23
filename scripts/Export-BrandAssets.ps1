#requires -Version 7.4
# Run on Windows: pwsh -STA -File scripts/Export-BrandAssets.ps1
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, WindowsBase
$directory = Join-Path (Split-Path $PSScriptRoot) 'assets/branding'
$svg = [xml](Get-Content -LiteralPath (Join-Path $directory 'BetterMoldSign.svg') -Raw)
$ns = [Xml.XmlNamespaceManager]::new($svg.NameTable)
$ns.AddNamespace('s', 'http://www.w3.org/2000/svg')

function Render-Png([int] $Size) {
    $visual = [Windows.Media.DrawingVisual]::new()
    $drawing = $visual.RenderOpen()
    try {
        $drawing.PushTransform([Windows.Media.ScaleTransform]::new($Size / 256.0, $Size / 256.0))
        foreach ($path in $svg.SelectNodes('//s:path', $ns)) {
            $geometry = [Windows.Media.PathGeometry]::CreateFromGeometry([Windows.Media.Geometry]::Parse($path.d))
            if ($path.GetAttribute('fill-rule') -eq 'evenodd') { $geometry.FillRule = 'EvenOdd' }
            $brush = [Windows.Media.BrushConverter]::new().ConvertFromInvariantString($path.fill)
            $pen = $null
            if ($path.HasAttribute('stroke')) {
                $stroke = [Windows.Media.BrushConverter]::new().ConvertFromInvariantString($path.stroke)
                $pen = [Windows.Media.Pen]::new($stroke, [double]$path.GetAttribute('stroke-width'))
                $pen.LineJoin = 'Round'
            }
            $drawing.DrawGeometry($brush, $pen, $geometry)
        }
        $drawing.Pop()
    } finally { $drawing.Close() }
    $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new($Size, $Size, 96, 96, [Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $stream = [IO.MemoryStream]::new()
    try { $encoder.Save($stream); return ,$stream.ToArray() }
    finally { $stream.Dispose() }
}

[IO.File]::WriteAllBytes((Join-Path $directory 'BetterMoldSign.png'), (Render-Png 512))
$sizes = @(16, 20, 24, 32, 40, 48, 64, 128, 256)
$frames = @($sizes | ForEach-Object { ,(Render-Png $_) })
$file = [IO.File]::Create((Join-Path $directory 'BetterMoldSign.ico'))
$writer = [IO.BinaryWriter]::new($file)
try {
    $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($index = 0; $index -lt $sizes.Count; $index++) {
        $dimension = [byte]($sizes[$index] % 256)
        $writer.Write($dimension); $writer.Write($dimension)
        $writer.Write([byte]0); $writer.Write([byte]0)
        $writer.Write([uint16]1); $writer.Write([uint16]32)
        $writer.Write([uint32]$frames[$index].Length); $writer.Write([uint32]$offset)
        $offset += $frames[$index].Length
    }
    foreach ($frame in $frames) { $writer.Write([byte[]]$frame) }
} finally { $writer.Dispose() }
Write-Host 'Exported SVG artwork to PNG and multi-resolution ICO.'
