@echo off
rem Builds dist\vsg.exe (single file; needs the .NET 10 Desktop Runtime, which the .NET 10 SDK includes).
setlocal
cd /d "%~dp0"
dotnet publish vsg.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=none -o dist
if errorlevel 1 exit /b 1
echo.
echo Built %~dp0dist\vsg.exe
