@echo off
setlocal EnableExtensions DisableDelayedExpansion

set /p "SOURCE=Enter source folder (without surrounding quotes): "
set /p "DEST=Enter destination folder (without surrounding quotes): "

if not defined SOURCE (
    echo Source folder is required.
    goto :end
)
if not defined DEST (
    echo Destination folder is required.
    goto :end
)

for %%I in ("%SOURCE%") do set "SOURCE=%%~fI"
for %%I in ("%DEST%") do set "DEST=%%~fI"

if not exist "%SOURCE%\." (
    echo Source folder not found: "%SOURCE%"
    goto :end
)

if exist "%DEST%" (
    if not exist "%DEST%\." (
        echo Destination exists but is not a folder: "%DEST%"
        goto :end
    )
) else (
    mkdir "%DEST%"
    if errorlevel 1 (
        echo Could not create destination folder: "%DEST%"
        goto :end
    )
)

for /r "%SOURCE%" %%F in (*.jpg *.mp4 *.mov) do (
    if /i "%%~dpF"=="%DEST%\" (
        rem Already in the destination folder.
    ) else if exist "%DEST%\%%~nxF" (
        echo Skipped because the destination already has this name: "%%~nxF"
    ) else (
        move "%%~fF" "%DEST%\" >nul
        if errorlevel 1 echo Failed to move: "%%~fF"
    )
)

echo Finished. Source folders were not moved.

:end
pause
