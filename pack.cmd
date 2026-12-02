@echo off
setlocal
cd /d "%~dp0"

echo [1/3] Publishing Release build...
dotnet publish YCL.csproj -c Release -o "dist\YCL" -v q -nologo
if errorlevel 1 goto fail

if exist "dist\YCL\YCL.pdb" del /q "dist\YCL\YCL.pdb"
if exist "dist\YCL\Assets\YCL-Icon-256.png" del /q "dist\YCL\Assets\YCL-Icon-256.png"
if exist "dist\YCL\Assets\YCL-Icon-Sizes.png" del /q "dist\YCL\Assets\YCL-Icon-Sizes.png"

echo [2/3] Creating zip package...
if exist "dist\YCL-0.1.0-Windows.zip" del /q "dist\YCL-0.1.0-Windows.zip"
"%SystemRoot%\System32\tar.exe" -a -c -f "dist\YCL-0.1.0-Windows.zip" -C "dist" "YCL"
if errorlevel 1 goto fail

echo [3/3] Done.
echo.
echo   EXE : %~dp0dist\YCL\YCL.exe
echo   ZIP : %~dp0dist\YCL-0.1.0-Windows.zip
exit /b 0

:fail
echo [FAILED] Packaging did not complete.
pause
exit /b 1
