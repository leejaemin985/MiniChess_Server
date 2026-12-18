@echo off
title MiniChess Server (port 5055, LAN)
cd /d "%~dp0"

rem The server does not start without the users database (MySQL). Make sure the MySQL service runs first.
rem MYSQL_SERVICE is the Windows service name of MySQL on this PC. If there is no such service (e.g. MySQL in Docker), the check is skipped.
set MYSQL_SERVICE=MySQL80
sc query %MYSQL_SERVICE% >nul 2>&1
if errorlevel 1 (
    echo [MiniChess] MySQL service "%MYSQL_SERVICE%" not found. Make sure MySQL is running.
) else (
    sc query %MYSQL_SERVICE% | find "RUNNING" >nul
    if errorlevel 1 (
        echo [MiniChess] Starting MySQL service "%MYSQL_SERVICE%"...
        net start %MYSQL_SERVICE%
        if errorlevel 1 (
            echo [MiniChess] Could not start MySQL. Run this file as administrator, or start the "%MYSQL_SERVICE%" service.
            pause
            exit /b 1
        )
    )
    echo [MiniChess] MySQL is running.
)

echo [MiniChess] Starting server on all network interfaces (port 5055)...
echo [MiniChess] This PC: ws://localhost:5055/ws
echo [MiniChess] Other PCs on the same network connect to one of these IPs with :5055
ipconfig | findstr /c:"IPv4"
echo [MiniChess] Stop: Ctrl+C or close this window
echo.

dotnet run --project src\MiniChess.Server --launch-profile http -- --urls http://0.0.0.0:5055

echo.
echo [MiniChess] Server stopped.
pause
