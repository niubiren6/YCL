@echo off
setlocal
cd /d "%~dp0"
echo [1/2] 还原 NuGet 包...
dotnet restore YCL.csproj
if errorlevel 1 goto fail
echo [2/2] 编译 YCL...
set MSBUILD=C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe
if not exist "%MSBUILD%" (
  echo [错误] 找不到 MSBuild，请安装 VS 2022 Build Tools。
  pause
  exit /b 1
)
"%MSBUILD%" YCL.csproj /p:Configuration=Debug /v:m /nologo
if errorlevel 1 goto fail
echo.
echo 编译完成: %~dp0bin\Debug\net48\YCL.exe
exit /b 0
:fail
echo.
echo [失败] 编译未通过。
pause
exit /b 1