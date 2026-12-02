@echo off
rem Builds add_painter.exe with the C# compiler that ships with Windows (.NET Framework 4.x).
rem No Visual Studio or .NET SDK required.
setlocal
cd /d "%~dp0"
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
if not exist "%FW%\csc.exe" set FW=%WINDIR%\Microsoft.NET\Framework\v4.0.30319
if not exist "%FW%\csc.exe" (
  echo csc.exe not found. .NET Framework 4.x is required.
  exit /b 1
)
if not exist bin mkdir bin
"%FW%\csc.exe" /nologo /target:winexe /optimize+ /unsafe /utf8output ^
  /out:bin\add_painter.exe ^
  /win32manifest:app.manifest ^
  /r:"%FW%\WPF\PresentationFramework.dll" ^
  /r:"%FW%\WPF\PresentationCore.dll" ^
  /r:"%FW%\WPF\WindowsBase.dll" ^
  /r:System.Xaml.dll /r:System.dll /r:System.Core.dll ^
  /r:System.Drawing.dll /r:System.Windows.Forms.dll ^
  /resource:fonts\Montserrat-Regular.ttf,AddPainter.Montserrat-Regular.ttf ^
  /resource:fonts\Montserrat-Medium.ttf,AddPainter.Montserrat-Medium.ttf ^
  /resource:fonts\Montserrat-SemiBold.ttf,AddPainter.Montserrat-SemiBold.ttf ^
  /resource:fonts\Montserrat-Bold.ttf,AddPainter.Montserrat-Bold.ttf ^
  src\*.cs
if errorlevel 1 (
  echo BUILD FAILED
  exit /b 1
)
echo Built bin\add_painter.exe
