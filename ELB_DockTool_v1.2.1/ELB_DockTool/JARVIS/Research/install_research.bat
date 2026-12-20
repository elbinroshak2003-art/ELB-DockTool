@echo off
setlocal
cd /d "%~dp0"
if not exist "%LOCALAPPDATA%\ELB-DockTool\JARVIS\Voice\python_path.txt" (
  echo JARVIS Python path is missing.
  echo Run the normal ELB-DockTool voice setup first so Research can reuse its Python environment.
  exit /b 2
)
set /p PYTHON=<"%LOCALAPPDATA%\ELB-DockTool\JARVIS\Voice\python_path.txt"
if not exist "%PYTHON%" (
  echo Configured Python not found: %PYTHON%
  exit /b 3
)
"%PYTHON%" -m pip install --upgrade padelpy
if errorlevel 1 exit /b %errorlevel%
"%PYTHON%" -c "from padelpy import from_smiles; print('PaDEL OK')"
if errorlevel 1 exit /b %errorlevel%
echo JARVIS research dependencies are ready.
endlocal
