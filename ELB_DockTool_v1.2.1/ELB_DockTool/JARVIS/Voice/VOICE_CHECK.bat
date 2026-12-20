@echo off
setlocal
set "VOICE_ROOT=%LOCALAPPDATA%\ELB-DockTool\JARVIS\Voice\whisper_cpp"
set "ENGINE=%VOICE_ROOT%\bin\whisper-cli.exe"
set "MODEL=%VOICE_ROOT%\models\ggml-base.bin"
if not exist "%ENGINE%" (
  echo JARVIS Voice engine is not installed.
  echo Open ELB-DockTool and click JARVIS -^> VOICE SETUP.
  exit /b 1
)
if not exist "%MODEL%" (
  echo Whisper base model is not installed.
  echo Open ELB-DockTool and click JARVIS -^> VOICE SETUP.
  exit /b 1
)
"%ENGINE%" --version
if errorlevel 1 exit /b 1
echo JARVIS Voice is ready.
exit /b 0
