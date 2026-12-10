@echo off
setlocal
set "tool=%~dp0tools\publish_to_github.py"
if defined SIMPLEUPDATE_PYTHON goto custom
where py >nul 2>nul
if errorlevel 1 goto python3
py -3 "%tool%" %*
exit /b %errorlevel%
:python3
python3 "%tool%" %*
exit /b %errorlevel%
:custom
"%SIMPLEUPDATE_PYTHON%" "%tool%" %*
exit /b %errorlevel%
