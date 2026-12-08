; Nova 浏览器 · 安装包脚本（Inno Setup 6）
; 编译：ISCC.exe /DAppVersion=<版本号> NovaSetup.iss   （不传则用默认 1.0.0）
;       推荐用 scripts\build-installer.ps1（自动从 csproj 取版本、先发布目录版、再编译）
; 前置：先执行  ..\publish.ps1 -Dir   生成 ..\dist\Nova-Dir\
; 产物：..\dist\NovaSetup-<版本号>.exe

#define AppName "Nova 浏览器"
; 版本号由编译期注入（/DAppVersion=1.0.0）；未注入时回退默认，避免手动改两处
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#define AppPublisher "Nova"
#define AppExeName "Nova.exe"
#define SourceDir "..\dist\Nova-Dir"
#define IconFile "..\src\Nova.Browser\Assets\Nova.ico"

[Setup]
AppId={{B7C4E2A1-5D3F-4A8B-9C2E-1F6D8A3B5C70}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={sd}\Nova
DisableDirPage=no
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; 默认按用户权限安装（不弹 UAC），可装到 D:\Nova 等用户可写目录；
; 若用户改到 Program Files，向导会提示切换为“所有用户”（需管理员）。
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
CloseApplications=yes
RestartApplications=no
OutputDir=..\dist
OutputBaseFilename=NovaSetup-{#AppVersion}
SetupIconFile={#IconFile}

; 简体中文向导（语言文件与脚本同目录；官方安装包不含中文，需随附）
[Languages]
Name: "chinesesimplified"; MessagesFile: "ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式(&D)"; GroupDescription: "附加任务:"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{group}\卸载 {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Run]
; 注意：不要加 skipifsilent —— 全量更新是静默安装（/VERYSILENT），需装完自动重启 Nova，
; 否则更新后窗口关掉就再也不自动打开了。
; shellexec：鸿合等一体机上老版本 Nova 可能被系统策略/兼容标记要求提权，直接 CreateProcess 会
; 报「错误代码 740 请求的操作需要提升」；交给 ShellExecute 由系统自己决定是否弹 UAC。
Filename: "{app}\{#AppExeName}"; Description: "立即启动 {#AppName}"; Flags: nowait postinstall shellexec

[UninstallDelete]
; 卸载不删除用户数据（{app}\data：账号、卡片、书签、缓存），避免老师数据丢失；
; 如需彻底清除，手动删除安装目录即可。

[Code]
{ 接管"浏览"按钮：Inno 自带的目录对话框没有"新建文件夹"，
  这里改用带新建文件夹的 BrowseForFolder，方便老师自己进目录建安装文件夹。 }
procedure DirBrowseButtonClick(Sender: TObject);
var
  Dir: String;
begin
  Dir := WizardForm.DirEdit.Text;
  if BrowseForFolder('请选择 Nova 的安装文件夹：', Dir, True) then
    WizardForm.DirEdit.Text := Dir;
end;

procedure InitializeWizard();
var
  DefDir: String;
begin
  { 让程序与数据都不占 C 盘：首次安装时把默认目录建议为 D:\Nova；
    若是升级（Setup 已预填上次安装目录），则保持不动，避免擅自改变用户选过的位置。 }
  DefDir := AddBackslash(ExpandConstant('{sd}')) + 'Nova';
  if (CompareText(WizardForm.DirEdit.Text, DefDir) = 0) and DirExists('D:\') then
    WizardForm.DirEdit.Text := 'D:\Nova';

  { 让"浏览"按钮支持新建子目录 }
  WizardForm.DirBrowseButton.OnClick := @DirBrowseButtonClick;
end;

function InitializeUninstall(): Boolean;
begin
  Result := True;
end;

{ 卸载时清理 Nova 写入的注册表痕迹（来自"设为默认浏览器"，均为当前用户级 HKCU）。
  原则：只删属于 Nova 自己的键；http/https/.html/.htm 这类共享键，
  仅当当前仍指向 Nova 的 ProgID（NovaHTML）时才清，避免误伤用户后来设置的其它默认浏览器。
  不动 UserChoice（Windows 会自行提示重选），也不动 HKLM。 }
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  V: String;
begin
  if CurUninstallStep <> usUninstall then exit;

  { 1) Nova 独占键：连同子键整树删除 }
  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Clients\StartMenuInternet\Nova');
  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\NovaHTML');

  { 2) 应用登记：只删 Nova 这一个值，保留该键下的其它应用 }
  RegDeleteValue(HKCU, 'Software\RegisteredApplications', 'Nova');

  { 3) 协议 / 文件类型关联：仅当默认值仍为 NovaHTML 时才清 }
  if RegQueryStringValue(HKCU, 'Software\Classes\http', '', V) and (CompareText(V, 'NovaHTML') = 0) then
    RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\http');
  if RegQueryStringValue(HKCU, 'Software\Classes\https', '', V) and (CompareText(V, 'NovaHTML') = 0) then
    RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\https');
  if RegQueryStringValue(HKCU, 'Software\Classes\.html', '', V) and (CompareText(V, 'NovaHTML') = 0) then
    RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\.html');
  if RegQueryStringValue(HKCU, 'Software\Classes\.htm', '', V) and (CompareText(V, 'NovaHTML') = 0) then
    RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\.htm');
end;
