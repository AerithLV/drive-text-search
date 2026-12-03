@echo off
REM Builds DriveTextSearch.exe (single self-contained file, no .NET install needed to RUN it).
REM Requires the .NET 10 SDK to BUILD:  winget install Microsoft.DotNet.SDK.10

where dotnet >nul 2>nul
if errorlevel 1 (
    echo The .NET SDK was not found.
    echo Install it with:  winget install Microsoft.DotNet.SDK.10
    echo then run this script again.
    pause
    exit /b 1
)

dotnet publish "%~dp0DriveTextSearch.csproj" -c Release -o "%~dp0publish"
if errorlevel 1 (
    echo.
    echo Build FAILED - see messages above.
    pause
    exit /b 1
)

echo.
echo Done!  Your app is here:
echo   %~dp0publish\DriveTextSearch.exe
explorer "%~dp0publish"
pause
