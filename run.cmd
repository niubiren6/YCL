@echo off
setlocal
set EXE=%~dp0bin\Debug\net48\YCL.exe
if not exist "%EXE%" (
  echo [错误] 还没有编译，请先运行 build.cmd。
  pause
  exit /b 1
)
start "" "%EXE%"