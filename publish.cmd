@echo off
setlocal EnableExtensions
rem One-click build and publish: produces the CLI, MCP, Agent and model zips under publish\
rem Usage: publish.cmd [scripts\publish-cli.ps1 options...]
rem   --no-pause   do not wait for a key press at the end
rem   --pause      always wait for a key press at the end
rem Set PUBLISH_NO_PAUSE=1 to skip the final pause (CI / automation).

set "SCRIPT_DIR=%~dp0"
set "DO_PAUSE=1"
if defined CI set "DO_PAUSE=0"
if defined PUBLISH_NO_PAUSE set "DO_PAUSE=0"
set "PS_ARGS="
set "CODE=1"

pushd "%SCRIPT_DIR%" >nul 2>&1
if errorlevel 1 goto bad_dir

:parse_args
if "%~1"=="" goto args_done
if /i "%~1"=="--no-pause" (
    set "DO_PAUSE=0"
    shift
    goto parse_args
)
if /i "%~1"=="--pause" (
    set "DO_PAUSE=1"
    shift
    goto parse_args
)
set PS_ARGS=%PS_ARGS% %1
shift
goto parse_args

:args_done
where powershell.exe >nul 2>&1
if errorlevel 1 (
    echo PowerShell was not found in PATH. 1>&2
    set "CODE=9009"
    goto finish
)

powershell -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT_DIR%scripts\publish-cli.ps1" %PS_ARGS%
set "CODE=%ERRORLEVEL%"
goto finish

:bad_dir
echo Failed to enter script directory "%SCRIPT_DIR%". 1>&2
set "CODE=1"
goto finish

:finish
echo.
if not "%CODE%"=="0" (
    echo Publish FAILED with exit code %CODE%.
) else (
    echo Publish finished. See the publish\ folder.
)
if "%DO_PAUSE%"=="1" pause
popd >nul 2>&1
exit /b %CODE%
