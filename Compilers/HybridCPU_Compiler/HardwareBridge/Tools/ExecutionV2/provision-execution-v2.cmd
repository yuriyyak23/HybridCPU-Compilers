@echo off
setlocal
if "%~1"=="" goto usage
"%ProgramFiles%\PowerShell\7\pwsh.exe" -NoLogo -NoProfile -NonInteractive -File "%~dp0provision-execution-v2.ps1" %*
exit /b %errorlevel%
:usage
echo Usage: %~nx0 -PrincipalsPath FILE -GovernancePath FILE -SignersPath FILE -GovernanceKeySha256 HEX -AttemptId GUID -CompilerWitnessKeySha256 HEX [-AdoptEmptyCircuitWeaveAncestors] [-WhatIf]
exit /b 64
