# SamirBeam - uninstall
$ErrorActionPreference = 'Continue'
$Dest = Join-Path $env:LOCALAPPDATA 'SamirRemote'
Write-Host 'SamirBeam silinir...' -ForegroundColor Cyan
Get-CimInstance Win32_Process -Filter "Name='pythonw.exe' OR Name='python.exe'" |
    Where-Object { $_.CommandLine -like '*SamirRemote.pyw*' } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
Start-Sleep -Seconds 1
Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'SamirRemote' -ErrorAction SilentlyContinue
foreach ($lnk in (Join-Path ([Environment]::GetFolderPath('Desktop')) 'SamirBeam.lnk'),
                 (Join-Path ([Environment]::GetFolderPath('Programs')) 'SamirBeam.lnk'),
                 (Join-Path ([Environment]::GetFolderPath('Desktop')) 'Samir Remote.lnk'),
                 (Join-Path ([Environment]::GetFolderPath('Programs')) 'Samir Remote.lnk')) {
    Remove-Item $lnk -Force -ErrorAction SilentlyContinue
}
# 6.9: our private Python is a real Windows install — remove it with its own uninstaller,
# otherwise the next QURASDIR says "Python qurulmadı (kod: 0)".
$own = (Join-Path $Dest 'python').TrimEnd('\')
foreach ($k in Get-ChildItem 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall' -ErrorAction SilentlyContinue) {
    $e = Get-ItemProperty $k.PSPath -ErrorAction SilentlyContinue
    if (-not $e -or -not $e.BundleCachePath -or $e.DisplayName -notlike 'Python 3.*') { continue }
    $ip = (Get-ItemProperty 'HKCU:\Software\Python\PythonCore\3.12\InstallPath' -ErrorAction SilentlyContinue).'(default)'
    if ($ip -and $ip.TrimEnd('\') -ieq $own -and (Test-Path $e.BundleCachePath)) {
        Write-Host 'Proqramın öz Python-u silinir...'
        Start-Process -FilePath $e.BundleCachePath -ArgumentList '/quiet', '/uninstall' -Wait -ErrorAction SilentlyContinue
    }
}
Remove-Item $Dest -Recurse -Force -ErrorAction SilentlyContinue
Write-Host 'Silindi. (Ayarlar və cihaz siyahısı %APPDATA%\SamirRemote qovluğunda qalır - istəsən onu da sil.)' -ForegroundColor Green
Write-Host 'Firewall qaydası: "SamirBeam" adı ilə qalır, zərərsizdir.'
Read-Host 'Enter bas'
