@echo off
setlocal enabledelayedexpansion
chcp 65001 >nul
cd /d "%~dp0"

rem 保留 dist\config、dist\data、dist\scripts，重复打包不删除运行期数据
tasklist /FI "IMAGENAME eq AgentCue.App.exe" | find /I "AgentCue.App.exe" >nul
if not errorlevel 1 (
    echo 检测到 AgentCue.App.exe 正在运行，正在结束进程...
    taskkill /f /im AgentCue.App.exe >nul 2>&1

    rem 等待进程真正退出，避免热覆盖打包时出现 Access denied。
    rem 最多轮询 5 次（每次间隔 1 秒）。
    rem 用 ping 而不是 timeout：timeout 在输入被重定向时会直接报错退出。
    set "STILL_RUNNING=1"
    for /L %%I in (1,1,5) do (
        if "!STILL_RUNNING!"=="1" (
            ping -n 2 127.0.0.1 >nul 2>&1
            tasklist /FI "IMAGENAME eq AgentCue.App.exe" | find /I "AgentCue.App.exe" >nul
            if errorlevel 1 (
                set "STILL_RUNNING=0"
            ) else (
                echo   等待进程退出... ^(%%I/5^)
            )
        )
    )
    if "!STILL_RUNNING!"=="1" (
        echo 警告：AgentCue.App.exe 仍在运行，打包可能失败。
    ) else (
        echo 进程已退出，开始打包。
    )
)

dotnet publish src/AgentCue.App/AgentCue.App.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -p:DebugSymbols=false -o dist
if errorlevel 1 goto :failed

rem 便携标记：让 dist\ 目录自成一体，数据与配置留在 dist\config、dist\data，
rem 而不会写到 %LOCALAPPDATA%\AgentCue（避免调试产物污染正式安装版的数据）。
if not exist "%~dp0dist\portable.flag" (
    type nul > "%~dp0dist\portable.flag"
    echo 已创建便携标记：dist\portable.flag
)

echo 打包成功。
echo 产物路径：%~dp0dist\AgentCue.App.exe
echo 数据目录：%~dp0dist\  ^(便携模式^)
explorer "%~dp0dist"
pause
exit /b 0

:failed
set "ERR=%ERRORLEVEL%"
echo 打包失败，错误码 %ERR%。
pause
exit /b %ERR%
