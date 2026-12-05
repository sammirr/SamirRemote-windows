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
Remove-Item $Dest -Recurse -Force -ErrorAction SilentlyContinue
Write-Host 'Silindi. (Ayarlar və cihaz siyahısı %APPDATA%\SamirRemote qovluğunda qalır - istəsən onu da sil.)' -ForegroundColor Green
Write-Host 'Firewall qaydası: "SamirBeam" adı ilə qalır, zərərsizdir.'
Read-Host 'Enter bas'
