@echo off
rem Build VRAMStage.exe with the C# compiler that ships with Windows (.NET Framework 4.x).
rem No Visual Studio, no SDK, no NuGet. Windows 10/11 already has csc.exe.
setlocal
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo csc.exe not found. .NET Framework 4.x is required.
  exit /b 1
)
"%CSC%" /nologo /target:winexe /platform:anycpu /optimize+ /win32icon:app.ico ^
  /out:VRAMStage.exe ^
  /r:System.dll /r:System.Core.dll /r:System.Windows.Forms.dll ^
  /r:System.Drawing.dll /r:System.Management.dll ^
  VRAMStage.cs Lang.cs LangTable.cs
if errorlevel 1 exit /b 1
echo Built VRAMStage.exe
