@echo off
if "%~1"=="" (
  echo Cach dung: release.bat v2.2.0 "Ghi chu phien ban"
  exit /b 1
)
set TAG=%~1
set NOTES=%~2
if "%NOTES%"=="" set NOTES=Cap nhat %TAG%

echo [1/3] Dang bien dich DucConView.exe...
call "%~dp0build.bat"
if errorlevel 1 exit /b 1

echo [2/3] Dang tao GitHub Release %TAG% va tai len DucConView.exe...
gh release create "%TAG%" "%~dp0DucConView.exe" --title "DucConView %TAG%" --notes "%NOTES%"
if errorlevel 1 (
  echo Loi tao release! Hay kiem tra repo da push len GitHub chua.
  exit /b 1
)
echo [3/3] Xong! Cac may dang chay DucConView chi can bam "Kiem tra cap nhat".
