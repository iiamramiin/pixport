@echo off
rem Builds dist\Pixport.exe. Needs the .NET SDK (https://dot.net) - any version 6 or newer.
setlocal
cd /d "%~dp0"
dotnet build src\Pixport -c Release -nologo || goto :error
if not exist dist mkdir dist
copy /y src\Pixport\bin\Release\net48\Pixport.exe dist\Pixport.exe >nul
echo.
echo Built dist\Pixport.exe
echo Run the engine tests with:  dotnet run --project tests\EngineTests -c Release
goto :eof
:error
echo Build failed.
exit /b 1
