@echo off
cd /d "%~dp0"
start "" http://localhost:5050
dotnet run --project src\OsuPrism.Cli\OsuPrism.Cli.csproj -c Release -- --serve
pause
