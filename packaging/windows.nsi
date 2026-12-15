Unicode true
Name "Dynamic Desktop Console"
!ifndef PayloadDir
  !define PayloadDir "../artifacts/app"
!endif
!ifndef SetupPath
  !define SetupPath "../artifacts/DynamicDesktopConsole-Setup-x64.exe"
!endif
!ifndef AppVersion
  !define AppVersion "1.0.0"
!endif
OutFile "${SetupPath}"
InstallDir "$LOCALAPPDATA\Programs\Dynamic Desktop Console"
RequestExecutionLevel user
SetCompressor /SOLID lzma
!include "x64.nsh"
!define AppKey "Software\Microsoft\Windows\CurrentVersion\Uninstall\DynamicDesktopConsole"
Page instfiles
UninstPage uninstConfirm
UninstPage instfiles

Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "Dynamic Desktop Console requires 64-bit Windows."
    Abort
  ${EndIf}
FunctionEnd

Section "Install"
  SetShellVarContext current
  SetOutPath "$INSTDIR"
  File "${PayloadDir}\DynamicDesktopConsole.exe"
  File "${PayloadDir}\DynamicDesktopConsole.dll"
  File "${PayloadDir}\DynamicDesktopConsole.deps.json"
  File "${PayloadDir}\DynamicDesktopConsole.runtimeconfig.json"
  File "${PayloadDir}\Core.dll"
  File "${PayloadDir}\MahApps.Metro.IconPacks.Core.dll"
  File "${PayloadDir}\MahApps.Metro.IconPacks.Lucide.dll"
  File "${PayloadDir}\Microsoft.Web.WebView2.Core.dll"
  File "${PayloadDir}\Microsoft.Web.WebView2.Wpf.dll"
  File "${PayloadDir}\Microsoft.Web.WebView2.WinForms.dll"
  File "${PayloadDir}\WebView2Loader.dll"
  SetOutPath "$INSTDIR\runtimes\win-x64\native"
  File "${PayloadDir}\runtimes\win-x64\native\WebView2Loader.dll"
  SetOutPath "$INSTDIR"
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  CreateShortcut "$SMPROGRAMS\Dynamic Desktop Console.lnk" "$INSTDIR\DynamicDesktopConsole.exe"
  WriteRegStr HKCU "${AppKey}" "DisplayName" "Dynamic Desktop Console"
  WriteRegStr HKCU "${AppKey}" "DisplayVersion" "${AppVersion}"
  WriteRegStr HKCU "${AppKey}" "Publisher" "Dynamic Desktop Console"
  WriteRegStr HKCU "${AppKey}" "DisplayIcon" "$INSTDIR\DynamicDesktopConsole.exe"
  WriteRegStr HKCU "${AppKey}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
SectionEnd

Section "Uninstall"
  SetShellVarContext current
  Delete "$SMPROGRAMS\Dynamic Desktop Console.lnk"
  Delete "$INSTDIR\DynamicDesktopConsole.exe"
  Delete "$INSTDIR\DynamicDesktopConsole.dll"
  Delete "$INSTDIR\DynamicDesktopConsole.deps.json"
  Delete "$INSTDIR\DynamicDesktopConsole.runtimeconfig.json"
  Delete "$INSTDIR\Core.dll"
  Delete "$INSTDIR\MahApps.Metro.IconPacks.Core.dll"
  Delete "$INSTDIR\MahApps.Metro.IconPacks.Lucide.dll"
  Delete "$INSTDIR\Microsoft.Web.WebView2.Core.dll"
  Delete "$INSTDIR\Microsoft.Web.WebView2.Wpf.dll"
  Delete "$INSTDIR\Microsoft.Web.WebView2.WinForms.dll"
  Delete "$INSTDIR\WebView2Loader.dll"
  Delete "$INSTDIR\runtimes\win-x64\native\WebView2Loader.dll"
  RMDir "$INSTDIR\runtimes\win-x64\native"
  RMDir "$INSTDIR\runtimes\win-x64"
  RMDir "$INSTDIR\runtimes"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
  DeleteRegKey HKCU "${AppKey}"
SectionEnd
