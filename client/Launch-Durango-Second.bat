
@echo off
title Durango Second Client

set "GAME=E:\Durango\Resource\game\DurangoV2.exe"
set "WORKDIR=E:\Durango\Resource\game"
set "LOGDIR=%USERPROFILE%\Desktop\Durango-Test"

if not exist "%GAME%" (
    echo ERROR: DurangoV2.exe tidak ditemukan.
    pause
    exit /b 1
)

if not exist "%LOGDIR%" mkdir "%LOGDIR%"

echo Starting Durango second client...
start "Durango Client 2" /D "%WORKDIR%" "%GAME%" -logFile "%LOGDIR%\client-2.log"

echo Client launch command sent.
exit /b 0
