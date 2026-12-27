@echo off
rem Starts Sockless Nexus for development at http://localhost:5090, with a database in Docker.
rem The setup code for the first administrator is: development-setup-code
rem Start over with an empty database: docker compose -f dev/compose.yaml down -v
cd /d "%~dp0"
docker compose -f dev/compose.yaml up -d --wait || goto :end
dotnet run --project src/Sockless.Nexus
:end
echo %cmdcmdline% | find /i "%~nx0" >nul && pause
