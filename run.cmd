@echo off
rem run.cmd [--debug | --release] [--run] [repo path]
rem   (default)   restore NuGet packages, build Debug, run
rem   --release   restore, build Release, run
rem   --debug     restore, build Debug, run (same as the default)
rem   --run       run the last build of the chosen configuration, do not build
rem   repo path   any other argument is passed to vsg (the repository to open)
setlocal EnableDelayedExpansion
rem Capture the script folder now: "shift" below also shifts %0, which changes %~dp0.
set ROOT=%~dp0
cd /d "%ROOT%"

set CONFIG=Debug
set BUILD=1
set VSGARGS=

:parse
if "%~1"=="" goto parsed
if /I "%~1"=="--release" (set CONFIG=Release& shift & goto parse)
if /I "%~1"=="--debug"   (set CONFIG=Debug& shift & goto parse)
if /I "%~1"=="--run"     (set BUILD=0& shift & goto parse)
if /I "%~1"=="--help"    goto usage
if /I "%~1"=="-h"        goto usage
if /I "%~1"=="/?"        goto usage
set VSGARGS=!VSGARGS! "%~1"
shift
goto parse

:parsed
set EXE=%ROOT%bin\%CONFIG%\net10.0-windows\vsg.exe
if /I "%CONFIG%"=="Release" (set FLAG=--release) else (set FLAG=--debug)

if "%BUILD%"=="1" (
    where dotnet >nul 2>&1 || (
        echo The .NET SDK was not found. Install the .NET 10 SDK: https://dotnet.microsoft.com/download
        exit /b 1
    )
    echo === Restoring packages ===
    dotnet restore vsg.csproj || exit /b 1
    echo === Building %CONFIG% ===
    dotnet build vsg.csproj -c %CONFIG% --no-restore -nologo || exit /b 1
)

if not exist "%EXE%" (
    echo %EXE% does not exist. Build first: run.cmd %FLAG%
    exit /b 1
)

echo === Running %CONFIG% ===
start "" "%EXE%" %VSGARGS%
exit /b 0

:usage
echo Usage: run.cmd [--debug ^| --release] [--run] [repo path]
echo   (default)   restore packages, build Debug, run
echo   --release   restore packages, build Release, run
echo   --debug     restore packages, build Debug, run
echo   --run       run the last build without building
echo   repo path   repository to open (default: current folder, then the last one used)
exit /b 0
