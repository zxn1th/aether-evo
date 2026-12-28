@echo off
rem Opens AETHER EVO.
rem If it is already open, this brings its cockpit back.
cd /d "%~dp0"
set "EXE=dist\v2\AetherEvoSpatial.exe"
set "EXE_DIR=dist\v2"
if not exist "%EXE%" (
    set "EXE=app\AetherEvoSpatial.exe"
    set "EXE_DIR=app"
)
if not exist "%EXE%" (
    echo AETHER EVO is not built yet. Run setup.ps1 first.
    pause
    exit /b 1
)
if not exist "dist\app\AetherEvoCore.exe" if not exist "app\AetherEvoCore.exe" (
    echo AETHER EVO core ^(AetherEvoCore.exe^) is missing. Run setup.ps1 to rebuild.
    pause
    exit /b 1
)
tasklist /fi "imagename eq AetherEvo.exe" 2>nul | find /i "AetherEvo.exe" >nul && (
    if exist "dist\app\aether-evo-cli.exe" "dist\app\aether-evo-cli.exe" quit >nul 2>&1
    if exist "app\aether-evo-cli.exe" "app\aether-evo-cli.exe" quit >nul 2>&1
)
start "" /d "%~dp0%EXE_DIR%" "%~dp0%EXE%"
