@echo off
setlocal enabledelayedexpansion

set ROOT=%~dp0
set SOLUTION=%ROOT%BreakpointSyncVs.sln
set PROJECT=%ROOT%BreakpointSyncVs\BreakpointSyncVs.csproj
set VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe
set VSSDK_TOOLS=%USERPROFILE%\.nuget\packages\microsoft.vssdk.buildtools\17.14.2101\tools

if not exist "%VSWHERE%" (
  echo ERROR: vswhere.exe not found.
  echo Install Visual Studio 2022 or Build Tools with MSBuild.
  exit /b 1
)

for /f "usebackq tokens=*" %%i in (`"%VSWHERE%" -latest -products * -requires Microsoft.Component.MSBuild -find MSBuild\Current\Bin\MSBuild.exe`) do (
  set MSBUILD=%%i
)

if not defined MSBUILD (
  echo ERROR: MSBuild.exe not found.
  exit /b 1
)

echo Using MSBuild: %MSBUILD%
echo.
echo Step 1/2: Restore packages...
"%MSBUILD%" "%PROJECT%" /t:Restore /p:Configuration=Release /p:Platform=AnyCPU /p:VisualStudioVersion=17.0 /v:m
if errorlevel 1 exit /b 1

if not exist "%VSSDK_TOOLS%\VSSDK\Microsoft.VsSDK.targets" (
  echo.
  echo ERROR: VSSDK BuildTools restored, but Microsoft.VsSDK.targets was not found here:
  echo %VSSDK_TOOLS%\VSSDK\Microsoft.VsSDK.targets
  echo.
  echo Existing Microsoft.VSSDK.BuildTools package folders:
  dir "%USERPROFILE%\.nuget\packages\microsoft.vssdk.buildtools" /b 2>nul
  echo.
  echo If the folder shows another 17.14.x version, change VSSDK_TOOLS in this script to that version.
  exit /b 2
)

echo.
echo Step 2/2: Build VSIX...
"%MSBUILD%" "%PROJECT%" /t:Rebuild /p:Configuration=Release /p:Platform=AnyCPU /p:VisualStudioVersion=17.0 "/p:VSToolsPath=%VSSDK_TOOLS%" /v:m
if errorlevel 1 exit /b 1

echo.
echo VSIX files found:
for /r "%ROOT%" %%f in (*.vsix) do echo %%f

echo.
echo Expected file:
echo %ROOT%BreakpointSyncVs\bin\Release\BreakpointSyncVs.vsix

if not exist "%ROOT%BreakpointSyncVs\bin\Release\BreakpointSyncVs.vsix" (
  echo.
  echo ERROR: Build succeeded but no VSIX was produced.
  echo The DLL-only symptom means Microsoft.VsSDK.targets was not imported or did not run.
  echo VSToolsPath used: %VSSDK_TOOLS%
  exit /b 3
)

echo.
echo Done.
