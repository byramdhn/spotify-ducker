@echo off
setlocal
set "EXE=%~dp0src\SpotifyDucker\bin\Release\net9.0-windows\SpotifyDucker.exe"

if not exist "%EXE%" (
    echo Building Spotify Ducker...
    dotnet build "%~dp0src\SpotifyDucker\SpotifyDucker.csproj" -c Release
    if errorlevel 1 (
        echo Build failed.
        pause
        exit /b 1
    )
)

start "" "%EXE%"
endlocal
