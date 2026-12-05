# SamirBeam - builds a single SamirBeam.exe (6.5+)
# Uses SamirBeam's own private Python (installed by QURASDIR.bat) or downloads it itself,
# installs every library + PyInstaller into it and packs everything into ONE exe:
# Python, mss, Pillow, pynput, pystray, drag & drop (tkinterdnd2), PyAV and ffmpeg (phone video).
# The exe then checks Windows components (Firewall, Tailscale, shortcut) itself on first start.

param([switch]$NoOpen,    # used by build_setup.ps1 / GitHub: don't open Explorer, just return 0/1
      [string]$Python = '') # a specific python.exe (GitHub build); empty = find / download our own

# 'Continue': in Windows PowerShell 5.1 a native program's stderr (pip/PyInstaller logs) must not abort
# the script — every step checks its own result and throws on failure.
$ErrorActionPreference = 'Continue'
$ProgressPreference = 'SilentlyContinue'
try { [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12 } catch {}

$Src    = Split-Path -Parent $PSScriptRoot
$PyDir  = Join-Path (Join-Path $env:LOCALAPPDATA 'SamirRemote') 'python'
$PyVer  = '3.12.10'
$Is64   = [Environment]::Is64BitOperatingSystem
$PyFile = if ($Is64) { "python-$PyVer-amd64.exe" } else { "python-$PyVer.exe" }
$PyUrl  = "https://www.python.org/ftp/python/$PyVer/$PyFile"
$Work   = Join-Path $env:TEMP 'SamirBeam_build'
$Log    = Join-Path $env:TEMP 'SamirBeam_exe_build.log'

function Step($n, $t) { Write-Host ""; Write-Host "[$n/4] $t" -ForegroundColor Cyan }
function Ok($t)       { Write-Host "      OK  $t" -ForegroundColor Green }
function Warn($t)     { Write-Host "      !   $t" -ForegroundColor Yellow }

function Find-Python {
    $own = Join-Path $PyDir 'python.exe'
    if (Test-Path $own) { return $own }
    foreach ($k in 'HKCU:\Software\Python\PythonCore\3.12\InstallPath',
                   'HKLM:\Software\Python\PythonCore\3.12\InstallPath') {
        if (Test-Path $k) {
            $p = (Get-ItemProperty $k).'(default)'
            if ($p -and (Test-Path (Join-Path $p 'python.exe'))) { return (Join-Path $p.TrimEnd('\') 'python.exe') }
        }
    }
    return $null
}

$script:Failed = $true
Start-Transcript -Path $Log -Force | Out-Null
Write-Host "=============================================" -ForegroundColor Green
Write-Host "      SAMIRBEAM.EXE - YIGILIR / BUILDING"     -ForegroundColor White
Write-Host "=============================================" -ForegroundColor Green

try {
    if (-not (Test-Path (Join-Path $Src 'app\ui_main.py'))) {
        throw "Proqram faylları tapılmadı / program files not found. Zip-i əvvəlcə çıxart (Extract All)."
    }

    Step 1 'Python yoxlanılır / checking Python'
    $Py = if ($Python) { $Python } else { Find-Python }
    if (-not $Py) {
        Write-Host '      Python yüklənir (yalnız SamirBeam üçün) / downloading Python...'
        $inst = Join-Path $env:TEMP $PyFile
        Invoke-WebRequest -Uri $PyUrl -OutFile $inst -UseBasicParsing -ErrorAction Stop
        Start-Process $inst -Wait -ArgumentList '/quiet', 'InstallAllUsers=0', 'PrependPath=0', 'Include_test=0',
                  'Include_launcher=0', 'Shortcuts=0', 'AssociateFiles=0', "TargetDir=`"$PyDir`""
        $Py = Find-Python
        if (-not $Py) { throw 'Python qurulmadı / Python could not be installed' }
    }
    Ok $Py

    Step 2 'Kitabxanalar + PyInstaller qurulur / installing libraries (1-3 dəq/min)'
    & $Py -m pip install --upgrade --disable-pip-version-check --no-warn-script-location -q pip
    & $Py -m pip install --upgrade --disable-pip-version-check --no-warn-script-location -q -r (Join-Path $Src 'requirements.txt') pyinstaller
    if ($LASTEXITCODE -ne 0) { throw 'pip install alınmadı / failed (internet?)' }
    $collect = @('--collect-all', 'tkinterdnd2', '--collect-all', 'imageio_ffmpeg')
    & $Py -m pip install --upgrade --disable-pip-version-check --no-warn-script-location -q av *> $null
    & $Py -c "import av" *> $null
    if ($LASTEXITCODE -eq 0) { $collect += @('--collect-all', 'av'); Ok 'PyAV (sürətli video / fast video)' }
    else { Warn 'PyAV yoxdur — exe video üçün ffmpeg işlədəcək (normaldır) / PyAV missing, ffmpeg will be used' }
    Ok 'kitabxanalar hazırdır / libraries ready'

    Step 3 'SamirBeam.exe yığılır / packing (2-5 dəq/min)'
    if (Test-Path $Work) { Remove-Item $Work -Recurse -Force -ErrorAction Stop }
    New-Item -ItemType Directory -Force -Path $Work | Out-Null
    $pyiArgs = @('-m', 'PyInstaller', '--noconfirm', '--clean', '--onefile', '--windowed',
              '--name', 'SamirBeam', '--icon', (Join-Path $Src 'samirbeam.ico'), '--paths', $Src,
              '--distpath', (Join-Path $Work 'dist'), '--workpath', (Join-Path $Work 'build'), '--specpath', $Work,
              '--collect-submodules', 'pynput', '--collect-submodules', 'pystray', '--collect-submodules', 'app',
              '--hidden-import', 'PIL._tkinter_finder') + $collect + @((Join-Path $Src 'SamirRemote.pyw'))
    Push-Location $Src
    try { & $Py @pyiArgs } finally { Pop-Location }
    $exe = Join-Path $Work 'dist\SamirBeam.exe'
    if (-not (Test-Path $exe)) { throw 'exe yaranmadı / exe was not created — loga bax: ' + $Log }

    Step 4 'Yoxlanılır / self-test'
    $rep = Join-Path $Work 'selftest.txt'
    $p = Start-Process -FilePath $exe -ArgumentList '--selftest', "`"$rep`"" -PassThru
    $null = $p.Handle                     # keeps the handle so ExitCode is available after exit
    if (-not $p.WaitForExit(180000)) { try { $p.Kill() } catch {}; throw 'self-test 3 dəqiqədə bitmədi / timed out' }
    if (Test-Path $rep) { Get-Content $rep -Encoding UTF8 | ForEach-Object { Write-Host "      $_" } }
    if ($p.ExitCode -ne 0) { throw "exe özünü yoxlamadan keçmədi / self-test failed (kod $($p.ExitCode)) — yuxarıdakı FAIL sətirlərinə bax" }
    Ok 'self-test PASS'
    $out = Join-Path $Src 'SamirBeam.exe'
    Get-Process SamirBeam -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $out } | Stop-Process -Force   # only an old copy at this exact path (it would lock the file)
    Start-Sleep -Milliseconds 500
    Copy-Item $exe $out -Force -ErrorAction Stop
    $mb = [math]::Round((Get-Item $out).Length / 1MB, 1)
    Ok "SamirBeam.exe ($mb MB) -> $out"
    Write-Host ""
    Write-Host "HAZIRDIR / READY: $out" -ForegroundColor Green
    Write-Host "Bu exe-ni istənilən Windows kompüterə köçür və aç — Python lazım deyil." -ForegroundColor White
    Write-Host "Copy this exe to any Windows PC and run it — no Python needed." -ForegroundColor White
    if (-not $NoOpen) { Start-Process explorer.exe "/select,`"$out`"" }
    $script:Failed = $false
}
catch {
    Write-Host ""
    Write-Host "XETA / ERROR: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host "Log: $Log" -ForegroundColor Yellow
}
finally {
    Stop-Transcript | Out-Null
}
if ($script:Failed) { exit 1 } else { exit 0 }
