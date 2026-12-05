@echo off
title SamirBeam - exe
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0installer\build_exe.ps1"
pause
