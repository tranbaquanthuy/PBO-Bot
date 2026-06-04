@echo off
echo Building PPORise C# Projects...
echo.

REM Try to find MSBuild
set MSBUILD_PATH=""

REM Check for Visual Studio 2019/2022
if exist "C:\Program Files (x86)\Microsoft Visual Studio\2019\Professional\MSBuild\Current\Bin\MSBuild.exe" (
    set MSBUILD_PATH="C:\Program Files (x86)\Microsoft Visual Studio\2019\Professional\MSBuild\Current\Bin\MSBuild.exe"
) else if exist "C:\Program Files (x86)\Microsoft Visual Studio\2019\Community\MSBuild\Current\Bin\MSBuild.exe" (
    set MSBUILD_PATH="C:\Program Files (x86)\Microsoft Visual Studio\2019\Community\MSBuild\Current\Bin\MSBuild.exe"
) else if exist "C:\Program Files\Microsoft Visual Studio\2022\Professional\MSBuild\Current\Bin\MSBuild.exe" (
    set MSBUILD_PATH="C:\Program Files\Microsoft Visual Studio\2022\Professional\MSBuild\Current\Bin\MSBuild.exe"
) else if exist "C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe" (
    set MSBUILD_PATH="C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe"
) else if exist "C:\Program Files (x86)\Microsoft Visual Studio\2017\Professional\MSBuild\15.0\Bin\MSBuild.exe" (
    set MSBUILD_PATH="C:\Program Files (x86)\Microsoft Visual Studio\2017\Professional\MSBuild\15.0\Bin\MSBuild.exe"
) else if exist "C:\Program Files (x86)\Microsoft Visual Studio\2017\Community\MSBuild\15.0\Bin\MSBuild.exe" (
    set MSBUILD_PATH="C:\Program Files (x86)\Microsoft Visual Studio\2017\Community\MSBuild\15.0\Bin\MSBuild.exe"
)

if "%MSBUILD_PATH%"=="" (
    echo MSBuild not found. Please install Visual Studio or .NET Framework SDK.
    echo.
    echo You can also try building manually by:
    echo 1. Opening PBOShine.sln in Visual Studio
    echo 2. Building the solution (Ctrl+Shift+B)
    echo 3. Running the application
    pause
    exit /b 1
)

echo Found MSBuild at: %MSBUILD_PATH%
echo.

REM Build the solution
echo Building solution...
%MSBUILD_PATH% PBOShine.sln /p:Configuration=Release /p:Platform="Any CPU" /verbosity:minimal

if %ERRORLEVEL% EQU 0 (
    echo.
    echo Build successful!
    echo.
    echo The updated server configuration has been applied:
    echo - Server IP: 51.222.249.250 (updated from 167.114.159.20)
    echo - Domain: poke-nexus.com (updated from pokemon-planet.com)
    echo - Game Version: 7.0.250401.3 (updated)
    echo.
    echo You can now run the application from: PPORise\bin\Release\PPORise.exe
    echo.
) else (
    echo.
    echo Build failed! Please check the error messages above.
    echo.
)

pause 