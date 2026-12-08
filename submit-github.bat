@echo off
setlocal enabledelayedexpansion
chcp 65001 >nul
cd /d "%~dp0"

rem ===========================================================================
rem  submit-github.bat —— 提交并推送到 GitHub
rem
rem  流程：
rem    1. 校验 git 环境与仓库状态
rem    2. 若配置缺失则自动添加 origin 远端
rem    3. 显示待提交文件清单，要求输入提交摘要
rem    4. add -A + commit + 打版本 tag
rem    5. push 分支与 tag
rem
rem  版本 tag 取自 dist-installer 里最新的安装包（与出包版本保持一致）。
rem  若没有安装包，则回退到 csproj 的 Version 节点。
rem
rem  退出码：
rem    0 = 提交并推送成功
rem    1 = git 环境异常 / 没有可提交的内容 / 用户取消
rem    2 = commit 失败
rem    3 = push 失败（凭据缺失或网络问题）
rem ===========================================================================

set "REMOTE_NAME=origin"
set "REMOTE_URL=https://github.com/qingsys-studio/AgentCue.git"
set "OUT_DIR=%~dp0dist-installer"

echo.
echo ============================================================
echo   AgentCue - 提交并推送 GitHub
echo ============================================================
echo.

rem --- 1. 校验 git 环境 ------------------------------------------------------
where git >nul 2>&1
if errorlevel 1 (
    echo [错误] 未找到 git 命令，请先安装 Git for Windows。
    echo        https://git-scm.com/download/win
    pause
    exit /b 1
)

git rev-parse --git-dir >nul 2>&1
if errorlevel 1 (
    echo [错误] 当前目录不是 git 仓库：%~dp0
    pause
    exit /b 1
)

rem --- 2. 分支与远端 ---------------------------------------------------------
for /f "delims=" %%B in ('git rev-parse --abbrev-ref HEAD 2^>nul') do set "BRANCH=%%B"
if not defined BRANCH (
    echo [错误] 无法确定当前分支。
    pause
    exit /b 1
)

echo 当前分支：!BRANCH!

git remote get-url %REMOTE_NAME% >nul 2>&1
if errorlevel 1 (
    echo 未检测到远端 %REMOTE_NAME%，正在添加：
    echo   %REMOTE_NAME% -^> %REMOTE_URL%
    git remote add %REMOTE_NAME% "%REMOTE_URL%"
    if errorlevel 1 (
        echo [错误] 添加远端失败。
        pause
        exit /b 1
    )
) else (
    for /f "delims=" %%U in ('git remote get-url %REMOTE_NAME% 2^>nul') do set "CURRENT_URL=%%U"
    echo 远端 %REMOTE_NAME%：!CURRENT_URL!
)

rem --- 3. 待提交内容 ---------------------------------------------------------
echo.
echo --- 待提交的变更 ---
set "CHANGE_COUNT=0"
for /f "delims=" %%F in ('git status --porcelain 2^>nul') do (
    echo   %%F
    set /a CHANGE_COUNT+=1
)

if !CHANGE_COUNT! EQU 0 (
    echo   ^(工作区干净，没有需要提交的改动^)
    echo.
    echo 是否只推送已有提交到 GitHub？
    choice /C YN /N /M "仅推送 [Y/N]: "
    if errorlevel 2 (
        echo 已取消。
        pause
        exit /b 1
    )
    goto :push_only
)

rem --- 4. 提交摘要 -----------------------------------------------------------
echo.
echo 请输入本次提交摘要（必填，建议中文简要描述改动内容）。
echo 脚本会在摘要后自动附加版本号，例如 "修复xxx (v0.0.2)"。
echo.
set "COMMIT_SUMMARY="
set /p "COMMIT_SUMMARY=提交摘要: "

if not defined COMMIT_SUMMARY (
    echo.
    echo [错误] 提交摘要不能为空。
    pause
    exit /b 1
)
rem 去掉可能误粘的首尾空格。
for /f "tokens=* delims= " %%S in ("!COMMIT_SUMMARY!") do set "COMMIT_SUMMARY=%%S"

rem --- 探测版本号（用于 tag 与提交信息）------------------------------------
call :detect_version
if not defined VERSION (
    echo.
    echo [警告] 未能识别版本号（既无安装包也无 csproj 版本），将跳过打 tag。
)

echo.
echo ============================================================
echo   即将执行
echo ============================================================
echo   分支    ：!BRANCH!
echo   摘要    ：!COMMIT_SUMMARY!
if defined VERSION echo   版本 tag：v!VERSION!
echo   变更数  ：!CHANGE_COUNT!
echo ============================================================
echo.
choice /C YN /N /M "确认提交并推送 [Y/N]: "
if errorlevel 2 (
    echo 已取消。
    pause
    exit /b 1
)

rem --- 5. add + commit -------------------------------------------------------
echo.
echo [1/3] 暂存全部变更 ...
git add -A
if errorlevel 1 (
    echo [错误] git add 失败。
    pause
    exit /b 2
)

set "COMMIT_MSG=!COMMIT_SUMMARY!"
if defined VERSION set "COMMIT_MSG=!COMMIT_MSG! (v!VERSION!)"

echo [2/3] 创建提交 ...
git commit -m "!COMMIT_MSG!"
if errorlevel 1 (
    echo.
    echo [错误] git commit 失败，请检查上方输出。
    pause
    exit /b 2
)

rem --- 打 tag（已存在则跳过，不覆盖历史发布标记）----------------------------
if defined VERSION (
    git rev-parse "v!VERSION!" >nul 2>&1
    if errorlevel 1 (
        echo       创建 tag v!VERSION!
        git tag -a "v!VERSION!" -m "AgentCue v!VERSION!"
    ) else (
        echo       tag v!VERSION! 已存在，跳过
    )
)

rem --- 6. push ---------------------------------------------------------------
echo [3/3] 推送到 %REMOTE_NAME% ...
git push -u %REMOTE_NAME% "!BRANCH!"
if errorlevel 1 goto :push_failed

if defined VERSION (
    echo       推送 tag v!VERSION! ...
    git push %REMOTE_NAME% "v!VERSION!"
    if errorlevel 1 (
        echo.
        echo [警告] tag 推送失败，但分支已推送成功。
        echo        可稍后手动执行：git push %REMOTE_NAME% v!VERSION!
    )
)

echo.
echo ============================================================
echo   提交并推送成功
echo ============================================================
echo   分支：!BRANCH!
if defined VERSION echo   tag ：v!VERSION!
echo ============================================================
echo.
pause
exit /b 0

rem ===========================================================================
:push_only
echo.
echo [1/1] 推送到 %REMOTE_NAME% ...
git push -u %REMOTE_NAME% "!BRANCH!"
if errorlevel 1 goto :push_failed
echo.
echo 推送成功。
echo.
pause
exit /b 0

rem ===========================================================================
:push_failed
echo.
echo ============================================================
echo   [错误] git push 失败
echo ============================================================
echo.
echo 常见原因：
echo   1. 未配置 GitHub 凭据  ^(推荐用 Git Credential Manager，
echo      首次 push 会弹出浏览器登录^)
echo   2. 仓库地址错误或没有推送权限：
echo      %REMOTE_URL%
echo   3. 远端已有新提交，需要先拉取：
echo      git pull --rebase %REMOTE_NAME% !BRANCH!
echo.
echo 提交本身已成功保存到本地，不会丢失。
echo ============================================================
echo.
pause
exit /b 3

rem ===========================================================================
rem  子过程
rem ===========================================================================

:detect_version
rem 探测版本号，结果写入 VERSION。优先级：
rem   1) dist-installer 里最新的安装包（与出包版本一致）
rem   2) csproj 的 Version 节点
rem 刻意不用 for /f 解析文件名（"." 会被当分隔符），改用字符串替换。
set "VERSION="

if exist "%OUT_DIR%\AgentCue-Setup-*.exe" (
    for %%F in ("%OUT_DIR%\AgentCue-Setup-*.exe") do (
        set "NAME=%%~nF"
        set "VER=!NAME:AgentCue-Setup-=!"
        echo(!VER!|findstr /R /C:"^[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*$" /C:"^[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*$" >nul
        if not errorlevel 1 (
            if not defined VERSION (
                set "VERSION=!VER!"
            ) else (
                call :compare_version "!VER!" "!VERSION!"
                if !CMP_RESULT! GTR 0 set "VERSION=!VER!"
            )
        )
    )
)
if defined VERSION exit /b 0

set "CSPROJ=%~dp0src\AgentCue.App\AgentCue.App.csproj"
if not exist "%CSPROJ%" exit /b 0
for /f "tokens=2 delims=<>" %%V in ('findstr /R /C:"<Version>[0-9]" "%CSPROJ%" 2^>nul') do (
    set "VER=%%V"
    echo(!VER!|findstr /R /C:"^[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*$" /C:"^[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*$" >nul
    if not errorlevel 1 if not defined VERSION set "VERSION=!VER!"
)
exit /b 0

:compare_version
rem 比较两个版本号，结果写入 CMP_RESULT：1=第一个大，0=相等，-1=第一个小。
rem for 变量必须用字母：数字形式会被当成批处理位置参数。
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
