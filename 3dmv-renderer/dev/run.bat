@echo off
set SEKAI_FORCE_UNITY_EDITOR=1
"%~dp0..\..\..\.venv\Scripts\python.exe" "%~dp0app.py" %*
