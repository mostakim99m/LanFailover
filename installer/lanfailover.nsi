; LAN Failover Windows installer (all users; the app itself needs administrator rights)
Unicode true
SetCompressor /SOLID lzma
!include "MUI2.nsh"

!define APP      "LAN Failover"
!ifndef VERSION
  !define VERSION "1.1"  ; the GitHub workflow passes /DVERSION=x.y.z
!endif
!define EXE      "LanFailover.exe"
!define UNKEY    "Software\Microsoft\Windows\CurrentVersion\Uninstall\LanFailover"

Name "${APP}"
OutFile "..\dist\LanFailover-Setup-${VERSION}.exe"
InstallDir "$PROGRAMFILES64\LanFailover"
InstallDirRegKey HKLM "${UNKEY}" "InstallLocation"
RequestExecutionLevel admin
BrandingText "${APP} ${VERSION}"

!ifndef VIVERSION
  !define VIVERSION "${VERSION}.0.0"  ; four parts, as Windows wants them (the workflow passes it)
!endif
VIProductVersion "${VIVERSION}"
VIAddVersionKey "ProductName" "${APP}"
VIAddVersionKey "FileDescription" "${APP} Setup"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "LegalCopyright" "Developed by Mostakim Alam"
VIAddVersionKey "CompanyName" "Mostakim Alam"

!define MUI_ICON   "..\app.ico"
!define MUI_UNICON "..\app.ico"
!define MUI_ABORTWARNING
!define MUI_FINISHPAGE_RUN "$INSTDIR\${EXE}"
!define MUI_FINISHPAGE_RUN_TEXT "Start LAN Failover now"
!define MUI_FINISHPAGE_SHOWREADME ""
!define MUI_FINISHPAGE_SHOWREADME_TEXT "Create a desktop shortcut"
!define MUI_FINISHPAGE_SHOWREADME_FUNCTION DesktopShortcut
!define MUI_FINISHPAGE_SHOWREADME_NOTCHECKED   ; runs in the background: a desktop shortcut is rarely needed

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

; Ask a running copy to exit cleanly (it restores automatic metrics), then make sure it is gone.
!macro CloseApp
  IfFileExists "$INSTDIR\${EXE}" 0 +2
    ExecWait '"$INSTDIR\${EXE}" --exit'
  nsExec::Exec 'taskkill /F /IM ${EXE}'
!macroend

Section "Install"
  SetShellVarContext all
  !insertmacro CloseApp
  SetOutPath "$INSTDIR"
  File "..\dist\app\${EXE}"
  WriteUninstaller "$INSTDIR\Uninstall LAN Failover.exe"
  CreateShortCut "$SMPROGRAMS\${APP}.lnk" "$INSTDIR\${EXE}"

  WriteRegStr HKLM "${UNKEY}" "DisplayName" "${APP}"
  WriteRegStr HKLM "${UNKEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKLM "${UNKEY}" "Publisher" "Mostakim Alam"
  WriteRegStr HKLM "${UNKEY}" "DisplayIcon" "$INSTDIR\${EXE}"
  WriteRegStr HKLM "${UNKEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKLM "${UNKEY}" "UninstallString" '"$INSTDIR\Uninstall LAN Failover.exe"'
  WriteRegDWORD HKLM "${UNKEY}" "NoModify" 1
  WriteRegDWORD HKLM "${UNKEY}" "NoRepair" 1
SectionEnd

Section "Uninstall"
  SetShellVarContext all
  !insertmacro CloseApp
  nsExec::Exec 'schtasks /Delete /TN LanFailover /F'
  Delete "$SMPROGRAMS\${APP}.lnk"
  Delete "$DESKTOP\${APP}.lnk"
  RMDir /r "$INSTDIR"
  DeleteRegKey HKLM "${UNKEY}"
SectionEnd

; ticked on the last page
Function DesktopShortcut
  SetShellVarContext all
  CreateShortCut "$DESKTOP\${APP}.lnk" "$INSTDIR\${EXE}" "" "$INSTDIR\${EXE}" 0
FunctionEnd
