# SamirBeam - builds SamirBeam-Setup-<version>.exe (a classic Next → Next → Install installer), WIN 6.6
#   1) builds SamirBeam.exe (build_exe.ps1)
#   2) finds Inno Setup 6 (free, jrsoftware.org) or downloads and installs it silently
#   3) compiles installer\SamirBeam.iss → SamirBeam-Setup-<version>.exe next to this folder's files

param([switch]$NoOpen, [string]$Python = '')   # GitHub build: no Explorer, a given python.exe

$ErrorActionPreference = 'Continue'
$ProgressPreference = 'SilentlyContinue'
try { [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12 } catch {}

$Src   = Split-Path -Parent $PSScriptRoot
$Log   = Join-Path $env:TEMP 'SamirBeam_setup_build.log'
$IsUrl = 'https://jrsoftware.org/download.php/is.exe'
$Failed = $true

function Step($n, $t) { Write-Host ""; Write-Host "[$n/3] $t" -ForegroundColor Cyan }
function Ok($t)       { Write-Host "      OK  $t" -ForegroundColor Green }
function Warn($t)     { Write-Host "      !   $t" -ForegroundColor Yellow }

function Find-Iscc {
    $c = @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
           "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
           "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe")
    foreach ($k in 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1',
                   'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1',
                   'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1') {
        if (Test-Path $k) {
            $loc = (Get-ItemProperty $k -ErrorAction SilentlyContinue).InstallLocation
            if ($loc) { $c = @((Join-Path $loc 'ISCC.exe')) + $c }
        }
    }
    foreach ($p in $c) { if ($p -and (Test-Path $p)) { return $p } }
    return $null
}

Start-Transcript -Path $Log -Force | Out-Null
Write-Host "=============================================" -ForegroundColor Green
Write-Host "   SAMIRBEAM SETUP - YIGILIR / BUILDING"       -ForegroundColor White
Write-Host "=============================================" -ForegroundColor Green

try {
    $cp = Join-Path $Src 'app\common.py'
    if (-not (Test-Path $cp)) { throw "Proqram faylları tapılmadı / program files not found. Zip-i əvvəlcə çıxart (Extract All)." }
    $m = Select-String -Path $cp -Pattern 'APP_VERSION\s*=\s*"([0-9.]+)"' | Select-Object -First 1
    if (-not $m) { throw 'Versiya tapılmadı / version not found in app\common.py' }
    $Ver = $m.Matches[0].Groups[1].Value
    Ok "SamirBeam $Ver"

    Step 1 'SamirBeam.exe yığılır / building SamirBeam.exe (3-8 dəq/min)'
    $t0 = Get-Date
    $bx = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $PSScriptRoot 'build_exe.ps1'), '-NoOpen')
    if ($Python) { $bx += @('-Python', $Python) }
    & powershell @bx
    $exe = Join-Path $Src 'SamirBeam.exe'
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $exe) -or (Get-Item $exe).LastWriteTime -lt $t0.AddSeconds(-5)) {
        throw 'SamirBeam.exe yığılmadı / exe build failed — yuxarıdakı xətaya bax / see the error above'
    }
    Ok 'SamirBeam.exe hazırdır / ready'

    Step 2 'Inno Setup yoxlanılır / checking Inno Setup'
    $iscc = Find-Iscc
    if (-not $iscc) {
        Write-Host '      Inno Setup yüklənir (pulsuz, ~6 MB) / downloading Inno Setup...'
        $inst = Join-Path $env:TEMP 'innosetup-setup.exe'
        Invoke-WebRequest -Uri $IsUrl -OutFile $inst -UseBasicParsing -ErrorAction Stop
        if ((Get-Item $inst).Length -lt 1000000) { throw 'Inno Setup yüklənmədi / download failed' }
        # "only for me" first (no admin prompt); if that's not possible, the normal (admin) install
        Start-Process $inst -Wait -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-', '/CURRENTUSER'
        $iscc = Find-Iscc
        if (-not $iscc) {
            Start-Process $inst -Wait -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-'
            $iscc = Find-Iscc
        }
        if (-not $iscc) { throw 'Inno Setup qurulmadı / could not be installed. jrsoftware.org saytından əl ilə qur.' }
    }
    Ok $iscc

    Step 3 "SamirBeam-Setup-$Ver.exe yığılır / compiling the installer"
    $out = Join-Path $Src "SamirBeam-Setup-$Ver.exe"
    if (Test-Path $out) { Remove-Item $out -Force -ErrorAction Stop }
    & $iscc "/DAppVersion=$Ver" "/DSrcDir=$Src" (Join-Path $PSScriptRoot 'SamirBeam.iss')
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $out)) {
        throw 'Setup yığılmadı / compile failed. Inno Setup köhnədirsə, jrsoftware.org-dan yenisini qur.'
    }
    $mb = [math]::Round((Get-Item $out).Length / 1MB, 1)
    Ok "SamirBeam-Setup-$Ver.exe ($mb MB)"
    Write-Host ""
    Write-Host "HAZIRDIR / READY: $out" -ForegroundColor Green
    Write-Host "Bu faylı istənilən kompüterə köçür, aç və Next -> Next -> Install bas." -ForegroundColor White
    Write-Host "Copy it to any PC, open it and click Next -> Next -> Install." -ForegroundColor White
    if (-not $NoOpen) { Start-Process explorer.exe "/select,`"$out`"" }
    $Failed = $false
}
catch {
    Write-Host ""
    Write-Host "XETA / ERROR: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host "Log: $Log" -ForegroundColor Yellow
}
finally {
    Stop-Transcript | Out-Null
}
if ($Failed) { exit 1 } else { exit 0 }
