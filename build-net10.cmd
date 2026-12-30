@echo off
rem Needs the .NET 10 SDK on Windows x64.
cd /d "%~dp0"
dotnet restore GARbro.Net10.sln || exit /b 1
dotnet build GARbro.Net10.sln -c Release --no-restore || exit /b 1
dotnet publish GUI\GARbro.GUI.Net10.csproj -c Release --no-restore -o bin\Net10-Desktop || exit /b 1
echo Done: bin\Net10-Desktop
