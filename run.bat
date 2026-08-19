@echo off
rem Nova 浏览器一键启动
rem  - 已有发布版（dist\Nova\Nova.exe）→ 直接双击式启动
rem  - 未发布（或已删除 dist）→ 退回 dotnet run 开发模式
setlocal
set "EXE=%~dp0dist\Nova\Nova.exe"
if exist "%EXE%" (
    start "" "%EXE%"
    exit /b
)
cd /d "%~dp0src\Nova.Browser"
dotnet run %*
