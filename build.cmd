@echo off
rem Builds BanglaVoice.exe with the C# compiler that ships with Windows. No install needed.
cd /d "%~dp0"
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
"%FW%\csc.exe" /nologo /target:winexe /optimize+ /out:BanglaVoice.exe ^
  /r:System.Web.Extensions.dll /r:Microsoft.VisualBasic.dll /r:System.Security.dll ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll BanglaVoice.cs
