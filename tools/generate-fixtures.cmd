@echo off
powershell -ExecutionPolicy Bypass -File "%~dp0generate-fixtures.ps1" %*
