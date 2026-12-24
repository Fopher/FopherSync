# Generate-AppIcon.ps1 - builds the FopherSync application icon from the source
# artwork. Plan L7: extracted verbatim from the inline PowerShell that used to
# live inside FopherSync.Wpf.csproj (PrepareAppIcon target).
#
# What it does:
#   1. Finds the source JPEG (prefers <ProjectDir>\Assets\app_icon.jpg, falls
#      back to the repo-root "FopherSync Icon.jpg").
#   2. Converts the near-white background to transparency with a soft edge.
#   3. Writes <ProjectDir>\Assets\app_icon.png (256px) and a multi-size
#      <ProjectDir>\Assets\app.ico (256, 128, 64, 48, 32, 16).
#   4. Best effort: refreshes FopherSync .lnk shortcuts (desktops + Start Menu)
#      and broadcasts SHChangeNotify so Explorer picks up the new icon.
#
# The MSBuild target invokes this automatically on every build and publish.
# Manual run:
#   powershell -NoProfile -ExecutionPolicy Bypass -File Generate-AppIcon.ps1 -ProjectDir C:\path\to\src\FopherSync.Wpf
#
# Exits 0 (no error) when no source artwork exists.

param(
    [Parameter(Mandatory = $true)]
    [string]$ProjectDir
)

$assetsDir = Join-Path $ProjectDir 'Assets'
$icoPath = Join-Path $assetsDir 'app.ico'
$pngPath = Join-Path $assetsDir 'app_icon.png'

# Source artwork: the MSBuild target copies the repo-root JPEG into Assets
# first; fall back to the repo-root file directly (two levels up from the Wpf
# project directory).
$src = Join-Path $assetsDir 'app_icon.jpg'
if (-not (Test-Path $src)) {
    $repoRoot = Split-Path (Split-Path $ProjectDir -Parent) -Parent
    $fallback = Join-Path $repoRoot 'FopherSync Icon.jpg'
    if (Test-Path $fallback) { $src = $fallback }
}
if (-not (Test-Path $src)) { exit 0 }

Add-Type -AssemblyName System.Drawing

$b = [System.Drawing.Bitmap]::FromFile($src)
try {
    $w = $b.Width
    $h = $b.Height

    # --- Step 1: near-white background to transparency -----------------------
    $raw = New-Object System.Drawing.Bitmap($w, $h, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $rect = New-Object System.Drawing.Rectangle(0, 0, $w, $h)
    $bdSrc = $b.LockBits($rect, [System.Drawing.Imaging.ImageLockMode]::ReadOnly, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $bdDst = $raw.LockBits($rect, [System.Drawing.Imaging.ImageLockMode]::WriteOnly, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)

    $byteCount = [Math]::Abs($bdSrc.Stride) * $h
    $sBytes = New-Object byte[] $byteCount
    $dBytes = New-Object byte[] $byteCount
    [System.Runtime.InteropServices.Marshal]::Copy($bdSrc.Scan0, $sBytes, 0, $byteCount)

    for ($y = 0; $y -lt $h; $y++) {
        $row = $y * $bdSrc.Stride
        for ($x = 0; $x -lt $w; $x++) {
            $i = $row + ($x * 4)
            $bb = [int]$sBytes[$i]
            $bg = [int]$sBytes[$i + 1]
            $br = [int]$sBytes[$i + 2]
            $minC = [Math]::Min($br, [Math]::Min($bg, $bb))
            $dist = 255 - $minC
            if ($dist -le 12) {
                # Near-white: fully transparent.
                $dBytes[$i] = 0
                $dBytes[$i + 1] = 0
                $dBytes[$i + 2] = 0
                $dBytes[$i + 3] = 0
            }
            else {
                # Soft edge: fade alpha in across dist 10..205, then un-multiply
                # each channel against white so anti-aliased edges stay clean.
                $aF = [Math]::Max(0.0, [Math]::Min(1.0, ($dist - 10.0) / 195.0))
                $dBytes[$i + 3] = [byte][int]($aF * 255.0)
                $dBytes[$i + 2] = [byte][Math]::Max(0, [Math]::Min(255, [int](($br - 255.0 * (1.0 - $aF)) / $aF)))
                $dBytes[$i + 1] = [byte][Math]::Max(0, [Math]::Min(255, [int](($bg - 255.0 * (1.0 - $aF)) / $aF)))
                $dBytes[$i] = [byte][Math]::Max(0, [Math]::Min(255, [int](($bb - 255.0 * (1.0 - $aF)) / $aF)))
            }
        }
    }

    [System.Runtime.InteropServices.Marshal]::Copy($dBytes, 0, $bdDst.Scan0, $byteCount)
    $b.UnlockBits($bdSrc)
    $raw.UnlockBits($bdDst)
    $b.Dispose()

    # --- Step 2: render the square icon sizes --------------------------------
    $maxDim = [Math]::Max($w, $h)
    $sizes = @(256, 128, 64, 48, 32, 16)
    $frames = @()
    foreach ($sz in $sizes) {
        $sq = New-Object System.Drawing.Bitmap($sz, $sz, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $g = [System.Drawing.Graphics]::FromImage($sq)
        $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
        $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
        $g.CompositingMode = [System.Drawing.Drawing2D.CompositingMode]::SourceCopy
        $scale = $sz * 1.0 / $maxDim
        $dw = [int]($w * $scale)
        $dh = [int]($h * $scale)
        $dx = [int](($sz - $dw) / 2)
        $dy = [int](($sz - $dh) / 2)
        $g.DrawImage($raw, $dx, $dy, $dw, $dh)
        $g.Dispose()

        $ms = New-Object System.IO.MemoryStream
        $sq.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        if ($sz -eq 256) {
            $sq.Save($pngPath, [System.Drawing.Imaging.ImageFormat]::Png)
        }
        $sq.Dispose()
        $frames += ,@($sz, $ms.ToArray())
        $ms.Dispose()
    }
    $raw.Dispose()

    # --- Step 3: write the multi-size .ico container --------------------------
    $bw = New-Object System.IO.BinaryWriter([System.IO.File]::Create($icoPath))
    $bw.Write([UInt16]0)                 # reserved
    $bw.Write([UInt16]1)                 # type: icon
    $bw.Write([UInt16]$frames.Count)     # image count
    $curOff = 6 + (16 * $frames.Count)
    foreach ($fr in $frames) {
        $dimByte = if ($fr[0] -eq 256) { [byte]0 } else { [byte]$fr[0] }
        $bw.Write($dimByte)              # width (0 means 256)
        $bw.Write($dimByte)              # height
        $bw.Write([byte]0)               # color count
        $bw.Write([byte]0)               # reserved
        $bw.Write([UInt16]1)             # planes
        $bw.Write([UInt16]32)            # bits per pixel
        $bw.Write([UInt32]$fr[1].Length) # image data size
        $bw.Write([UInt32]$curOff)       # image data offset
        $curOff += $fr[1].Length
    }
    foreach ($fr in $frames) {
        $bw.Write($fr[1])
    }
    $bw.Close()

    # --- Step 4: best-effort shortcut refresh + Explorer notify ---------------
    try {
        $sh = New-Object -ComObject WScript.Shell
        @([Environment]::GetFolderPath('Desktop'),
          [Environment]::GetFolderPath('CommonDesktopDirectory'),
          [Environment]::GetFolderPath('Programs')) | ForEach-Object {
            if (Test-Path $_) {
                Get-ChildItem -Path $_ -Filter '*.lnk' | ForEach-Object {
                    try {
                        $sc = $sh.CreateShortcut($_.FullName)
                        if ($sc.TargetPath -like '*FopherSync*' -or $_.Name -like '*FopherSync*') {
                            $sc.Description = 'FopherSync'
                            $sc.IconLocation = "$icoPath,0"
                            $sc.Save()
                        }
                    }
                    catch { }
                }
            }
        }
        Add-Type -MemberDefinition '[DllImport("shell32.dll")] public static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);' -Name Win32Shell -Namespace Win32 -ErrorAction SilentlyContinue
        [Win32.Win32Shell]::SHChangeNotify(0x08000000, 0, [IntPtr]::Zero, [IntPtr]::Zero)
    }
    catch { }
}
finally {
    # $b.Dispose() is idempotent, so this is safe on both the success and
    # failure paths.
    $b.Dispose()
}