@echo off
echo ============================================
echo  PlcSim MCP rebuild helper
echo ============================================
echo WorkBuddy locks PlcSim.Mcp.exe and PlcSim.dll while the
echo plcsim MCP server is running. Close WorkBuddy first, then
echo press any key to rebuild the whole solution.
echo.
pause
cd /d "%~dp0"
dotnet build PlcSim.sln -v minimal
if errorlevel 1 (
  echo BUILD FAILED - see errors above.
) else (
  echo BUILD OK. Restart WorkBuddy to load the new MCP server.
)
echo.
pause
