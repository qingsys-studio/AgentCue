@echo off
setlocal enabledelayedexpansion
chcp 65001 >nul
cd /d "%~dp0"

rem ===========================================================================
rem  build-installer.bat —— 一键构建 AgentCue 安装包（唯一构建入口）
rem
rem  产物：dist-installer\AgentCue-Setup-<版本>.exe
rem        中间目录 dist-installer\app\ 会在编译成功后自动删除，
rem        最终只留下一个可直接分发的安装包。
rem
rem  流程：
rem    1. 询问版本号（直接回车 = 默认 0.0.1）
rem    2. 自包含发布到临时暂存目录
rem    3. 探测 Inno Setup 编译器 ISCC.exe
rem    4. 编译安装包，随后清理暂存目录
rem
rem  退出码：
rem    0 = 安装包构建成功
rem    1 = 版本号非法 / dotnet publish 失败 / 安装脚本缺失
rem    2 = 未检测到 Inno Setup（暂存目录已清理）
rem    3 = ISCC 编译失败
rem ===========================================================================

rem --- 默认版本号（与 src\AgentCue.App\AgentCue.App.csproj 保持一致）----------
set "DEFAULT_VERSION=0.0.1"

set "STAGE_DIR=%~dp0dist-installer\app"
set "OUT_DIR=%~dp0dist-installer"
set "ISS_FILE=%~dp0installer\AgentCue.iss"

echo.
echo ============================================================
echo   AgentCue - 安装包构建
echo ============================================================
echo.

rem --- 1. 询问版本号 ---------------------------------------------------------
echo 请输入版本号（纯数字 3 段或 4 段，例如 0.0.1 或 1.2.3.4）。
echo 直接按回车使用默认值：%DEFAULT_VERSION%
echo.
set "APP_VERSION="
set /p "APP_VERSION=版本号: "

if not defined APP_VERSION set "APP_VERSION=%DEFAULT_VERSION%"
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
echo [1/3] 正在发布自包含程序到暂存目录 ...
if exist "%STAGE_DIR%" rmdir /s /q "%STAGE_DIR%"
mkdir "%STAGE_DIR%" >nul 2>&1

dotnet publish src/AgentCue.App/AgentCue.App.csproj ^
    -c Release ^
    -r win-x64 ^
    --self-contained true ^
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
echo [2/3] 正在探测 Inno Setup 编译器 ISCC.exe ...
set "ISCC="
call :find_iscc

if not defined ISCC goto :no_iscc

echo       已检测到：!ISCC!
echo.
echo [3/3] 正在编译安装包 ...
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
