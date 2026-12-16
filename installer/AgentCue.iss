; ============================================================================
;  AgentCue 标准 Windows 安装包脚本（Inno Setup 6）
;
;  设计要点：
;   1. PrivilegesRequired=lowest —— 全程免管理员权限，按当前用户安装。
;   2. DefaultDirName={localappdata}\Programs\AgentCue —— 彻底避开
;      Program Files 的写入/虚拟化问题。
;   3. 程序自身数据不在 {app} 下，而是 %LOCALAPPDATA%\AgentCue
;      （config\rules.json 与 data\*）。安装/卸载都不会碰用户数据。
;   4. 安装前与卸载前都会结束正在运行的 AgentCue.App.exe，避免文件占用。
;   5. 卸载时自动清理 HKCU\...\Run\AgentCue 自启项，并询问是否清空
;      安装目录残留。
;
;  编译方式：ISCC.exe installer\AgentCue.iss
;  或直接运行仓库根目录的 build-installer.bat
; ============================================================================

#define AppName "AgentCue"

; 版本号支持构建时覆盖：
;   ISCC.exe /DAppVersion=0.1.2 /DVersionInfoVersion=0.1.2.0 installer\AgentCue.iss
; 未传入时回落到这里的默认值（仓库单一事实来源）。
#ifndef AppVersion
  #define AppVersion "0.0.7"
#endif
#ifndef VersionInfoVersion
  #define VersionInfoVersion "0.0.7.0"
#endif
#define AppPublisher "QingSys"
#define AppExeName "AgentCue.App.exe"
#define AppId "{{8E4B2B5A-6C3D-4F1E-9A72-5D0C3E7B91A4}"

[Setup]
AppId={#AppId}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL=https://qingsys.com
AppSupportURL=https://qingsys.com
AppUpdatesURL=https://qingsys.com
VersionInfoVersion={#VersionInfoVersion}
VersionInfoCompany=QingSys
VersionInfoCopyright=Copyright © 2026 QingSys. All rights reserved.
VersionInfoDescription={#AppName} 安装程序
VersionInfoProductName={#AppName}
VersionInfoProductVersion={#VersionInfoVersion}

; 免管理员权限，按当前用户安装。
PrivilegesRequired=lowest

; 安装到当前用户的本地程序目录。
DefaultDirName={localappdata}\Programs\{#AppName}
; 始终显示「选择目标位置」页：升级安装时若沿用旧路径，用户会看不到安装位置、
; 也无法改到新目录（此前的“安装路径没了”即由此引起）。
DisableDirPage=no
; 不预填上次安装目录，默认值固定为 DefaultDirName，避免旧路径（如 D:\soft\...）被静默继承。
UsePreviousAppDir=no
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
AllowNoIcons=yes

; 面向普通用户：不做任何会触发 UAC 或改变系统关联的操作。
ChangesAssociations=no
ChangesEnvironment=no
CloseApplications=no
RestartApplications=no

; 目标机器仅需 x64 Windows 10/11，无需预装 .NET 运行时（自包含发布）。
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0

OutputDir=..\dist-installer
OutputBaseFilename={#AppName}-Setup-{#AppVersion}
; 安装包自身、安装向导、控制面板"程序和功能"里的图标。
SetupIconFile=..\src\AgentCue.App\Assets\AgentCue.ico
Compression=lzma2/ultra64
SolidCompression=yes
InternalCompressLevel=max
WizardStyle=modern
ShowLanguageDialog=auto
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\{#AppExeName}
SetupLogging=yes

[Languages]
; 简体中文优先（中文系统默认选中），英文作为回退。
; ChineseSimplified.isl 为社区维护的官方语言包，随仓库一并提供，
; 避免开发者本机缺少该文件导致编译失败；来源与维护者见该文件头部注释。
Name: "chinesesimplified"; MessagesFile: "Languages\ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
chinesesimplified.KillFailed=无法结束正在运行的 AgentCue.App.exe。请从系统托盘退出 AgentCue 后重试。
english.KillFailed=Unable to stop the running AgentCue.App.exe. Please exit AgentCue from the tray and try again.
chinesesimplified.CleanupPrompt=安装目录中还残留以下文件：%n%1%n%n是否删除该目录？%n（用户配置与队列数据位于 %%LOCALAPPDATA%%\AgentCue，不会被删除。）
english.CleanupPrompt=The install directory still contains these files:%n%1%n%nDelete this directory?%n(Your configuration and queue data under %%LOCALAPPDATA%%\AgentCue will be kept.)
chinesesimplified.LaunchAfterInstall=立即启动 AgentCue
english.LaunchAfterInstall=Launch AgentCue now

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; 自包含（非单文件）产物：目录内包含主 exe 与全部依赖 DLL，
; 由 Inno Setup 统一 LZMA2 压缩成单个安装包，运行期无需解压。
; 排除 portable.flag：安装版必须使用 %LOCALAPPDATA%\AgentCue 作为数据根目录。
; 排除调试符号：绝不随分发包外泄。
Source: "..\dist-installer\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "portable.flag,*.pdb"
Source: "..\COPYRIGHT.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
; 显式指定 IconFilename：快捷方式直接读 exe 内嵌图标，
; 避免个别系统上 shell 缓存导致快捷方式显示为空白。
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#AppExeName}"; Comment: "AI 任务完成提醒"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#AppExeName}"; Comment: "AI 任务完成提醒"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchAfterInstall}"; WorkingDir: "{app}"; Flags: nowait postinstall skipifsilent

[Registry]
; ValueType: none 表示安装时不写该值，仅在卸载时删除它。
; 用途：清掉托盘菜单可能开启过的开机自启项，避免卸载后残留指向已删除 exe 的死链。
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "AgentCue"; Flags: uninsdeletevalue

[UninstallRun]
; 卸载删除文件之前，先把挂进外部工具的钩子摘掉。
; 否则 Cursor / Claude / Codex / OpenCode 会保留指向已删除 exe 的命令，
; 每次任务完成都尝试启动一个不存在的程序（OpenCode 还会抛 spawn ENOENT）。
; 该子命令只移除带 AgentCue 标识的条目，用户自有配置不受影响；异常内部吞掉，永远 0 退出。
Filename: "{app}\{#AppExeName}"; Parameters: "--uninstall-hooks"; Flags: runhidden waituntilterminated; RunOnceId: "AgentCueCleanupHooks"

[UninstallDelete]
; 只清理安装器自己产生的痕迹。
; 刻意不在此处删除 {app}\data：万一用户手动放过 portable.flag 让数据落在安装目录，
; 静默删除等于抹掉用户的队列历史。真正的目录残留交给卸载结束后的询问式清理。
Type: files; Name: "{app}\portable.flag"

[Code]
const
  AgentCueExe = '{#AppExeName}';

  { 与 SingleInstanceManager 中的互斥体名保持一致：
    探测到它即说明托盘主进程仍在运行，此时覆盖文件会 Access denied。 }
  AgentCueMutexes = 'Global\AgentCue.SingleInstance,Local\AgentCue.SingleInstance';

  KillPollCount = 24;   { 24 x 250ms = 最多等待 6 秒 }

{ 是否仍有 AgentCue.App.exe 在运行。 }
function IsAgentCueRunning(): Boolean;
begin
  Result := CheckForMutexes(AgentCueMutexes);
end;

{
  结束正在运行的 AgentCue.App.exe。
  优先 taskkill（可一并结束 --emit 短命子进程），再轮询互斥体确认真正退出，
  避免"进程已发出退出信号但文件仍被占用"的竞态。
}
function TerminateAgentCue(const Phase: String): Boolean;
var
  ResultCode: Integer;
  Attempt: Integer;
begin
  if not IsAgentCueRunning() then
  begin
    Log(Phase + ': AgentCue is not running, nothing to terminate.');
    Result := True;
    Exit;
  end;

  Log(Phase + ': ' + AgentCueExe + ' detected, sending taskkill.');
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /T /IM ' + AgentCueExe,
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Log(Phase + ': taskkill exit code = ' + IntToStr(ResultCode));

  for Attempt := 1 to KillPollCount do
  begin
    Sleep(250);
    if not IsAgentCueRunning() then
    begin
      Log(Phase + ': ' + AgentCueExe + ' exited after ' + IntToStr(Attempt) + ' poll(s).');
      Result := True;
      Exit;
    end;
  end;

  Log(Phase + ': ' + AgentCueExe + ' still running after ' + IntToStr(KillPollCount) + ' poll(s).');
  Result := False;
end;

{
  安装前钩子：文件即将写入前先确保旧版本退出。
  返回空字符串表示继续，返回非空字符串则中止安装并把它显示为错误。
}
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if not TerminateAgentCue('install') then
  begin
    Result := CustomMessage('KillFailed');
  end;
end;

{
  卸载阶段：
    usUninstall     —— 文件删除前先结束进程；
    usPostUninstall —— 若安装目录仍有残留，询问用户是否清空
                       （静默卸载无法弹窗，直接清理）。
}
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  LeftoverDir: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    TerminateAgentCue('uninstall');
  end
  else if CurUninstallStep = usPostUninstall then
  begin
    LeftoverDir := ExpandConstant('{app}');
    if not DirExists(LeftoverDir) then
    begin
      Exit;
    end;

    { 静默卸载（/SILENT、/VERYSILENT、受管部署）不能弹窗，按"清理"处理；
      注意：卸载阶段不可调用 WizardSilent（会抛异常），必须用 UninstallSilent。
      用户数据在 %LOCALAPPDATA%\AgentCue，不受此处影响。 }
    if UninstallSilent then
    begin
      Log('uninstall: silent mode, removing leftover directory ' + LeftoverDir);
      DelTree(LeftoverDir, True, True, True);
      Exit;
    end;

    if MsgBox(
         FmtMessage(CustomMessage('CleanupPrompt'), [LeftoverDir]),
         mbConfirmation, MB_YESNO) = IDYES then
    begin
      Log('uninstall: removing leftover install directory ' + LeftoverDir);
      DelTree(LeftoverDir, True, True, True);
    end
    else
    begin
      Log('uninstall: user chose to keep ' + LeftoverDir);
    end;
  end;
end;
