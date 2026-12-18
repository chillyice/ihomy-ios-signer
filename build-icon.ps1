# Rebuild the multi-resolution Windows icon from the original transparent PNG.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore
$source = Join-Path $PSScriptRoot 'assets\signer.png'
$target = Join-Path $PSScriptRoot 'assets\signer.ico'
$sizes = 16,20,24,32,40,48,64,80,96,128,256
$frames = foreach ($size in $sizes) {
    $image = [Windows.Media.Imaging.BitmapImage]::new()
    $image.BeginInit()
    $image.CacheOption = [Windows.Media.Imaging.BitmapCacheOption]::OnLoad
    $image.UriSource = [Uri]::new($source)
    $image.DecodePixelWidth = $size
    $image.EndInit()
    if ($image.PixelWidth -ne $size -or $image.PixelHeight -ne $size) { throw "Expected a square app icon." }
    $png = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $png.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($image))
    $buffer = [IO.MemoryStream]::new()
    try {
        $png.Save($buffer)
        [PSCustomObject]@{ Size = $size; Bytes = $buffer.ToArray() }
    } finally { $buffer.Dispose() }
}

# ICONDIR plus one ICONDIRENTRY per frame. A zero width or height represents 256.
$output = [IO.MemoryStream]::new()
$writer = [IO.BinaryWriter]::new($output)
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$frames.Count)
    $offset = 6 + 16 * $frames.Count
    foreach ($frame in $frames) {
        $side = [byte]($frame.Size % 256)
        $writer.Write([byte[]]@($side,$side,0,0))
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$frame.Bytes.Length)
        $writer.Write([uint32]$offset)
        $offset += $frame.Bytes.Length
    }
    foreach ($frame in $frames) { $writer.Write([byte[]]$frame.Bytes) }
    $writer.Flush()
    [IO.File]::WriteAllBytes($target, $output.ToArray())
} finally {
    $writer.Dispose()
    $output.Dispose()
}
Write-Output ("{0} ({1} px)" -f $target, ($sizes -join ', '))
