@echo off
setlocal
set "app=%~dp0..\GameStretching.exe"
if not exist "%app%" set "app=%~dp0..\artifacts\win-x64\GameStretching.exe"
if not exist "%app%" (
    echo Run build.ps1 first or extract the complete portable package.
    pause
    exit /b 1
)
start "" "%app%" --game promilia
