@echo off
rem urm: run the Universal Refinement Machine from any folder.
rem   urm [python^|csharp] ^<command^> [args...]
rem All the logic lives in urm.ps1 next to this file.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0urm.ps1" %*
exit /b %ERRORLEVEL%
