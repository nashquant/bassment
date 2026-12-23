@echo off
rem Builds ..\core into bassment_core.dll (64-bit, C runtime linked in, nothing else needed at run time).
rem Usage: build-core.cmd [output folder]   (default: obj\core)
rem Uses Visual Studio's C compiler when there is one (the "Desktop development with C++" workload or the
rem Build Tools), otherwise clang or gcc from PATH.
setlocal
set "CORE=%~dp0..\core"
set "OUT=%~1"
if "%OUT%"=="" set "OUT=%~dp0obj\core"
if not exist "%OUT%" mkdir "%OUT%"

where cl >nul 2>nul && goto msvc
set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
if not exist "%VSWHERE%" goto other
for /f "usebackq delims=" %%i in (`"%VSWHERE%" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VS=%%i"
if not defined VS goto other
call "%VS%\VC\Auxiliary\Build\vcvars64.bat" >nul
where cl >nul 2>nul || goto other

:msvc
cl /nologo /O2 /MT /W3 /LD /DBM_BUILD_DLL /I"%CORE%\include" "%CORE%\src\curve.c" "%CORE%\src\eq.c" "%CORE%\src\sounds.c" /Fo"%OUT%\\" /Fe"%OUT%\bassment_core.dll" /link /NOLOGO /IMPLIB:"%OUT%\bassment_core.lib"
exit /b %errorlevel%

:other
where clang >nul 2>nul && set "CC=clang"
if not defined CC where gcc >nul 2>nul && set "CC=gcc"
if not defined CC goto none
%CC% -O2 -shared -DBM_BUILD_DLL -I"%CORE%\include" "%CORE%\src\curve.c" "%CORE%\src\eq.c" "%CORE%\src\sounds.c" -o "%OUT%\bassment_core.dll"
exit /b %errorlevel%

:none
echo error: no C compiler found. Install the Visual Studio Build Tools with "Desktop development with C++", or put clang or gcc on PATH. 1>&2
exit /b 1
