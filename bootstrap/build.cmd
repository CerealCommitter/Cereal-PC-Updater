@echo off
setlocal
set "out=%~f1"
set "sdk=%~dp2"
if not exist "%out%" mkdir "%out%"
for /f "usebackq tokens=*" %%a in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "vs=%%a"
if not defined vs (echo Visual Studio C++ x64 build tools are required. & exit /b 1)
set "PATH=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer;%PATH%"
call "%vs%\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1
pushd "%~dp0"
if /i "%~3"=="test" (
  set "sources=..\tests\Startup\Startup.cpp"
  set "binary=StartupTests"
  set "mode=console"
) else (
  set "sources=host.cpp setup.cpp"
  set "binary=CerealPCUpdater"
  set "mode=windows"
)
rc /nologo /fo "%out%\app.res" app.rc || exit /b 1
cl /nologo /std:c++20 /utf-8 /O2 /MT /EHsc /W4 /DUNICODE /D_UNICODE /DNETHOST_USE_AS_STATIC /I"%sdk%." /Fo"%out%\\" /Fe"%out%\%binary%.exe" %sources% "%out%\app.res" "%sdk%libnethost.lib" user32.lib shell32.lib advapi32.lib ole32.lib comctl32.lib winhttp.lib wintrust.lib crypt32.lib bcrypt.lib /link /dependentloadflag:0x800 /subsystem:%mode% /manifest:embed /manifestuac:"level='asInvoker' uiAccess='false'" || exit /b 1
popd
