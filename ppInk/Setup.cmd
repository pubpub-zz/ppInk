@echo off
setlocal EnableExtensions DisableDelayedExpansion
title ppInk Setup

echo ========================================
echo               ppInk Setup
echo ========================================
echo.
echo Install ppInk for the current user.
echo Administrator rights are not required.
echo Portable usage is supported.
echo.
echo   [1] Install
echo   [2] Install and Run
echo   [3] Uninstall
echo   [4] Exit
echo.

set "SETUP_SOURCE=%~dp0."
set "SETUP_HELPER=%~dp0SetupHelper.exe"
if not exist "%SETUP_HELPER%" goto missing_helper
if not defined TEMP goto missing_temp

:menu
choice /c 1234 /n /m "Select an option: "
if errorlevel 4 goto exit_setup
if errorlevel 3 goto uninstall
if errorlevel 2 goto install_and_run
if errorlevel 1 goto install
goto menu

:install
call :prepare_helper
if errorlevel 1 goto setup_failed
"%TEMP_HELPER%" install "%SETUP_SOURCE%"
set "SETUP_RESULT=%ERRORLEVEL%"
if defined TEMP_HELPER if exist "%TEMP_HELPER%" del /q "%TEMP_HELPER%" >nul 2>&1
if "%SETUP_RESULT%"=="0" goto setup_complete
goto setup_failed

:install_and_run
call :prepare_helper
if errorlevel 1 goto setup_failed
"%TEMP_HELPER%" install-and-run "%SETUP_SOURCE%"
set "SETUP_RESULT=%ERRORLEVEL%"
if defined TEMP_HELPER if exist "%TEMP_HELPER%" del /q "%TEMP_HELPER%" >nul 2>&1
if "%SETUP_RESULT%"=="0" goto setup_complete
goto setup_failed

:uninstall
call :prepare_helper
if errorlevel 1 goto setup_failed
"%TEMP_HELPER%" uninstall "%SETUP_SOURCE%"
set "SETUP_RESULT=%ERRORLEVEL%"
if "%SETUP_RESULT%"=="10" goto remove_installed_setup
if defined TEMP_HELPER if exist "%TEMP_HELPER%" del /q "%TEMP_HELPER%" >nul 2>&1
if "%SETUP_RESULT%"=="0" goto setup_complete
goto setup_failed

:remove_installed_setup
echo.
echo Uninstallation is complete. Final cleanup will finish after this window closes.
echo Press any key to close this window.
pause >nul
"%TEMP_HELPER%" schedule-finish-uninstall "%SETUP_SOURCE%"
if errorlevel 1 goto self_remove_schedule_failed
goto end

:self_remove_schedule_failed
echo.
echo ppInk files were uninstalled, but final cleanup could not be scheduled safely.
echo The remaining Setup.cmd and manifest were preserved. Run Uninstall again from a portable copy.
if defined TEMP_HELPER if exist "%TEMP_HELPER%" del /q "%TEMP_HELPER%" >nul 2>&1
goto finish

:prepare_helper
"%SETUP_HELPER%" validate-temp "%SETUP_SOURCE%"
if errorlevel 1 exit /b 1
set "TEMP_HELPER=%TEMP%\ppInkSetup_%RANDOM%_%RANDOM%.exe"
if exist "%TEMP_HELPER%" goto prepare_helper
copy /b /y "%SETUP_HELPER%" "%TEMP_HELPER%" >nul
if errorlevel 1 exit /b 1
"%TEMP_HELPER%" validate-temp-helper "%SETUP_SOURCE%"
if errorlevel 1 (
    if defined TEMP_HELPER if exist "%TEMP_HELPER%" del /q "%TEMP_HELPER%" >nul 2>&1
    exit /b 1
)
exit /b 0

:setup_complete
echo.
echo Operation completed.
goto finish

:setup_failed
echo.
echo Setup did not complete. Review the message above and try again.
goto finish

:missing_helper
echo SetupHelper.exe is missing. Keep it in the same folder as Setup.cmd.
goto finish

:missing_temp
echo The current user's temporary folder is unavailable. No files were changed.
goto finish

:finish
echo.
pause
goto end

:exit_setup
goto end

:end
endlocal
