@echo off
rem FabricShark SetupEntryPoint launcher. SF runs this elevated (LocalSystem) before the main
rem service. It always exits 0 so a setup hiccup never blocks activation.
powershell.exe -ExecutionPolicy Bypass -NoProfile -File "%~dp0Enable-ClientCertNegotiation.ps1"
exit /b 0
