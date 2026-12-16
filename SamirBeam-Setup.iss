; SamirBeam (C# Windows version) — Inno Setup script. Built by GitHub Actions (WORKFLOW-csharp.yml.txt):
;   ISCC /DAppVersion=x.y /DSrcDir=<folder with SamirBeam.exe, app.ico, OXU.txt> SamirBeam-Setup.iss
; A separate program from the Python SamirBeam (own AppId and folder) — both can stay installed,
; but only one of them runs at a time.

#if Ver < EncodeVer(6,1,0)
  #error Inno Setup 6.1 or newer is needed
#endif
#ifndef AppVersion
  #define AppVersion "0.0"
#endif
#ifndef SrcDir
  #define SrcDir "."
#endif

[Setup]
AppId={{3F7D2A90-6C14-4E8B-B5A1-9D0C7E2F4B13}
AppName=SamirBeam
AppVersion={#AppVersion}
AppVerName=SamirBeam {#AppVersion}
AppPublisher=Samir
VersionInfoVersion={#AppVersion}
; the install folder stays "SamirBeam C#" (hidden in Program Files): "Program Files\SamirBeam" belongs to the
; Python SamirBeam — sharing it would overwrite/uninstall each other. Everything the user sees says "SamirBeam".
DefaultDirName={autopf}\SamirBeam C#
DefaultGroupName=SamirBeam
DisableProgramGroupPage=yes
PrivilegesRequired=admin
OutputDir={#SrcDir}
OutputBaseFilename=SamirBeam-Setup-{#AppVersion}
SetupIconFile={#SrcDir}\app.ico
UninstallDisplayIcon={app}\SamirBeam.exe
UninstallDisplayName=SamirBeam
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
#if Ver >= EncodeVer(6,3,0)
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#else
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
#endif
ShowLanguageDialog=yes
CloseApplications=no
RestartApplications=no
UsedUserAreasWarning=no
; tells Windows to refresh its icons after install (no stale logo on the shortcuts)
ChangesAssociations=yes

[Languages]
Name: "az"; MessagesFile: "compiler:Default.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[LangOptions]
az.LanguageName=Azərbaycanca
az.LanguageID=$042C
en.LanguageName=English

[Messages]
az.SetupAppTitle=Quraşdırma
az.SetupWindowTitle=Quraşdırma — %1
az.UninstallAppTitle=Silmə
az.UninstallAppFullTitle=%1 — silmə
az.ButtonBack=< &Geri
az.ButtonNext=&Növbəti >
az.ButtonInstall=&Quraşdır
az.ButtonOK=OK
az.ButtonCancel=Ləğv et
az.ButtonYes=&Bəli
az.ButtonYesToAll=Hamısına b&əli
az.ButtonNo=&Xeyr
az.ButtonNoToAll=Hamısına x&eyr
az.ButtonFinish=&Bitir
az.ButtonBrowse=&Seç...
az.ButtonWizardBrowse=S&eç...
az.SelectLanguageTitle=Quraşdırma dilini seç
az.SelectLanguageLabel=Quraşdırma zamanı işlədiləcək dili seç.
az.ExitSetupTitle=Quraşdırmadan çıx
az.ExitSetupMessage=Quraşdırma bitməyib. İndi çıxsan, proqram qurulmayacaq.%n%nQuraşdırmanı sonra yenidən aça bilərsən.%n%nÇıxmaq istəyirsən?
az.WelcomeLabel1=[name] quraşdırmasına xoş gəlmisən
az.WelcomeLabel2=Bu, kompüterinə [name/ver] quraşdıracaq.%n%nDavam etməzdən əvvəl SamirBeam açıqdırsa, quraşdırma onu özü bağlayacaq.
az.WizardSelectDir=Quraşdırma yerini seç
az.SelectDirDesc=[name] harada quraşdırılsın?
az.SelectDirLabel3=Quraşdırma [name]-u bu qovluğa quracaq.
az.SelectDirBrowseLabel=Davam etmək üçün Növbəti bas. Başqa qovluq seçmək üçün Seç bas.
az.DiskSpaceMBLabel=Ən azı [mb] MB boş yer lazımdır.
az.WizardSelectTasks=Əlavə seçimlər
az.SelectTasksDesc=Hansı əlavə işlər görülsün?
az.SelectTasksLabel2=[name] quraşdırılarkən görülməsini istədiyin işləri seç, sonra Növbəti bas.
az.WizardReady=Quraşdırmağa hazırdır
az.ReadyLabel1=[name] kompüterinə quraşdırılmağa hazırdır.
az.ReadyLabel2a=Quraşdırmaq üçün Quraşdır bas. Nəyisə dəyişmək üçün Geri bas.
az.ReadyLabel2b=Quraşdırmaq üçün Quraşdır bas.
az.ReadyMemoDir=Quraşdırma yeri:
az.ReadyMemoTasks=Əlavə seçimlər:
az.WizardPreparing=Hazırlanır
az.PreparingDesc=[name] quraşdırmaya hazırlanır.
az.WizardInstalling=Quraşdırılır
az.InstallingLabel=[name] kompüterinə quraşdırılarkən bir az gözlə.
az.StatusClosingApplications=Proqramlar bağlanır...
az.StatusCreateDirs=Qovluqlar yaradılır...
az.StatusExtractFiles=Fayllar çıxarılır...
az.StatusCreateIcons=Qısayollar yaradılır...
az.StatusCreateRegistryEntries=Qeydlər yazılır...
az.StatusSavingUninstall=Silmə məlumatı saxlanılır...
az.StatusRunProgram=Quraşdırma tamamlanır...
az.StatusRollback=Dəyişikliklər geri qaytarılır...
az.FinishedHeadingLabel=[name] quraşdırması tamamlandı
az.FinishedLabelNoIcons=[name] kompüterinə quraşdırıldı.
az.FinishedLabel=[name] kompüterinə quraşdırıldı. Proqramı qısayoldan aça bilərsən.
az.ClickFinish=Çıxmaq üçün Bitir bas.
az.ConfirmUninstall=%1 və onun bütün hissələri silinsin?
az.UninstallStatusLabel=%1 kompüterdən silinərkən gözlə.
az.UninstalledAll=%1 kompüterdən silindi.
az.UninstalledAndNeedsRestart=%1-un silinməsini bitirmək üçün kompüteri yenidən başlatmaq lazımdır.%n%nİndi yenidən başladılsın?
az.AdminPrivilegesRequired=Bu proqramı quraşdırmaq üçün administrator icazəsi lazımdır.
az.SetupAlreadyRunning=Quraşdırma artıq açıqdır.

[CustomMessages]
az.TaskDesktop=Masaüstündə qısayol yarat
en.TaskDesktop=Create a desktop shortcut
az.TaskAutostart=Windows açılanda avtomatik başla (saatın yanında, gizli)
en.TaskAutostart=Start automatically with Windows (hidden, next to the clock)
az.TaskFirewall=Windows Firewall icazəsi (digər cihazlar bu kompüterə qoşula bilsin)
en.TaskFirewall=Windows Firewall rule (so other devices can connect to this computer)
az.TaskTailscale=Tailscale-i yüklə və qur (internet üzərindən qoşulmaq üçün, ~30 MB)
en.TaskTailscale=Download and install Tailscale (to connect over the internet, ~30 MB)
az.GroupExtra=Əlavə:
en.GroupExtra=Extras:
az.LaunchApp=SamirBeam-u indi aç
en.LaunchApp=Launch SamirBeam now
az.TsDownloading=Tailscale yüklənir...
en.TsDownloading=Downloading Tailscale...
az.TsInstalling=Tailscale quraşdırılır...
en.TsInstalling=Installing Tailscale...
az.TsFailed=Tailscale avtomatik qurulmadı. Sonra tailscale.com/download saytından qura bilərsən.
en.TsFailed=Tailscale couldn't be installed automatically. You can install it later from tailscale.com/download.
az.TsSignIn=Tailscale quruldu. Saatın yanındakı Tailscale ikonuna bas və DİGƏR cihazlardakı eyni hesabla daxil ol.
en.TsSignIn=Tailscale is installed. Click the Tailscale icon next to the clock and sign in with the SAME account as your other devices.
az.UninstallKeep=Ayarlar saxlanılır (AppData\Roaming\SamirRemote) — yenidən qursan, hər şey yerində olacaq.
en.UninstallKeep=Settings are kept (AppData\Roaming\SamirRemote) — if you reinstall, everything will be back.

[Tasks]
Name: "desktopicon"; Description: "{cm:TaskDesktop}"; GroupDescription: "{cm:GroupExtra}"
Name: "autostart"; Description: "{cm:TaskAutostart}"; GroupDescription: "{cm:GroupExtra}"; Flags: unchecked
Name: "firewall"; Description: "{cm:TaskFirewall}"; GroupDescription: "{cm:GroupExtra}"
Name: "tailscale"; Description: "{cm:TaskTailscale}"; GroupDescription: "{cm:GroupExtra}"; Check: NeedTailscale

[Files]
Source: "{#SrcDir}\SamirBeam.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SrcDir}\OXU.txt"; DestDir: "{app}"; Flags: ignoreversion

[InstallDelete]
; the old "SamirBeam C#" shortcuts (versions up to 8.3, and the ones the program itself made)
Type: files; Name: "{autoprograms}\SamirBeam C#.lnk"
Type: files; Name: "{autodesktop}\SamirBeam C#.lnk"
Type: files; Name: "{userprograms}\SamirBeam C#.lnk"
Type: files; Name: "{userdesktop}\SamirBeam C#.lnk"

[Icons]
Name: "{autoprograms}\SamirBeam"; Filename: "{app}\SamirBeam.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\SamirBeam"; Filename: "{app}\SamirBeam.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Registry]
; the same value the program itself uses for "Start with Windows" — so only ONE SamirBeam starts with Windows
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "SamirRemote"; ValueData: """{app}\SamirBeam.exe"" --tray"; Tasks: autostart

[Run]
; firewall rules are matched by THIS program's path too — the Python SamirBeam's rule (same name) is left alone
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""SamirBeam C#"""; Flags: runhidden; Tasks: firewall
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""SamirBeam"" program=""{app}\SamirBeam.exe"""; Flags: runhidden; Tasks: firewall
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""SamirBeam"" dir=in action=allow program=""{app}\SamirBeam.exe"" enable=yes profile=any"; Flags: runhidden; Tasks: firewall
Filename: "{app}\SamirBeam.exe"; Description: "{cm:LaunchApp}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[UninstallRun]
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""SamirBeam C#"""; Flags: runhidden; RunOnceId: "DelFirewallOld"
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""SamirBeam"" program=""{app}\SamirBeam.exe"""; Flags: runhidden; RunOnceId: "DelFirewall"
; Administrator mode: remove ITS scheduled task (only if it starts this installation) and give Windows its secure UAC desktop back
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -Command ""$t = Get-ScheduledTask -TaskName 'SamirBeam' -ErrorAction SilentlyContinue; if ($t -and ($t.Actions | Where-Object {{ $_.Execute -like '*SamirBeam C#*' }})) {{ Unregister-ScheduledTask -TaskName 'SamirBeam' -Confirm:$false; Set-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System' -Name PromptOnSecureDesktop -Value 1 }"""; Flags: runhidden; RunOnceId: "DelAdminTask"

[Code]
function TailscaleInstalled(): Boolean;
begin
  Result := FileExists(ExpandConstant('{commonpf32}\Tailscale\tailscale.exe'));
  if (not Result) and IsWin64 then
    Result := FileExists(ExpandConstant('{commonpf64}\Tailscale\tailscale.exe'));
end;

function NeedTailscale(): Boolean;
begin
  Result := not TailscaleInstalled();
end;

procedure KillApp();
var
  rc: Integer;
begin
  // only THIS installation's SamirBeam.exe — the Python SamirBeam (same file name) is left alone
  Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
       '-NoProfile -Command "Get-Process SamirBeam -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq ''' +
       ExpandConstant('{app}\SamirBeam.exe') + ''' } | Stop-Process -Force"',
       '', SW_HIDE, ewWaitUntilTerminated, rc);
  Sleep(400);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  KillApp();
  Result := '';
end;

function InitializeUninstall(): Boolean;
begin
  KillApp();
  Result := True;
end;

procedure InstallTailscale();
var
  rc: Integer;
  f: String;
  ok: Boolean;
begin
  ok := False;
  try
    WizardForm.StatusLabel.Caption := CustomMessage('TsDownloading');
    DownloadTemporaryFile('https://pkgs.tailscale.com/stable/tailscale-setup-latest.exe', 'tailscale-setup.exe', '', nil);
    f := ExpandConstant('{tmp}\tailscale-setup.exe');
    WizardForm.StatusLabel.Caption := CustomMessage('TsInstalling');
    if Exec(f, '/quiet /norestart', '', SW_SHOW, ewWaitUntilTerminated, rc) then
      ok := (rc = 0) or (rc = 3010);
    if not ok then
      // the silent mode didn't work — show Tailscale's own installer window instead
      if Exec(f, '', '', SW_SHOW, ewWaitUntilTerminated, rc) then
        ok := TailscaleInstalled();
  except
    Log('Tailscale: ' + GetExceptionMessage);
  end;
  if ok or TailscaleInstalled() then
    MsgBox(CustomMessage('TsSignIn'), mbInformation, MB_OK)
  else
    MsgBox(CustomMessage('TsFailed'), mbError, MB_OK);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and WizardIsTaskSelected('tailscale') then
    InstallTailscale();
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  v: String;
begin
  if CurUninstallStep = usUninstall then begin
    // remove "start with Windows" only if it points to THIS program (not to the Python SamirBeam)
    if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'SamirRemote', v) then
      if Pos(Uppercase(ExpandConstant('{app}\SamirBeam.exe')), Uppercase(v)) > 0 then
        RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'SamirRemote');
  end;
  if (CurUninstallStep = usPostUninstall) and not UninstallSilent() then
    MsgBox(CustomMessage('UninstallKeep'), mbInformation, MB_OK);
end;
