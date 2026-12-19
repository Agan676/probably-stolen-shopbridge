@echo off
setlocal
if not defined PROBABLY_STOLEN_MANAGED set "PROBABLY_STOLEN_MANAGED=%ProgramFiles(x86)%\Steam\steamapps\common\Probably Stolen\Probably Stolen_Data\Managed"
set "MANAGED=%PROBABLY_STOLEN_MANAGED%"
if not exist "%MANAGED%\Assembly-CSharp.dll" (
  echo [ShopBridge] Cannot find the game Managed folder.
  echo Set PROBABLY_STOLEN_MANAGED to the folder containing Assembly-CSharp.dll and retry.
  exit /b 1
)
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo [ShopBridge] Cannot find .NET Framework 4 csc.exe at "%CSC%".
  exit /b 1
)
cd /d "%~dp0"
if not exist out mkdir out
"%CSC%" /nologo /noconfig /nostdlib+ /target:library /out:out\ShopBridge.dll ^
 /r:"%MANAGED%\mscorlib.dll" ^
 /r:"%MANAGED%\netstandard.dll" ^
 /r:"%MANAGED%\System.dll" ^
 /r:"%MANAGED%\System.Core.dll" ^
 /r:"%MANAGED%\Assembly-CSharp.dll" ^
 /r:"%MANAGED%\UnityEngine.CoreModule.dll" ^
 /r:"%MANAGED%\UnityEngine.UI.dll" ^
 /r:"%MANAGED%\UnityEngine.UIModule.dll" ^
 /r:"%MANAGED%\Unity.TextMeshPro.dll" ^
 /r:"%MANAGED%\0Harmony.dll" ^
 src\ShopBridgeMod.cs src\Capture.cs
if errorlevel 1 exit /b 1
copy /Y manifest.xml out\manifest.xml >nul
echo Built out\ShopBridge.dll and out\manifest.xml
