# SamirBeam - automatic installer
# Downloads Python itself if missing (only for this program, doesn't touch the system),
# installs the libraries, creates a desktop shortcut, adds a Firewall rule,
# and offers to install Tailscale if it is missing.

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
try { [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12 } catch {}

$Src    = Split-Path -Parent $PSScriptRoot          # folder the zip was extracted to
$Dest   = Join-Path $env:LOCALAPPDATA 'SamirRemote'
$PyDir  = Join-Path $Dest 'python'
$PyVer  = '3.12.10'
$Is64   = [Environment]::Is64BitOperatingSystem
$PyFile = if ($Is64) { "python-$PyVer-amd64.exe" } else { "python-$PyVer.exe" }
$PyUrl  = "https://www.python.org/ftp/python/$PyVer/$PyFile"
$TsUrl  = 'https://pkgs.tailscale.com/stable/tailscale-setup-latest.exe'
$Log    = Join-Path $env:TEMP 'SamirRemote_qurasdirma.log'

function Step($n, $t) { Write-Host ""; Write-Host "[$n/6] $t" -ForegroundColor Cyan }
function Ok($t)       { Write-Host "      OK  $t" -ForegroundColor Green }
function Warn($t)     { Write-Host "      !   $t" -ForegroundColor Yellow }

function Test-Py($dir) {
    # a usable Python: pythonw.exe exists, version 3.10-3.13, tkinter works
    if (-not $dir) { return $false }
    $exe = Join-Path $dir 'python.exe'
    if (-not (Test-Path (Join-Path $dir 'pythonw.exe')) -or -not (Test-Path $exe)) { return $false }
    try {
        $prev = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
        & $exe -c "import sys, tkinter, ssl; sys.exit(0 if (3,10) <= sys.version_info[:2] <= (3,13) else 1)" *> $null
        $ok = ($LASTEXITCODE -eq 0)
        $ErrorActionPreference = $prev
        return $ok
    } catch { return $false }
}

function Find-Python {
    # 1) our private Python   2) Python 3.12/3.13/3.11/3.10 already on this PC (registry + usual folders)
    if (Test-Py $PyDir) { return $PyDir }
    $cands = @()
    foreach ($v in '3.12', '3.13', '3.11', '3.10') {
        foreach ($root in 'HKCU:\Software\Python\PythonCore', 'HKLM:\Software\Python\PythonCore', 'HKLM:\Software\WOW6432Node\Python\PythonCore') {
            foreach ($k in "$root\$v\InstallPath", "$root\$v-32\InstallPath") {
                if (Test-Path $k) {
                    $p = (Get-ItemProperty $k -ErrorAction SilentlyContinue).'(default)'
                    if ($p) { $cands += $p.TrimEnd('\') }
                }
            }
        }
        $n = $v.Replace('.', '')
        $cands += (Join-Path $env:LOCALAPPDATA "Programs\Python\Python$n")
        $cands += (Join-Path $env:ProgramFiles "Python$n")
    }
    foreach ($c in $cands) { if (Test-Py $c) { return $c } }
    return $null
}

function Install-Python($inst) {
    # 6.9: when this exact Python was installed before and its folder was deleted by hand,
    # the Python installer still thinks it is installed: with /quiet it does nothing and returns 0
    # ("Python qurulmadı (kod: 0)"). Then: uninstall the stale record, install again; last resort — visible installer.
    $pyLog = Join-Path $env:TEMP 'SamirRemote_python.log'
    $pyArgs = @('/quiet', 'InstallAllUsers=0', 'PrependPath=0', 'Include_launcher=0',
              'Include_test=0', 'Include_doc=0', 'Include_tcltk=1', 'Include_pip=1',
              'Shortcuts=0', 'AssociateFiles=0', "TargetDir=`"$PyDir`"", '/log', "`"$pyLog`"")
    $p = Start-Process -FilePath $inst -ArgumentList $pyArgs -Wait -PassThru
    $py = Find-Python
    if ($py) { return $py }

    # Only clean the record if it points to our folder or to a folder that no longer exists —
    # never uninstall a working Python the user installed himself.
    $reg = (Get-ItemProperty 'HKCU:\Software\Python\PythonCore\3.12\InstallPath' -ErrorAction SilentlyContinue).'(default)'
    if (-not $reg -or $reg.TrimEnd('\') -ieq $PyDir -or -not (Test-Path (Join-Path $reg 'python.exe'))) {
        Warn "Köhnə Python qeydi tapıldı (kod: $($p.ExitCode)) — təmizlənir və yenidən qurulur..."
        Start-Process -FilePath $inst -ArgumentList @('/quiet', '/uninstall') -Wait | Out-Null
        $p = Start-Process -FilePath $inst -ArgumentList $pyArgs -Wait -PassThru
        $py = Find-Python
        if ($py) { return $py }
    }

    Warn 'Python quraşdırma pəncərəsi açılır — orada "Install Now" və ya "Repair" bas, bitənə qədər gözlə, sonra pəncərəni bağla.'
    $vis = @($pyArgs | Where-Object { $_ -ne '/quiet' })
    $p = Start-Process -FilePath $inst -ArgumentList $vis -Wait -PassThru
    $py = Find-Python
    if ($py) { return $py }
    throw "Python qurulmadı (kod: $($p.ExitCode)). Python jurnalı: $pyLog"
}

function Ensure-Pip($exe) {
    # 7.1: a Python without pip ("No module named pip") — e.g. a half-installed or repaired Python.
    # First Python's own ensurepip (offline), then get-pip.py from pypa.io.
    $prev = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    try {
        & $exe -m pip --version *> $null
        if ($LASTEXITCODE -eq 0) { return }
        Warn 'pip yoxdur — qurulur / pip missing — installing...'
        & $exe -m ensurepip --upgrade --default-pip *> $null
        & $exe -m pip --version *> $null
        if ($LASTEXITCODE -eq 0) { Ok 'pip quruldu / pip installed'; return }
        $gp = Join-Path $env:TEMP 'get-pip.py'
        Invoke-WebRequest -Uri 'https://bootstrap.pypa.io/get-pip.py' -OutFile $gp -UseBasicParsing -ErrorAction Stop
        & $exe $gp --no-warn-script-location *> $null
        Remove-Item $gp -Force -ErrorAction SilentlyContinue
        & $exe -m pip --version *> $null
        if ($LASTEXITCODE -ne 0) { throw 'pip qurulmadı / pip could not be installed. İnterneti yoxla.' }
        Ok 'pip quruldu / pip installed'
    } finally { $ErrorActionPreference = $prev }
}

function Download($url, $file) {
    Invoke-WebRequest -Uri $url -OutFile $file -UseBasicParsing
    if (-not (Test-Path $file) -or (Get-Item $file).Length -lt 100000) { throw "Yükləmə alınmadı: $url" }
}

Start-Transcript -Path $Log -Force | Out-Null
Write-Host "=============================================" -ForegroundColor Red
Write-Host "        SAMIR REMOTE - QURASDIRMA"             -ForegroundColor White
Write-Host "=============================================" -ForegroundColor Red

try {
    if (-not (Test-Path (Join-Path $Src 'app\ui_main.py'))) {
        throw "Proqram faylları tapılmadı. Zip-i əvvəlcə ÇIXART (sağ klik -> Extract All), sonra QURASDIR.bat-ı çıxartdığın qovluqdan aç."
    }

    # ---------------------------------------------------------------- 1
    Step 1 'Proqram faylları kopyalanır'
    New-Item -ItemType Directory -Force -Path $Dest | Out-Null
    $appDest = Join-Path $Dest 'app'
    if (Test-Path $appDest) { Remove-Item $appDest -Recurse -Force }
    Copy-Item (Join-Path $Src 'app') $appDest -Recurse -Force
    foreach ($f in 'SamirRemote.pyw', 'icon.ico', 'samirbeam.ico', 'requirements.txt', 'OXU.txt') {
        $p = Join-Path $Src $f
        if (Test-Path $p) { Copy-Item $p $Dest -Force }
    }
    Get-ChildItem $Dest -Recurse -Filter '__pycache__' -Directory | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    Ok $Dest

    # ---------------------------------------------------------------- 2
    Step 2 'Python yoxlanılır'
    $py = Find-Python
    if ($py) {
        Ok "Python var: $py"
    } else {
        Write-Host "      Python $PyVer yüklənir (~25 MB)..."
        $inst = Join-Path $env:TEMP "python-$PyVer-setup.exe"
        Download $PyUrl $inst
        Write-Host "      Qurulur (1-2 dəqiqə, pəncərə çıxmayacaq)..."
        try { $py = Install-Python $inst }
        finally { Remove-Item $inst -Force -ErrorAction SilentlyContinue }
        Ok "Python quruldu: $py"
    }
    $PyExe  = Join-Path $py 'python.exe'
    $PywExe = Join-Path $py 'pythonw.exe'
    Ensure-Pip $PyExe

    # ---------------------------------------------------------------- 3
    Step 3 'Kitabxanalar qurulur (mss, pillow, pynput, pystray, tkinterdnd2)'
    & $PyExe -m pip install --upgrade --disable-pip-version-check --no-warn-script-location -q -r (Join-Path $Dest 'requirements.txt')
    if ($LASTEXITCODE -ne 0) { throw 'Kitabxanalar qurulmadı. İnternet bağlantısını yoxla.' }
    & $PyExe -c "import tkinter, mss, PIL, pynput, pystray, tkinterdnd2"
    if ($LASTEXITCODE -ne 0) { throw 'Kitabxana yoxlaması alınmadı.' }
    Ok 'Hamısı hazırdır'
    # Optional: PyAV — decodes phone video with less latency. If it fails the program uses ffmpeg.
    $prevEap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    $avOk = $false
    try {
        & $PyExe -m pip install --upgrade --disable-pip-version-check --no-warn-script-location -q av *> $null
        & $PyExe -c "import av" *> $null
        $avOk = ($LASTEXITCODE -eq 0)
    } catch { $avOk = $false }
    $ErrorActionPreference = $prevEap
    if ($avOk) { Ok 'PyAV (sürətli video) quruldu' } else { Warn 'PyAV qurulmadı — video ffmpeg ilə işləyəcək (normaldır)' }

    # ---------------------------------------------------------------- 4
    Step 4 'Qısayollar yaradılır'
    $ws = New-Object -ComObject WScript.Shell
    # remove old 'Samir Remote.lnk' shortcuts (old SamirBeam shortcut)
    foreach ($old in (Join-Path ([Environment]::GetFolderPath('Desktop')) 'Samir Remote.lnk'),
                      (Join-Path ([Environment]::GetFolderPath('Programs')) 'Samir Remote.lnk')) {
        if (Test-Path $old) { Remove-Item $old -Force -ErrorAction SilentlyContinue }
    }
    $targets = @(
        (Join-Path ([Environment]::GetFolderPath('Desktop')) 'SamirBeam.lnk'),
        (Join-Path ([Environment]::GetFolderPath('Programs')) 'SamirBeam.lnk')
    )
    foreach ($lnk in $targets) {
        $s = $ws.CreateShortcut($lnk)
        $s.TargetPath = $PywExe
        $s.Arguments = "`"$(Join-Path $Dest 'SamirRemote.pyw')`""
        $s.WorkingDirectory = $Dest
        $s.IconLocation = Join-Path $Dest 'samirbeam.ico'
        $s.Description = 'SamirBeam'
        $s.Save()
    }
    # refresh the icon cache (so Windows doesn't show the old icon)
    try {
        Start-Process -FilePath 'ie4uinit.exe' -ArgumentList '-show' -WindowStyle Hidden -ErrorAction SilentlyContinue
        Start-Process -FilePath 'ie4uinit.exe' -ArgumentList '-ClearIconCache' -WindowStyle Hidden -ErrorAction SilentlyContinue
    } catch {}
    Ok 'Masaüstü və Start menyusu'

    # ---------------------------------------------------------------- 5
    Step 5 'Windows Firewall icazəsi (Yes/Bəli bas)'
    $cmd = Join-Path $env:TEMP 'samirremote_fw.cmd'
    @(
        '@echo off',
        'netsh advfirewall firewall delete rule name="SamirBeam" >nul 2>&1',
        "netsh advfirewall firewall add rule name=`"SamirBeam`" dir=in action=allow program=`"$PywExe`" enable=yes profile=any >nul",
        "netsh advfirewall firewall add rule name=`"SamirBeam`" dir=in action=allow program=`"$PyExe`" enable=yes profile=any >nul"
    ) | Set-Content -Path $cmd -Encoding ASCII
    try {
        Start-Process -FilePath 'cmd.exe' -ArgumentList "/c `"$cmd`"" -Verb RunAs -Wait -WindowStyle Hidden
        Ok 'İcazə verildi'
    } catch {
        Warn 'İcazə verilmədi. Proqram ilk açılanda Windows özü soruşacaq - "Allow" bas.'
    }
    Remove-Item $cmd -Force -ErrorAction SilentlyContinue

    # ---------------------------------------------------------------- 6
    Step 6 'Tailscale yoxlanılır'
    $ts = @("$env:ProgramFiles\Tailscale\tailscale.exe", "${env:ProgramFiles(x86)}\Tailscale\tailscale.exe") |
          Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
    if ($ts) {
        Ok 'Tailscale artıq qurulub'
    } else {
        $ans = Read-Host '      Tailscale yoxdur (internet üzərindən qoşulmaq üçün lazımdır). İndi qurulsun? (B=bəli / X=xeyr)'
        if ($ans -notmatch '^[xXnN]') {
            try {
                $tsi = Join-Path $env:TEMP 'tailscale-setup.exe'
                Write-Host '      Tailscale yüklənir...'
                Download $TsUrl $tsi
                Write-Host '      Quraşdırma pəncərəsi açılır - orada Install bas.'
                Start-Process -FilePath $tsi -Wait
                Remove-Item $tsi -Force -ErrorAction SilentlyContinue
                Ok 'Tailscale quruldu. Saatın yanındakı Tailscale ikonuna bas və DİGƏR kompüterlərdəki hesabla daxil ol.'
            } catch {
                Warn 'Avtomatik yüklənmədi - yükləmə səhifəsi açılır.'
                Start-Process 'https://tailscale.com/download/windows'
            }
        } else {
            Warn 'Tailscale qurulmadı. Sonra tailscale.com saytından qura bilərsən.'
        }
    }

    Write-Host ""
    Write-Host "=============================================" -ForegroundColor Green
    Write-Host "  HAZIRDIR! SamirBeam açılır."               -ForegroundColor Green
    Write-Host "  Masaüstündə 'SamirBeam' qısayolu var."    -ForegroundColor Green
    Write-Host "=============================================" -ForegroundColor Green
    Start-Process -FilePath $PywExe -ArgumentList "`"$(Join-Path $Dest 'SamirRemote.pyw')`"" -WorkingDirectory $Dest
}
catch {
    Write-Host ""
    Write-Host "XƏTA: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host "Bu pəncərənin şəklini çəkib göndər. Ətraflı jurnal: $Log" -ForegroundColor Yellow
}
finally {
    Stop-Transcript | Out-Null
}
Write-Host ""
Read-Host 'Bağlamaq üçün Enter bas'
