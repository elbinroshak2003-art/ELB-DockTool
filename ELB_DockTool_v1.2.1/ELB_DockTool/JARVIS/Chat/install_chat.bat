@echo off
setlocal EnableExtensions
cd /d "%~dp0"

set "VOICE_ROOT=%LOCALAPPDATA%\ELB-DockTool\JARVIS\Voice"
set "PY_FILE=%VOICE_ROOT%\python_path.txt"
set "PY_EXE="
if exist "%PY_FILE%" set /p PY_EXE=<"%PY_FILE%"
set "PY_EXE=%PY_EXE:"=%"

if not defined PY_EXE (
  echo ERROR: JARVIS Python path is not configured.
  echo Run JARVIS Voice Setup once, or install Python 3.10+ and save its path to:
  echo %PY_FILE%
  exit /b 10
)
if not exist "%PY_EXE%" (
  echo ERROR: The configured Python runtime was not found: %PY_EXE%
  exit /b 10
)

"%PY_EXE%" -m pip --version >nul 2>nul
if errorlevel 1 "%PY_EXE%" -m ensurepip --upgrade
if errorlevel 1 exit /b 11

"%PY_EXE%" -m pip install --upgrade google-genai --disable-pip-version-check
if errorlevel 1 exit /b 12

"%PY_EXE%" -c "from google import genai; from google.genai import types" >nul 2>nul
if errorlevel 1 (
  echo ERROR: Google Gemini SDK verification failed.
  exit /b 13
)

echo JARVIS Gemini dependency is ready. OpenAI is not used by this build.
exit /b 0
