@echo off
cd /d "%~dp0"
if not exist Microsoft.Web.WebView2.Core.dll (
  powershell -NoProfile -File restore-dependencies.ps1
  if errorlevel 1 exit /b 1
)
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /win32manifest:app.manifest /win32icon:logo.ico /resource:logo.ico,logo.ico /resource:logo.png,logo.png /resource:index.html,index.html /r:System.Web.Extensions.dll /r:System.IO.Compression.FileSystem.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:Microsoft.Web.WebView2.Core.dll /r:Microsoft.Web.WebView2.WinForms.dll /out:RustyBlock.exe Program.cs Plugins.cs
