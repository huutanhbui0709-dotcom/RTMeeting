; =============================================================================
; So Hop (RTMeeting) — Windows Installer Script (Inno Setup 6)
; Per-user install (%LocalAppData%\Programs\SoHop), zero Admin prompt required.
; =============================================================================

#ifndef SourceDir
  #define SourceDir "..\dist\SoHop-Portable"
#endif
#ifndef OutputName
  #define OutputName "SoHop-Setup-win-x64"
#endif
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif

[Setup]
AppId={{8F6D3F61-2C84-4B79-9E71-9E3A1C7C4B12}
AppName=Sổ Họp
AppVerName=Sổ Họp {#AppVersion}
AppVersion={#AppVersion}
AppPublisher=Sổ Họp
AppPublisherURL=https://rtmeeting.samnach52.workers.dev
AppSupportURL=https://rtmeeting.samnach52.workers.dev
DefaultDirName={autopf}\SoHop
DefaultGroupName=Sổ Họp
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupIconFile=..\desktop\RTMeeting.Tray\Assets\app.ico
UninstallDisplayIcon={app}\RTMeeting.Tray.exe
UninstallDisplayName=Sổ Họp
WizardStyle=modern
Compression=lzma2/fast
SolidCompression=yes
OutputDir=..\dist
OutputBaseFilename={#OutputName}
CloseApplications=no
RestartApplications=no

[Languages]
Name: "vietnamese"; MessagesFile: "compiler:Default.isl"

[Messages]
SetupAppTitle=Cài đặt Sổ Họp
SetupWindowTitle=Cài đặt %1
ButtonBack=< Quay lại
ButtonNext=Tiếp tục >
ButtonInstall=Cài đặt
ButtonOK=Đồng ý
ButtonCancel=Hủy
ButtonFinish=Hoàn tất
ButtonBrowse=Chọn thư mục...
ButtonYes=&Có
ButtonNo=&Không
ExitSetupTitle=Thoát trình cài đặt
ExitSetupMessage=Quá trình cài đặt chưa hoàn tất. Nếu thoát ngay bây giờ, ứng dụng sẽ chưa được cài đặt.%n%nBạn có chắc chắn muốn thoát không?
WelcomeLabel1=Chào mừng đến với trình cài đặt [name]
WelcomeLabel2=Trình hướng dẫn này sẽ cài đặt [name/ver] lên máy tính của bạn.%n%nSau khi cài đặt xong, chỉ cần đăng nhập bằng tài khoản Google là bạn có thể ghi âm, tóm tắt và chia sẻ cuộc họp cùng nhóm ngay lập tức.
ClickNext=Bấm Tiếp tục để tiếp tục, hoặc Hủy để thoát trình cài đặt.
WizardSelectDir=Chọn thư mục cài đặt
SelectDirDesc=Bạn muốn cài đặt [name] vào đâu?
SelectDirLabel3=Trình cài đặt sẽ cài [name] vào thư mục bên dưới.
SelectDirBrowseLabel=Để tiếp tục, bấm Tiếp tục. Nếu muốn chọn thư mục khác, bấm Chọn thư mục.
DiskSpaceGBLabel=Cần tối thiểu [gb] GB dung lượng trống trên ổ đĩa.
DiskSpaceMBLabel=Cần tối thiểu [mb] MB dung lượng trống trên ổ đĩa.
WizardSelectTasks=Chọn tác vụ bổ sung
SelectTasksDesc=Bạn muốn thực hiện thêm tác vụ nào?
SelectTasksLabel2=Chọn các tùy chọn bên dưới trước khi cài đặt [name], sau đó bấm Tiếp tục.
WizardReady=Sẵn sàng cài đặt
ReadyLabel1=Trình cài đặt đã sẵn sàng cài [name] lên máy tính của bạn.
ReadyLabel2a=Bấm Cài đặt để bắt đầu, hoặc bấm Quay lại để xem hay thay đổi thiết lập.
ReadyMemoDir=Thư mục đích:
ReadyMemoTasks=Tác vụ bổ sung:
WizardInstalling=Đang cài đặt...
InstallingLabel=Vui lòng chờ trong giây lát trong khi trình cài đặt sao chép [name] vào máy tính của bạn.
StatusExtractFiles=Đang giải nén tệp...
StatusCreateIcons=Đang tạo biểu tượng lối tắt...
StatusCreateIniEntries=Đang lưu cấu hình...
StatusCreateRegistryEntries=Đang hoàn tất đăng ký ứng dụng...
StatusUninstalling=Đang gỡ cài đặt %1...
FinishedHeadingLabel=Đã cài đặt xong [name]
FinishedLabelNoIcons=Đã hoàn tất cài đặt [name] trên máy tính của bạn.
FinishedLabel=Đã hoàn tất cài đặt [name] trên máy tính của bạn. Bạn có thể mở ứng dụng từ biểu tượng vừa tạo hoặc ở khay hệ thống.
ClickFinish=Bấm Hoàn tất để đóng trình cài đặt.
ConfirmUninstall=Bạn có chắc chắn muốn gỡ cài đặt hoàn toàn %1 và tất cả thành phần của ứng dụng không?
UninstallStatusLabel=Vui lòng chờ trong khi gỡ cài đặt %1 khỏi máy tính của bạn...
UninstalledAll=Đã gỡ cài đặt %1 thành công khỏi máy tính của bạn.

[Tasks]
Name: "desktopicon"; Description: "Tạo biểu tượng Sổ Họp ngoài màn hình nền (Desktop)"; GroupDescription: "Biểu tượng lối tắt:"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\Sổ Họp"; Filename: "{app}\RTMeeting.Tray.exe"; WorkingDir: "{app}"; IconFilename: "{app}\Assets\app.ico"
Name: "{autodesktop}\Sổ Họp"; Filename: "{app}\RTMeeting.Tray.exe"; WorkingDir: "{app}"; IconFilename: "{app}\Assets\app.ico"; Tasks: desktopicon

[Run]
Filename: "{app}\RTMeeting.Tray.exe"; WorkingDir: "{app}"; Description: "Mở Sổ Họp ngay sau khi cài đặt"; Flags: nowait postinstall skipifsilent

[Code]
procedure StopAppInInstallDir(const TargetDir: string);
var
  ResultCode: Integer;
  PsCmd: string;
  EscDir: string;
begin
  if not DirExists(TargetDir) then Exit;
  EscDir := TargetDir;
  StringChangeEx(EscDir, '''', '''''', True);
  PsCmd := '-NoProfile -ExecutionPolicy Bypass -Command "' +
    '$d = ''' + EscDir + '''; ' +
    'Get-CimInstance Win32_Process -Filter ''Name = ''''RTMeeting.Tray.exe'''''' -ErrorAction SilentlyContinue | ' +
    'Where-Object { $_.ExecutablePath -and $_.ExecutablePath.StartsWith($d, [System.StringComparison]::OrdinalIgnoreCase) } | ' +
    'ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }"';
  Exec('powershell.exe', PsCmd, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(400);
end;

function PrepareToInstall(var NeedsRestart: Boolean): string;
begin
  Result := '';
  StopAppInInstallDir(ExpandConstant('{app}'));
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  RunVal: string;
  AppDir: string;
begin
  if CurUninstallStep = usUninstall then
  begin
    AppDir := ExpandConstant('{app}');
    StopAppInInstallDir(AppDir);
    if RegQueryStringValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'RTMeeting', RunVal) then
    begin
      if Pos(Lowercase(AppDir), Lowercase(RunVal)) > 0 then
        RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'RTMeeting');
    end;
  end;
end;
