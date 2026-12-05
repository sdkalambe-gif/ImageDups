@echo off
setlocal EnableExtensions DisableDelayedExpansion

set /p "SOURCE=Enter folder containing HEIC files: "
if not defined SOURCE (
    echo Source folder is required.
    goto :end
)
set "SOURCE=%SOURCE:"=%"

where python >nul 2>nul
if errorlevel 1 (
    echo Python was not found. Install Python and make sure it is on PATH.
    goto :end
)

python "%~dp0ConvertHeicToJpg.py" "%SOURCE%"
if errorlevel 1 echo Conversion finished with errors.

:end
pause
