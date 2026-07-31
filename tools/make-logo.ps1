# Builds the product avatar: a rounded-square crop of the artwork, on transparent background.
# Same framing as the .ico, so the taskbar icon and the in-app mark match.
param(
    [string]$Source = "$PSScriptRoot\..\src\AxelCleaner\Assets\background.jpg",
    [int]$Size = 256
)

Add-Type -AssemblyName System.Drawing

$targets = @(
    "$PSScriptRoot\..\src\AxelCleaner\Assets\logo.png",
    "$PSScriptRoot\..\web\assets\logo.png",
    "$PSScriptRoot\..\docs\logo.png"
)

$src = [System.Drawing.Image]::FromFile((Resolve-Path $Source).Path)

# Square crop from the top of the artwork — that is where the face is.
$side = [Math]::Min($src.Width, $src.Height)
$cropX = [int](($src.Width - $side) / 2)
$rect = New-Object System.Drawing.Rectangle $cropX, 0, $side, $side

$bmp = New-Object System.Drawing.Bitmap $Size, $Size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality

$r = [int]($Size * 0.22)
$path = New-Object System.Drawing.Drawing2D.GraphicsPath
$path.AddArc(0, 0, $r * 2, $r * 2, 180, 90)
$path.AddArc($Size - $r * 2, 0, $r * 2, $r * 2, 270, 90)
$path.AddArc($Size - $r * 2, $Size - $r * 2, $r * 2, $r * 2, 0, 90)
$path.AddArc(0, $Size - $r * 2, $r * 2, $r * 2, 90, 90)
$path.CloseFigure()
$g.SetClip($path)

$g.DrawImage($src, (New-Object System.Drawing.Rectangle 0, 0, $Size, $Size), $rect, [System.Drawing.GraphicsUnit]::Pixel)
$g.Dispose()
$path.Dispose()
$src.Dispose()

foreach ($t in $targets) {
    $dir = Split-Path $t -Parent
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    $bmp.Save($t, [System.Drawing.Imaging.ImageFormat]::Png)
    Write-Host ("logo -> {0}" -f (Resolve-Path $t).Path)
}

$bmp.Dispose()
