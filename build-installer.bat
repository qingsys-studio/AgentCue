@echo off
setlocal enabledelayedexpansion
chcp 65001 >nul
cd /d "%~dp0"

rem ===========================================================================
rem  build-installer.bat —— 一键构建 AgentCue 安装包（唯一构建入口）
rem
rem  产物：dist-installer\AgentCue-Setup-版本.exe
rem        中间目录 dist-installer\app\ 会在编译成功后自动删除，
rem        最终只留下一个可直接分发的安装包。
rem
rem  流程：
rem    1. 自动识别上一版（安装包先于 git tag 先于 csproj），建议版本号 = 上一版 +1
rem    2. 询问版本号（直接回车 = 建议值）
rem    3. 自包含 + ReadyToRun 发布到临时暂存目录（仍是目录发布，不打单文件）
rem    4. 对 Core / Routers / Collectors 做 Obfuscar 分层混淆
rem    5. 执行 AgentCue.App.exe --smoke-check，退出码非 0 则中止出包
rem    6. 探测 Inno Setup 编译器 ISCC.exe 并编译安装包，随后清理暂存目录
rem
rem  退出码：
rem    0 = 安装包构建成功
rem    1 = 版本号非法 / dotnet publish 失败 / 安装脚本缺失
rem    2 = 未检测到 Inno Setup（暂存目录已清理）
rem    3 = ISCC 编译失败
rem    4 = Obfuscar 混淆失败
rem    5 = 混淆后 --smoke-check 未通过（已中止出包）
rem ===========================================================================

rem --- 0. 自动识别上一版并 +1 ------------------------------------------------
rem 注意：OUT_DIR 必须在探测之前定义，:detect_from_setup_exe 依赖它定位历史安装包。
set "STAGE_DIR=%~dp0dist-installer\app"
set "OUT_DIR=%~dp0dist-installer"
set "ISS_FILE=%~dp0installer\AgentCue.iss"

call :detect_prev_version

if defined PREV_VERSION (
    call :bump_version "!PREV_VERSION!"
    set "SUGGESTED_VERSION=!BUMPED_VERSION!"
) else (
    rem 从未出过包：与 csproj、安装脚本的当前版本保持一致。
    set "SUGGESTED_VERSION=0.0.7"
)

echo.
echo ============================================================
echo   AgentCue - 安装包构建
echo ============================================================
echo.

rem --- 1. 询问版本号 ---------------------------------------------------------
if defined PREV_VERSION (
    echo 检测到上一个版本：!PREV_VERSION!
) else (
    echo 未检测到历史版本（首次构建）
)
echo 建议版本号：!SUGGESTED_VERSION!
echo.
echo 直接按回车使用建议值，或输入其它版本号（纯数字 3 段或 4 段）。
echo.
set "APP_VERSION="
set /p "APP_VERSION=版本号 [默认 !SUGGESTED_VERSION!]: "

if not defined APP_VERSION set "APP_VERSION=!SUGGESTED_VERSION!"
rem 去掉用户可能误粘的空格。
for /f "tokens=* delims= " %%A in ("!APP_VERSION!") do set "APP_VERSION=%%A"
set "APP_VERSION=!APP_VERSION: =!"

rem 校验：严格纯数字，3 段或 4 段（如 0.0.1 / 1.2.3.4）。
rem 刻意不支持 -beta 之类后缀：Inno Setup 的 AppVersion 只接受
rem x.y.z[.w] 形式的整数段，带后缀会直接编译失败。版本号还会拼进
rem 文件名与 ISCC 命令行，纯数字也天然挡住了引号/空格/斜杠等破坏性字符。
echo(!APP_VERSION!|findstr /R /C:"^[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*$" /C:"^[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*$" >nul
if errorlevel 1 (
    echo.
    echo [错误] 版本号格式非法："!APP_VERSION!"
    echo        只接受纯数字的 3 段或 4 段，例如 0.0.1 或 1.2.3.4
    echo.
    pause
    exit /b 1
)

rem 程序集与安装包的文件版本都要求四段（0.0.1 -^> 0.0.1.0）。
set "VERSION_INFO="
echo(!APP_VERSION!.|findstr /R /C:"^[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*\.$" >nul
if errorlevel 1 (
    set "VERSION_INFO=!APP_VERSION!.0"
) else (
    set "VERSION_INFO=!APP_VERSION!"
)

set "SETUP_FILE=%OUT_DIR%\AgentCue-Setup-!APP_VERSION!.exe"

echo.
echo   版本号：!APP_VERSION!
echo   输出  ：%SETUP_FILE%
echo.

echo ============================================================
echo   AgentCue !APP_VERSION! - 安装包构建
echo ============================================================
echo.

rem --- 0. 结束正在运行的进程，避免覆盖暂存目录时 Access denied ---------------
call :kill_running

rem --- 2. 自包含（非单文件）发布 ------------------------------------------
rem 刻意不使用 PublishSingleFile：单文件模式每次 --emit 都要先把
rem 70+MB 内容解压到临时目录，实测单次调用接近 2 秒，会明显拖慢
rem Cursor/Claude 的 stop 钩子。改为普通目录发布，由 Inno Setup
rem 统一做 LZMA2 压缩成一个安装包，运行期直接加载 DLL，无需解压。
echo [1/4] 正在发布自包含程序到暂存目录（PublishReadyToRun=true）...
if exist "%STAGE_DIR%" rmdir /s /q "%STAGE_DIR%"
mkdir "%STAGE_DIR%" >nul 2>&1

dotnet publish src/AgentCue.App/AgentCue.App.csproj ^
    -c Release ^
    -r win-x64 ^
    --self-contained true ^
    -p:PublishReadyToRun=true ^
    -p:Version=!APP_VERSION! ^
    -p:AssemblyVersion=!VERSION_INFO! ^
    -p:FileVersion=!VERSION_INFO! ^
    -p:DebugType=none ^
    -p:DebugSymbols=false ^
    -o "%STAGE_DIR%"

if errorlevel 1 (
    echo.
    echo [错误] dotnet publish 失败，无法继续构建安装包。
    call :cleanup_stage
    pause
    exit /b 1
)

rem 自包含产物必须包含主 exe 与依赖 DLL；缺少它会导致安装包内容不完整。
if not exist "%STAGE_DIR%\AgentCue.App.exe" (
    echo.
    echo [错误] 未找到 %STAGE_DIR%\AgentCue.App.exe
    call :cleanup_stage
    pause
    exit /b 1
)

rem 安装版绝不携带 portable.flag，否则数据会落在安装目录而不是 LocalAppData。
if exist "%STAGE_DIR%\portable.flag" del /q "%STAGE_DIR%\portable.flag" >nul 2>&1

rem 调试符号不随安装包分发。
if exist "%STAGE_DIR%\*.pdb" del /q "%STAGE_DIR%\*.pdb" >nul 2>&1

rem --- 2. Obfuscar 分层混淆三个核心 DLL ------------------------------------
rem ReadyToRun 本机映像与 IL 混淆不能共存：先把三个核心程序集重新编成纯 IL，
rem 覆盖暂存目录里的 ReadyToRun 副本，再就地混淆。App.exe 与其余程序集保持 ReadyToRun。
echo.
echo [2/4] 正在对 Core / Routers / Collectors 做分层混淆 ...
call :build_il_assembly src\AgentCue.Core\AgentCue.Core.csproj net10.0 AgentCue.Core.dll
if errorlevel 1 exit /b 4
call :build_il_assembly src\AgentCue.Routers\AgentCue.Routers.csproj net10.0 AgentCue.Routers.dll
if errorlevel 1 exit /b 4
call :build_il_assembly src\AgentCue.Collectors\AgentCue.Collectors.csproj net10.0 AgentCue.Collectors.dll
if errorlevel 1 exit /b 4

set "OBFUSCAR_DIR=%~dp0tools\obfuscar"
set "OBFUSCAR=%OBFUSCAR_DIR%\obfuscar.console.exe"
echo       正在安装 Obfuscar.GlobalTool 3.0.2 ...
dotnet tool uninstall Obfuscar.GlobalTool --tool-path "%OBFUSCAR_DIR%" >nul 2>&1
dotnet tool install Obfuscar.GlobalTool --version 3.0.2 --tool-path "%OBFUSCAR_DIR%"
if not exist "%OBFUSCAR%" (
    echo.
    echo [错误] 未能安装或找到 Obfuscar.Console：%OBFUSCAR%
    echo        请确认本机可以访问 NuGet，然后重试 build-installer.bat。
    pause
    exit /b 4
)

if exist "%OUT_DIR%\obfuscated" rmdir /s /q "%OUT_DIR%\obfuscated"
rem Obfuscar 3 不再接受 $(Var) 替换，这里把模板写成绝对路径后再调用。
powershell -NoProfile -ExecutionPolicy Bypass -Command "$xml=[IO.File]::ReadAllText('%~dp0tools\obfuscar.xml'); $xml=$xml.Replace('__INPATH__','%STAGE_DIR%'); $xml=$xml.Replace('__OUTPATH__','%OUT_DIR%\obfuscated'); [IO.File]::WriteAllText('%OUT_DIR%\obfuscar.runtime.xml',$xml)"
if errorlevel 1 (
    echo.
    echo [错误] 无法生成 Obfuscar 运行配置。
    pause
    exit /b 4
)
"%OBFUSCAR%" "%OUT_DIR%\obfuscar.runtime.xml"
if errorlevel 1 (
    echo.
    echo [错误] Obfuscar 混淆失败，已中止出包。
    pause
    exit /b 4
)

set "OBFUSCATED=%OUT_DIR%\obfuscated"
if not exist "%OBFUSCATED%\AgentCue.Core.dll" set "OBFUSCATED=%OUT_DIR%\obfuscated\app"
for %%D in (AgentCue.Core.dll AgentCue.Routers.dll AgentCue.Collectors.dll) do (
    if not exist "%OBFUSCATED%\%%D" (
        echo.
        echo [错误] 混淆输出中缺少 %%D
        pause
        exit /b 4
    )
    copy /y "%OBFUSCATED%\%%D" "%STAGE_DIR%\%%D" >nul
    if errorlevel 1 (
        echo.
        echo [错误] 无法用混淆后的 %%D 替换暂存目录中的副本。
        pause
        exit /b 4
    )
)
if exist "%OUT_DIR%\obfuscated" rmdir /s /q "%OUT_DIR%\obfuscated"
echo       已替换混淆后的 AgentCue.Core.dll / AgentCue.Routers.dll / AgentCue.Collectors.dll

rem --- 3. 混淆后无窗体冒烟。非 0 立刻中止，不调用 Inno Setup。 ------------
echo.
echo [3/4] 正在执行 --smoke-check ...
"%STAGE_DIR%\AgentCue.App.exe" --smoke-check
if errorlevel 1 (
    echo.
    echo [错误] --smoke-check 返回非 0，已中止出包。
    if exist "%STAGE_DIR%\smoke-check.log" type "%STAGE_DIR%\smoke-check.log"
    pause
    exit /b 5
)
if exist "%STAGE_DIR%\smoke-check.log" del /q "%STAGE_DIR%\smoke-check.log" >nul 2>&1
echo       --smoke-check 退出码 0

call :dir_size "%STAGE_DIR%"
echo       暂存目录总计：!DIR_SIZE_MB! MB

if not exist "%ISS_FILE%" (
    echo.
    echo [错误] 未找到安装脚本 %ISS_FILE%
    call :cleanup_stage
    pause
    exit /b 1
)

rem --- 3. 探测并调用 Inno Setup 编译器 ------------------------------------
echo.
echo [4/4] 正在探测 Inno Setup 编译器 ISCC.exe ...
set "ISCC="
call :find_iscc

if not defined ISCC goto :no_iscc

echo       已检测到：!ISCC!
echo.
echo       正在编译安装包 ...
if exist "%SETUP_FILE%" del /q "%SETUP_FILE%" >nul 2>&1

rem 通过 /D 把版本号传给 .iss，脚本内的 #ifndef 默认值仍作为兜底。
"!ISCC!" /DAppVersion=!APP_VERSION! /DVersionInfoVersion=!VERSION_INFO! "%ISS_FILE%"
if errorlevel 1 (
    echo.
    echo [错误] ISCC 编译失败，请查看上方编译器输出。
    call :cleanup_stage
    pause
    exit /b 3
)

if not exist "%SETUP_FILE%" (
    echo.
    echo [错误] 编译完成但未生成 %SETUP_FILE%
    call :cleanup_stage
    pause
    exit /b 3
)

rem 编译成功：删除 app\ 暂存目录，让输出目录只剩一个安装包。
call :cleanup_stage

rem 把这次用的版本号回写到 csproj。
rem 这一步很关键：脚本构建时是用 -p:Version 临时覆盖的，源文件里的
rem Version 节点不会自动改变。若不回写，下次在 IDE 或文件里看到的
rem 永远是那个写死的旧值，容易误以为版本号没生效。
call :sync_version_to_csproj

for %%F in ("%SETUP_FILE%") do set "SETUP_SIZE=%%~zF"
set /a SETUP_MB=!SETUP_SIZE! / 1048576

echo.
echo ============================================================
echo   构建成功
echo ============================================================
echo   安装包：%SETUP_FILE%
echo   大小  ：!SETUP_SIZE! 字节 ^(约 !SETUP_MB! MB^)
echo.
echo   特性：免管理员权限 / 按当前用户安装 / 自包含 .NET 运行时
echo   默认安装路径：%%LOCALAPPDATA%%\Programs\AgentCue  ^(安装时可自行更改^)
echo   数据路径：    %%LOCALAPPDATA%%\AgentCue  ^(卸载不会删除^)
echo ============================================================
echo.
explorer "%OUT_DIR%"
pause
exit /b 0

rem ===========================================================================
:no_iscc
echo.
echo ============================================================
echo   未检测到 Inno Setup 编译器 ISCC.exe
echo ============================================================
echo.
echo   如需生成安装包，请先安装 Inno Setup 6：
echo     https://jrsoftware.org/isdl.php
echo.
echo   安装后重新运行本脚本即可自动编译 installer\AgentCue.iss。
echo   若安装在非默认目录，可设置环境变量 ISCC 指向 ISCC.exe：
echo     set ISCC=^<你的Inno安装路径^>\ISCC.exe
echo ============================================================
echo.
call :cleanup_stage
pause
exit /b 2

rem ===========================================================================
rem  子过程
rem ===========================================================================

:detect_prev_version
rem 探测"上一个版本号"。优先级：
rem   1) dist-installer 目录下的 AgentCue-Setup-版本.exe，最贴近实际发布物
rem   2) git tag v版本，历史发布记录
rem   3) csproj 的 Version 节点，源码里声明的版本
rem 结果写入 PREV_VERSION；一个都没找到时保持未定义。
rem
rem 刻意不用 for /f 解析 exe 文件名：文件名里的 "." 会被当成分隔符，
rem 拆成 0 0 1 三段，拼回去既麻烦又容易错。
set "PREV_VERSION="
set "PREV_SOURCE="

call :detect_from_setup_exe
if defined PREV_VERSION exit /b 0

call :detect_from_git_tag
if defined PREV_VERSION exit /b 0

call :detect_from_csproj
exit /b 0

:detect_from_setup_exe
rem 遍历已产出的安装包，取版本号最大的那个（不依赖文件时间顺序）。
if not exist "%OUT_DIR%\AgentCue-Setup-*.exe" exit /b 0
for %%F in ("%OUT_DIR%\AgentCue-Setup-*.exe") do (
    set "NAME=%%~nF"
    set "VER=!NAME:AgentCue-Setup-=!"
    rem 只接受纯数字 3/4 段，挡掉 1.2.3-beta 这类历史命名。
    set "VALID="
    echo(!VER!|findstr /R /C:"^[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*$" /C:"^[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*$" >nul
    if not errorlevel 1 set "VALID=1"
    if defined VALID (
        if not defined PREV_VERSION (
            set "PREV_VERSION=!VER!"
        ) else (
            call :compare_version "!VER!" "!PREV_VERSION!"
            if !CMP_RESULT! GTR 0 set "PREV_VERSION=!VER!"
        )
    )
)
if defined PREV_VERSION set "PREV_SOURCE=安装包"
exit /b 0

:detect_from_git_tag
where git >nul 2>&1
if errorlevel 1 exit /b 0
for /f "delims=" %%T in ('git tag -l "v*" 2^>nul') do (
    set "VER=%%T"
    set "VER=!VER:v=!"
    set "VALID="
    echo(!VER!|findstr /R /C:"^[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*$" /C:"^[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*$" >nul
    if not errorlevel 1 set "VALID=1"
    if defined VALID (
        if not defined PREV_VERSION (
            set "PREV_VERSION=!VER!"
        ) else (
            call :compare_version "!VER!" "!PREV_VERSION!"
            if !CMP_RESULT! GTR 0 set "PREV_VERSION=!VER!"
        )
    )
)
if defined PREV_VERSION set "PREV_SOURCE=git tag"
exit /b 0

:detect_from_csproj
rem 从 csproj 的 Version 节点读取；找不到就放弃。
set "CSPROJ=%~dp0src\AgentCue.App\AgentCue.App.csproj"
if not exist "%CSPROJ%" exit /b 0
for /f "tokens=2 delims=<>" %%V in ('findstr /R /C:"<Version>[0-9]" "%CSPROJ%" 2^>nul') do (
    set "VER=%%V"
    echo(!VER!|findstr /R /C:"^[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*$" /C:"^[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*$" >nul
    if not errorlevel 1 (
        if not defined PREV_VERSION (
            set "PREV_VERSION=!VER!"
            set "PREV_SOURCE=csproj"
        )
    )
)
exit /b 0

:bump_version
rem 把 "1.2.3" 自增成 "1.2.4"；四段式则自增最后一段（1.2.3.4 -^> 1.2.3.5）。
rem 结果写入 BUMPED_VERSION。
rem for 的循环变量必须用字母（如 A/B/C），不能用数字：
rem 数字形式会被 cmd 当成批处理的位置参数，行为不可靠。
set "BUMPED_VERSION=0.0.7"
set "_A="
set "_B="
set "_C="
set "_D="
for /f "tokens=1,2,3,4 delims=." %%A in ("%~1") do (
    set "_A=%%A"
    set "_B=%%B"
    set "_C=%%C"
    set "_D=%%D"
)
if not defined _A exit /b 0
if not defined _B exit /b 0
if not defined _C exit /b 0
if defined _D (
    set /a _D+=1
    set "BUMPED_VERSION=!_A!.!_B!.!_C!.!_D!"
) else (
    set /a _C+=1
    set "BUMPED_VERSION=!_A!.!_B!.!_C!"
)
exit /b 0

:compare_version
rem 比较两个版本号大小，结果写入 CMP_RESULT：1=第一个大，0=相等，-1=第一个小。
set "CMP_RESULT=0"
set "_P1A=" & set "_P1B=" & set "_P1C=" & set "_P1D="
set "_P2A=" & set "_P2B=" & set "_P2C=" & set "_P2D="
for /f "tokens=1,2,3,4 delims=." %%A in ("%~1") do (
    set "_P1A=%%A" & set "_P1B=%%B" & set "_P1C=%%C" & set "_P1D=%%D"
)
for /f "tokens=1,2,3,4 delims=." %%A in ("%~2") do (
    set "_P2A=%%A" & set "_P2B=%%B" & set "_P2C=%%C" & set "_P2D=%%D"
)
if not defined _P1D set "_P1D=0"
if not defined _P2D set "_P2D=0"
set /a _N1A=_P1A+0 & set /a _N2A=_P2A+0
set /a _N1B=_P1B+0 & set /a _N2B=_P2B+0
set /a _N1C=_P1C+0 & set /a _N2C=_P2C+0
set /a _N1D=_P1D+0 & set /a _N2D=_P2D+0
if !_N1A! NEQ !_N2A! (
    if !_N1A! GTR !_N2A! (set "CMP_RESULT=1") else (set "CMP_RESULT=-1")
    exit /b 0
)
if !_N1B! NEQ !_N2B! (
    if !_N1B! GTR !_N2B! (set "CMP_RESULT=1") else (set "CMP_RESULT=-1")
    exit /b 0
)
if !_N1C! NEQ !_N2C! (
    if !_N1C! GTR !_N2C! (set "CMP_RESULT=1") else (set "CMP_RESULT=-1")
    exit /b 0
)
if !_N1D! NEQ !_N2D! (
    if !_N1D! GTR !_N2D! (set "CMP_RESULT=1") else (set "CMP_RESULT=-1")
)
exit /b 0

:build_il_assembly
rem 把单个核心程序集编成不含 ReadyToRun 的纯 IL，并覆盖暂存目录中的同名 DLL。
rem %1 = 相对 csproj 路径，%2 = 目标框架目录名，%3 = DLL 文件名。
dotnet build "%~dp0%~1" -c Release -p:PublishReadyToRun=false --no-incremental -v q --nologo
if errorlevel 1 (
    echo.
    echo [错误] 纯 IL 编译失败：%~1
    pause
    exit /b 1
)
set "IL_DLL=%~dp1bin\Release\%~2\%~3"
if not exist "!IL_DLL!" (
    echo.
    echo [错误] 未找到纯 IL 产物 !IL_DLL!
    pause
    exit /b 1
)
copy /y "!IL_DLL!" "%STAGE_DIR%\%~3" >nul
if errorlevel 1 (
    echo.
    echo [错误] 无法覆盖暂存目录中的 %~3
    pause
    exit /b 1
)
exit /b 0

:sync_version_to_csproj
rem 把本次构建的版本号写回 csproj 的 Version 三个节点。
rem 构建时用的是命令行参数临时覆盖，源文件本身不会变，所以必须显式回写；
rem 否则下次打开项目看到的仍是写死的旧值，容易误判成版本号没生效。
rem csproj 原本是 UTF-8 带 BOM，这里用 UTF8Encoding(true) 原样保留。
rem 本段注释不含重定向与管道符号，避免 cmd 提前解析。
set "CSPROJ=%~dp0src\AgentCue.App\AgentCue.App.csproj"
if not exist "!CSPROJ!" exit /b 0

powershell -NoProfile -ExecutionPolicy Bypass -Command "$p='!CSPROJ!'; $v='!APP_VERSION!'; $vi='!VERSION_INFO!'; $c=[IO.File]::ReadAllText($p); $o=$c; $c=[Regex]::Replace($c,'<Version>[\s\S]*?</Version>','<Version>'+$v+'</Version>'); $c=[Regex]::Replace($c,'<AssemblyVersion>[\s\S]*?</AssemblyVersion>','<AssemblyVersion>'+$vi+'</AssemblyVersion>'); $c=[Regex]::Replace($c,'<FileVersion>[\s\S]*?</FileVersion>','<FileVersion>'+$vi+'</FileVersion>'); if ($c -ne $o) { [IO.File]::WriteAllText($p,$c,(New-Object Text.UTF8Encoding($true))); Write-Host ('      已同步 csproj 版本号: ' + $v) } else { Write-Host '      csproj 版本号已是当前值' }" 2>nul
exit /b 0

:find_iscc
rem 1) 显式环境变量优先（允许用户自定义任意安装位置）
if defined ISCC if exist "%ISCC%" exit /b 0

rem 2) PATH 中查找
for /f "delims=" %%P in ('where ISCC.exe 2^>nul') do (
    set "ISCC=%%P"
    exit /b 0
)

rem 3) 常见安装位置
for %%D in (
    "%ProgramFiles(x86)%\Inno Setup 6"
    "%ProgramFiles%\Inno Setup 6"
    "%LOCALAPPDATA%\Programs\Inno Setup 6"
    "%ProgramFiles(x86)%\Inno Setup 5"
    "%ProgramFiles%\Inno Setup 5"
) do (
    if exist "%%~D\ISCC.exe" (
        set "ISCC=%%~D\ISCC.exe"
        exit /b 0
    )
)

rem 4) 注册表兜底
for /f "tokens=2,*" %%A in ('reg query "HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1" /v InstallLocation 2^>nul ^| find /i "InstallLocation"') do (
    if exist "%%BISCC.exe" (
        set "ISCC=%%BISCC.exe"
        exit /b 0
    )
)
for /f "tokens=2,*" %%A in ('reg query "HKLM\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1" /v InstallLocation 2^>nul ^| find /i "InstallLocation"') do (
    if exist "%%BISCC.exe" (
        set "ISCC=%%BISCC.exe"
        exit /b 0
    )
)
exit /b 0

:cleanup_stage
rem 删除 app\ 暂存目录：安装包已生成，中间文件不再需要。
if exist "%STAGE_DIR%" (
    rmdir /s /q "%STAGE_DIR%" >nul 2>&1
)
exit /b 0

:dir_size
rem 计算目录总占用（MB），结果写入 DIR_SIZE_MB
set "DIR_SIZE_MB=0"
if not exist "%~1" exit /b 0
set /a DIR_SIZE_KB=0
for /r "%~1" %%F in (*) do set /a DIR_SIZE_KB+=%%~zF / 1024
set /a DIR_SIZE_MB=!DIR_SIZE_KB! / 1024
exit /b 0

:kill_running
tasklist /FI "IMAGENAME eq AgentCue.App.exe" 2>nul | find /I "AgentCue.App.exe" >nul
if errorlevel 1 exit /b 0

echo 检测到 AgentCue.App.exe 正在运行，正在结束进程...
taskkill /f /im AgentCue.App.exe >nul 2>&1

rem 轮询等待进程真正退出，避免热覆盖时 Access denied（最多 5 秒）。
rem 用 ping 而非 timeout：timeout 在输入被重定向时会直接报错退出。
set "STILL_RUNNING=1"
for /L %%I in (1,1,5) do (
    if "!STILL_RUNNING!"=="1" (
        ping -n 2 127.0.0.1 >nul 2>&1
        tasklist /FI "IMAGENAME eq AgentCue.App.exe" 2>nul | find /I "AgentCue.App.exe" >nul
        if errorlevel 1 (
            set "STILL_RUNNING=0"
        ) else (
            echo   等待进程退出... ^(%%I/5^)
        )
    )
)
if "!STILL_RUNNING!"=="1" (
    echo 警告：AgentCue.App.exe 仍在运行，发布可能失败。
) else (
    echo 进程已退出，继续构建。
)
exit /b 0
