# Rebuild the Windows icon from the same geometry as hantek.svg.
Add-Type -AssemblyName System.Drawing
$iconSizes = @(16,20,24,32,40,48,64,128,256)
$iconFrames = @()
foreach ($iconSize in $iconSizes) {
    $canvas = [Drawing.Bitmap]::new(1024,1024)
    $graphics = [Drawing.Graphics]::FromImage($canvas)
    $graphics.Clear([Drawing.Color]::Transparent)
    $graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $graphics.ScaleTransform(4,4)
    function RoundedPath([single]$x,[single]$y,[single]$width,[single]$height,[single]$radius) {
        $path = [Drawing.Drawing2D.GraphicsPath]::new()
        $diameter = 2*$radius
        $path.AddArc($x,$y,$diameter,$diameter,180,90)
        $path.AddArc($x+$width-$diameter,$y,$diameter,$diameter,270,90)
        $path.AddArc($x+$width-$diameter,$y+$height-$diameter,$diameter,$diameter,0,90)
        $path.AddArc($x,$y+$height-$diameter,$diameter,$diameter,90,90)
        $path.CloseFigure()
        return ,$path
    }
    $panel = RoundedPath 12 12 232 232 48
    $brush = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#101c2c'))
    $graphics.FillPath($brush,$panel)
    $border = RoundedPath 17 17 222 222 43
    $edge = [Drawing.Pen]::new([Drawing.ColorTranslator]::FromHtml('#2b6880'),10)
    $graphics.DrawPath($edge,$border)
    $grid = [Drawing.Pen]::new([Drawing.ColorTranslator]::FromHtml('#20394a'),3)
    if ($iconSize -gt 24) {
        foreach($x in @(80,128,176)) { $graphics.DrawLine($grid,$x,52,$x,204) }
        foreach($y in @(80,128,176)) { $graphics.DrawLine($grid,48,$y,208,$y) }
    }
    $trace = [Drawing.Drawing2D.GraphicsPath]::new()
    $points = [Drawing.PointF[]]@([Drawing.PointF]::new(45,144),[Drawing.PointF]::new(84,144),[Drawing.PointF]::new(84,77),[Drawing.PointF]::new(153,77),[Drawing.PointF]::new(153,144),[Drawing.PointF]::new(211,144))
    $trace.AddLines($points)
    $yellow = [Drawing.Pen]::new([Drawing.ColorTranslator]::FromHtml('#ffd34e'),17)
    $yellow.StartCap = $yellow.EndCap = [Drawing.Drawing2D.LineCap]::Round
    $yellow.LineJoin = [Drawing.Drawing2D.LineJoin]::Round
    $graphics.DrawPath($yellow,$trace)
    $sine = [Drawing.Drawing2D.GraphicsPath]::new()
    $sine.AddBezier(45,186,66,186,70,172,91,172)
    $sine.AddBezier(91,172,112,172,118,194,139,194)
    $sine.AddBezier(139,194,160,194,168,176,189,176)
    $sine.AddLine(189,176,211,176)
    $cyan = [Drawing.Pen]::new([Drawing.ColorTranslator]::FromHtml('#47d7eb'),10)
    $cyan.StartCap = $cyan.EndCap = [Drawing.Drawing2D.LineCap]::Round
    $graphics.DrawPath($cyan,$sine)
    $output = [Drawing.Bitmap]::new($iconSize,$iconSize)
    $downsample = [Drawing.Graphics]::FromImage($output)
    $downsample.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $downsample.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $downsample.DrawImage($canvas,[Drawing.Rectangle]::new(0,0,$iconSize,$iconSize))
    $stream = [IO.MemoryStream]::new()
    $output.Save($stream,[Drawing.Imaging.ImageFormat]::Png)
    $iconFrames += ,$stream.ToArray()
    if ($iconSize -eq 256) { $output.Save((Join-Path $PSScriptRoot 'hantek.png'),[Drawing.Imaging.ImageFormat]::Png) }
    foreach($item in @($panel,$border,$brush,$edge,$grid,$trace,$yellow,$sine,$cyan,$downsample,$output,$graphics,$canvas,$stream)) { $item.Dispose() }
}
$file = [IO.File]::Create((Join-Path $PSScriptRoot 'hantek.ico'))
$writer = [IO.BinaryWriter]::new($file)
try {
    $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$iconSizes.Count)
    $offset = 6 + 16*$iconSizes.Count
    for ($i=0;$i -lt $iconSizes.Count;$i++) {
        $dimension = if ($iconSizes[$i] -eq 256) { 0 } else { $iconSizes[$i] }
        $writer.Write([byte]$dimension); $writer.Write([byte]$dimension)
        $writer.Write([byte]0); $writer.Write([byte]0)
        $writer.Write([uint16]1); $writer.Write([uint16]32)
        $writer.Write([uint32]$iconFrames[$i].Length); $writer.Write([uint32]$offset)
        $offset += $iconFrames[$i].Length
    }
    foreach ($frame in $iconFrames) { $writer.Write([byte[]]$frame) }
} finally { $writer.Dispose(); $file.Dispose() }
Write-Output 'Created hantek.ico (16–256 px), hantek.png (256 px).'
