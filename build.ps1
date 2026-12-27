# FopherSync Build & Publish Script

$ErrorActionPreference = "Stop"

# Anchor every relative path (including the -o dist publish) to this script's
# own folder so the script behaves identically no matter which directory
# invokes it.
Set-Location -LiteralPath $PSScriptRoot

Write-Host "==========================================" -ForegroundColor Cyan
Write-Host " Building FopherSync (.NET 8 WPF x64)" -ForegroundColor Cyan
Write-Host "==========================================" -ForegroundColor Cyan

# Native tools do not throw on non-zero exit codes, so every build/publish/
# test stage checks $LASTEXITCODE explicitly and stops before anything is
# published to dist or pointed at by the desktop shortcut.
function Test-StageResult {
    param([string]$Stage)
    if ($LASTEXITCODE -ne 0) {
        Write-Host "$Stage failed with exit code $LASTEXITCODE. Stopping; the desktop shortcut was NOT refreshed." -ForegroundColor Red
        exit $LASTEXITCODE
    }
}

# 1. Restore & Build Solution
Write-Host "`n[1/5] Building solution..." -ForegroundColor Yellow
dotnet build FopherSync.sln -c Release
Test-StageResult "Solution build"

# 2. Proof gate: the full test suite must pass before anything reaches the
#    desktop. A green build alone is not enough to refresh dist or the shortcut.
Write-Host "`n[2/5] Running proof gate (full test suite)..." -ForegroundColor Yellow
dotnet test FopherSync.sln -c Release --nologo
Test-StageResult "Proof gate tests"

# 3. Publish Self-Contained Desktop Application (installer source)
Write-Host "`n[3/5] Publishing self-contained win-x64 executable..." -ForegroundColor Yellow
dotnet publish src\FopherSync.Wpf\FopherSync.Wpf.csproj `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=false
Test-StageResult "Publish"

$publishDir = "src\FopherSync.Wpf\bin\Release\net8.0-windows\win-x64\publish"
$publishAssets = Join-Path $publishDir "Assets"
if (!(Test-Path $publishAssets)) { New-Item -ItemType Directory -Path $publishAssets -Force | Out-Null }
Copy-Item "src\FopherSync.Wpf\Assets\app.ico" -Destination "$publishAssets\app.ico" -Force
if (Test-Path "src\FopherSync.Wpf\Assets\app_icon.png") {
    Copy-Item "src\FopherSync.Wpf\Assets\app_icon.png" -Destination "$publishAssets\app_icon.png" -Force
}
# Copy EULA, License, and Uninstaller into publish folder
Copy-Item "packaging\eula.txt" -Destination "$publishDir\EULA.txt" -Force
Copy-Item "packaging\license.txt" -Destination "$publishDir\LICENSE.txt" -Force
Copy-Item "packaging\agreement.txt" -Destination "$publishDir\Agreement.txt" -Force
Copy-Item "packaging\Uninstall-FopherSync.ps1" -Destination "$publishDir\Uninstall-FopherSync.ps1" -Force
Copy-Item "packaging\Uninstall.bat" -Destination "$publishDir\Uninstall.bat" -Force
Write-Host "Published to: $publishDir (with Assets, EULA.txt, LICENSE.txt, Agreement.txt, and Uninstaller)" -ForegroundColor Green

# Refresh Windows Explorer icon cache
try {
    Add-Type -MemberDefinition '[DllImport("shell32.dll")] public static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);' -Name Win32Shell -Namespace Win32 -EA SilentlyContinue
    [Win32.Win32Shell]::SHChangeNotify(0x08000000, 0, [IntPtr]::Zero, [IntPtr]::Zero)
} catch {
    Write-Verbose "Explorer icon cache flush skipped: $_"
}

# 4. Refresh dist (single-file) and the desktop shortcut.
#    Only reached when the build and the full test suite passed above.
$running = Get-Process -Name FopherSync -ErrorAction SilentlyContinue
if ($running) {
    Write-Host "FopherSync is still running. Close it, then run this script again." -ForegroundColor Yellow
    Write-Host "dist\FopherSync.exe and the desktop shortcut were NOT touched." -ForegroundColor Yellow
    exit 1
}

Write-Host "`n[4/5] Publishing single-file build to dist and refreshing the desktop shortcut..." -ForegroundColor Yellow
dotnet publish src\FopherSync.Wpf\FopherSync.Wpf.csproj `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=embedded `
    -o dist
Test-StageResult "dist publish"

$distDir = Join-Path (Get-Location).Path "dist"
$distExe = Join-Path $distDir "FopherSync.exe"
$distAssets = Join-Path $distDir "Assets"
if (!(Test-Path $distAssets)) { New-Item -ItemType Directory -Path $distAssets -Force | Out-Null }
Copy-Item "src\FopherSync.Wpf\Assets\app.ico" -Destination "$distAssets\app.ico" -Force
if (Test-Path "src\FopherSync.Wpf\Assets\app_icon.png") {
    Copy-Item "src\FopherSync.Wpf\Assets\app_icon.png" -Destination "$distAssets\app_icon.png" -Force
}
Copy-Item "packaging\eula.txt" -Destination "$distDir\EULA.txt" -Force
Copy-Item "packaging\license.txt" -Destination "$distDir\LICENSE.txt" -Force
Copy-Item "packaging\agreement.txt" -Destination "$distDir\Agreement.txt" -Force
Copy-Item "packaging\Uninstall-FopherSync.ps1" -Destination "$distDir\Uninstall-FopherSync.ps1" -Force
Copy-Item "packaging\Uninstall.bat" -Destination "$distDir\Uninstall.bat" -Force

# Point every existing FopherSync shortcut at the freshly built exe.
# FixDesktopShortcuts (MainWindow.xaml.cs) and Generate-AppIcon.ps1 only fix
# icon and description; this is the only place an existing shortcut target is
# retargeted to dist.
if (!(Test-Path -LiteralPath $distExe)) {
    Write-Host "dist\FopherSync.exe is missing after publish; shortcuts were NOT refreshed." -ForegroundColor Red
    exit 1
}

$distIco = Join-Path $distAssets "app.ico"
$shortcutUpdated = 0
$shortcutFailed = 0
$shell = $null
try {
    $shell = New-Object -ComObject WScript.Shell
} catch {
    Write-Host "Could not create WScript.Shell; shortcuts were NOT refreshed: $_" -ForegroundColor Red
    exit 1
}
if ($shell) {
    $shortcutDirs = @(
        [Environment]::GetFolderPath('Desktop'),
        [Environment]::GetFolderPath('CommonDesktopDirectory'),
        [Environment]::GetFolderPath('Programs'),
        [Environment]::GetFolderPath('CommonPrograms'),
        (Join-Path ([Environment]::GetFolderPath('Programs')) 'FopherSync'),
        (Join-Path ([Environment]::GetFolderPath('CommonPrograms')) 'FopherSync')
    )
    foreach ($dir in $shortcutDirs) {
        if ([string]::IsNullOrEmpty($dir) -or !(Test-Path -LiteralPath $dir)) { continue }
        Get-ChildItem -LiteralPath $dir -Filter 'FopherSync*.lnk' -ErrorAction SilentlyContinue | ForEach-Object {
            try {
                $sc = $shell.CreateShortcut($_.FullName)
                $isFopherSyncShortcut = ($_.Name -ieq 'FopherSync.lnk') -or
                    ([string]$sc.TargetPath).EndsWith('FopherSync.exe', [StringComparison]::OrdinalIgnoreCase)
                if (!$isFopherSyncShortcut) {
                    Write-Host "Skipped unrelated shortcut: $($_.FullName)" -ForegroundColor Yellow
                    return
                }
                $sc.TargetPath = $distExe
                $sc.WorkingDirectory = $distDir
                if (Test-Path -LiteralPath $distIco) { $sc.IconLocation = "$distIco,0" }
                $sc.Description = 'FopherSync'
                $sc.Save()
                $shortcutUpdated++
                Write-Host "Shortcut updated: $($_.FullName)" -ForegroundColor Green
            } catch {
                $shortcutFailed++
                Write-Host "Could not update shortcut $($_.FullName): $_" -ForegroundColor Yellow
            }
        }
    }
}
if ($shortcutFailed -gt 0) {
    Write-Host "$shortcutFailed shortcut(s) could not be refreshed; dist was updated but a shortcut may still point at the old build." -ForegroundColor Red
    exit 1
}
if ($shortcutUpdated -eq 0) {
    Write-Host "No FopherSync shortcuts were found to refresh; dist was updated." -ForegroundColor Yellow
} else {
    Write-Host "dist refreshed; $shortcutUpdated shortcut(s) now point at: $distExe" -ForegroundColor Green
}

# 5. Inno Setup Packaging (Classic Wizard Installer)
Write-Host "`n[5/5] Checking for Inno Setup compiler..." -ForegroundColor Yellow
$isccPaths = @(
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe",
    "C:\Program Files (x86)\Inno Setup 5\ISCC.exe",
    "C:\Program Files\Inno Setup 5\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 5\ISCC.exe"
)
$isccCmd = Get-Command iscc -ErrorAction SilentlyContinue
if ($isccCmd) { $isccPaths = @($isccCmd.Source) + $isccPaths }

$iscc = $isccPaths | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1

if ($iscc) {
    Write-Host "Compiling classic setup installer with Inno Setup ($iscc)..." -ForegroundColor Cyan
    if (!(Test-Path "dist")) { New-Item -ItemType Directory -Path "dist" -Force | Out-Null }
    & $iscc "packaging\installer.iss"
    if ($LASTEXITCODE -ne 0) {
        Write-Host "Inno Setup compilation failed with exit code $LASTEXITCODE. dist and the desktop shortcut keep the refreshed build." -ForegroundColor Red
        exit $LASTEXITCODE
    }
    $setupExe = Get-ChildItem "dist" -Filter "FopherSync_Setup_v*.exe" -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($setupExe) {
        Write-Host "Installer generated in dist\$($setupExe.Name)" -ForegroundColor Green
    } else {
        Write-Host "Installer compilation finished - check dist\ for FopherSync_Setup_v*.exe" -ForegroundColor Yellow
    }
} else {
    Write-Host "Inno Setup compiler (ISCC.exe) not found in standard paths." -ForegroundColor Yellow
    Write-Host "Install Inno Setup 6 (https://jrsoftware.org/isdl.php) to compile packaging\installer.iss," -ForegroundColor Yellow
    Write-Host "or run packaging\Setup-Wizard.ps1 for the standalone Windows wizard." -ForegroundColor Yellow
}

Write-Host "`nBuild complete!" -ForegroundColor Green
