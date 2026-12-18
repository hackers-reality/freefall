@echo off
setlocal EnableExtensions DisableDelayedExpansion
set "PYTHON=%~dp0.venv\Scripts\python.exe"
if not exist "%PYTHON%" goto setup
if not exist "%~dp0clients\target\release\freefall-windows.exe" goto setup
"%PYTHON%" -I -B "%~dp0clients\windows\demo.py"
set "RESULT=%errorlevel%"
goto finish

:setup
echo Build the Windows client and set up .venv first.
echo See "Offline demo from source" in "%~dp0clients\windows\README.md".
set "RESULT=1"

:finish
echo.
pause
exit /b %RESULT%
