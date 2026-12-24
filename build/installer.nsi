; Per-user installer for the WinUI app. Compile with:
;   makensis /DVERSION=<v> /DSTAGING_DIR=<staging> /DOUTPUT_FILE=<exe> build\installer.nsi
Unicode true
ManifestDPIAware true
SetCompressor /SOLID lzma
RequestExecutionLevel user

!ifndef VERSION
  !error "Define VERSION"
!endif
!ifndef STAGING_DIR
  !error "Define STAGING_DIR"
!endif
!ifndef OUTPUT_FILE
  !error "Define OUTPUT_FILE"
!endif

!define PRODUCT_NAME "Awesome Downloader"
!define UNINSTALLER "Uninstall Awesome Downloader.exe"
!define UNINSTALL_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\AwesomeDownloader"
!define RUN_KEY "Software\Microsoft\Windows\CurrentVersion\Run"
; electron-builder 26.18.1 v0.1.2: Software\<UUIDv5(appId, 50e065bc-3134-11e6-9bab-38c9862bdaf3)>.
!define LEGACY_GUID "ea2b19f8-f05d-5e98-aa4d-89e479bd0e25"
!define LEGACY_KEY "Software\${LEGACY_GUID}"
!define LEGACY_EXE "Awesome Downloader.exe"

; What build\installer.nsh expects from electron-builder.
!define BUILD_RESOURCES_DIR "."  ; makensis runs from this script's folder
!define APP_EXECUTABLE_FILENAME "AwesomeDownloader.exe"
!define INSTALL_REGISTRY_KEY "Software\AwesomeDownloader"

!include FileFunc.nsh
!include LogicLib.nsh

; electron-builder's flag test, without the StdUtils plugin.
!macro _isUpdated _a _b _t _f
  ${GetParameters} $R9
  ClearErrors
  ${GetOptions} $R9 "--updated" $R9
  IfErrors `${_f}` `${_t}`
!macroend
!define isUpdated `"" isUpdated ""`
!macro _isForceRun _a _b _t _f
  ${GetParameters} $R9
  ClearErrors
  ${GetOptions} $R9 "--force-run" $R9
  IfErrors `${_f}` `${_t}`
!macroend
!define isForceRun `"" isForceRun ""`

; The installer is never elevated, so a plain Exec already runs as the user.
!macro AwesomeExecShellAsUser out file verb args
  Exec '"${file}" ${args}'
  StrCpy ${out} ""
!macroend
!define StdUtils.ExecShellAsUser "!insertmacro AwesomeExecShellAsUser"

!define MUI_ICON "${BUILD_RESOURCES_DIR}\icon.ico"
!define MUI_UNICON "${BUILD_RESOURCES_DIR}\icon.ico"
!include "${BUILD_RESOURCES_DIR}\installer.nsh"

Name "${PRODUCT_NAME}"
OutFile "${OUTPUT_FILE}"
InstallDir "$LOCALAPPDATA\Programs\${PRODUCT_NAME}"
BrandingText "${PRODUCT_NAME} ${VERSION}"

Var previousDir ; this app's own earlier install, or a per-user Electron install
Var legacyDir   ; Electron install to migrate
Var legacyRoot  ; HKCU or HKLM

; Setup may be a child of the app (both updaters spawn it), so never /T and never our own PID.
; Builds up to the last Node-sidecar release run node.exe, which exits on stdin EOF once the app is gone; it is never killed by name.
!macro closeRunningApp
  System::Call 'kernel32::GetCurrentProcessId()i.R8'
  !insertmacro isAppRunning
  StrCpy $R3 $R1 ; the app was seen running
  ${If} $R1 == 1
  ${AndIf} ${isUpdated}
    !insertmacro waitForAppExit 20 ; the updating app is already quitting: up to 10 s
  ${EndIf}
  ${If} $R1 == 1
    ${IfNot} ${Silent}
    ${AndIfNot} ${isUpdated}
      MessageBox MB_OKCANCEL|MB_ICONINFORMATION "Awesome Downloader is running. Setup will close it; active downloads pause and can be resumed." IDOK +2
      Quit
    ${EndIf}
    nsExec::Exec 'taskkill /F /IM "${APP_EXECUTABLE_FILENAME}" /FI "PID ne $R8"'
    Pop $R0
    nsExec::Exec 'taskkill /F /IM "${LEGACY_EXE}" /FI "PID ne $R8"'
    Pop $R0
    !insertmacro waitForAppExit 10
  ${EndIf}
  ${If} $R3 == 1
    Sleep 2000 ; builds up to the last Node-sidecar release: grace for the sidecar to see stdin EOF and release runtime\node.exe
  ${EndIf}
!macroend

; Sets $R1 to 1 while either app executable is running.
!macro isAppRunning
  StrCpy $R1 0
  !insertmacro isRunning "${APP_EXECUTABLE_FILENAME}"
  !insertmacro isRunning "${LEGACY_EXE}"
!macroend

; Polls every 500 ms, at most TRIES times, until neither executable runs; leaves $R1.
!macro waitForAppExit TRIES
  ${For} $R4 1 ${TRIES}
    Sleep 500
    !insertmacro isAppRunning
    ${IfThen} $R1 == 0 ${|} ${ExitFor} ${|}
  ${Next}
!macroend

; Sets $R1 to 1 when IMAGE is running. CSV rows start with a quote; "INFO: No tasks" does not.
!macro isRunning IMAGE
  nsExec::ExecToStack 'tasklist /NH /FO CSV /FI "IMAGENAME eq ${IMAGE}"'
  Pop $R0
  Pop $R2
  StrCpy $R2 $R2 1
  ${If} $R2 == '"'
    StrCpy $R1 1
  ${EndIf}
!macroend

Function .onInit
  SetShellVarContext current
  SetRegView 64 ; electron-builder wrote its x64 install keys in the 64-bit view
  ReadRegStr $previousDir HKCU "${INSTALL_REGISTRY_KEY}" InstallLocation
  ReadRegStr $legacyDir HKCU "${LEGACY_KEY}" InstallLocation
  ${If} $legacyDir != ""
    StrCpy $legacyRoot HKCU
    StrCpy $previousDir $legacyDir
  ${Else}
    ReadRegStr $legacyDir HKLM "${LEGACY_KEY}" InstallLocation
    ${If} $legacyDir != ""
      StrCpy $legacyRoot HKLM
    ${ElseIf} ${FileExists} "$INSTDIR\resources\app.asar"
      StrCpy $legacyRoot HKCU
      StrCpy $legacyDir $INSTDIR
    ${EndIf}
  ${EndIf}
  ${If} $previousDir != ""
    StrCpy $INSTDIR $previousDir
  ${EndIf}
  !insertmacro closeRunningApp
FunctionEnd

Function directoryPre
  ${If} ${isUpdated}
  ${OrIf} $previousDir != ""
    Abort
  ${EndIf}
FunctionEnd

; RMDir /r $INSTDIR on uninstall must only ever remove an app-named folder.
Function directoryLeave
  ${GetFileName} $INSTDIR $R0
  ${If} $R0 != "${PRODUCT_NAME}"
    StrCpy $INSTDIR "$INSTDIR\${PRODUCT_NAME}"
  ${EndIf}
FunctionEnd

!define MUI_PAGE_CUSTOMFUNCTION_PRE directoryPre
!define MUI_PAGE_CUSTOMFUNCTION_LEAVE directoryLeave
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro customPageAfterChangeDir
!insertmacro MUI_PAGE_INSTFILES
!insertmacro customFinishPage
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

; Removes the Electron v0.1.x install with its own uninstaller, as electron-builder's
; uninstallOldVersion does. --updated keeps its browser registration (customUnInstall).
Function migrateElectron
  ${If} $legacyDir == ""
  ${OrIfNot} ${FileExists} "$legacyDir\${UNINSTALLER}"
    Return
  ${EndIf}
  ${If} $legacyRoot == HKLM
    ReadRegDWORD $0 HKLM "${LEGACY_KEY}" AutomaticBrowserSetup
  ${Else}
    ReadRegDWORD $0 HKCU "${LEGACY_KEY}" AutomaticBrowserSetup
  ${EndIf}
  ${If} $0 == 1
    WriteRegDWORD HKCU "${INSTALL_REGISTRY_KEY}" AutomaticBrowserSetup 1
    ; The helper registered the old folder as owner; uninstall must release that one.
    ${If} $legacyDir != $INSTDIR
      WriteRegStr HKCU "${INSTALL_REGISTRY_KEY}" LegacyBrowserSetupOwner $legacyDir
    ${EndIf}
  ${EndIf}
  InitPluginsDir
  CopyFiles /SILENT "$legacyDir\${UNINSTALLER}" "$PLUGINSDIR\old-uninstaller.exe"
  ${If} $legacyRoot == HKLM
    ; An all-users install needs an elevated uninstaller; its own UAC relaunch cannot be waited on.
    !insertmacro AwesomeShellExecResult "runas" "$PLUGINSDIR\old-uninstaller.exe" '/S /allusers --updated _?=$legacyDir' $0 $1
  ${Else}
    StrCpy $1 0
    ClearErrors
    ExecWait '"$PLUGINSDIR\old-uninstaller.exe" /S /currentuser --updated _?=$legacyDir' $0
    ${If} ${Errors}
      StrCpy $1 1
    ${EndIf}
  ${EndIf}
  ${If} $1 != 0
  ${OrIf} $0 != 0
    MessageBox MB_OK|MB_ICONSTOP "Setup could not remove the previous version of Awesome Downloader (error $0/$1). Nothing was changed; run Setup again and approve the Windows permission prompt." /SD IDOK
    SetErrorLevel 2
    Quit
  ${EndIf}
  RMDir /r "$INSTDIR\resources"
  RMDir /r "$INSTDIR\locales"
FunctionEnd

Section "Install"
  SetDetailsPrint textonly
  ; Silent /D= installs and inherited install folders skip the directory page; apply its guard here.
  ; The default legacy folder (oneClick=false uses productName) already passes; a custom-named one
  ; gets an app-named subfolder, after the old uninstaller has cleared the old one.
  Call directoryLeave
  Call migrateElectron
  SetOutPath $INSTDIR
  ; Drops everything an earlier build installed (app\node_modules, core, sidecar, desktop, runtime\node.exe and npm).
  RMDir /r "$INSTDIR\app"
  RMDir /r "$INSTDIR\runtime"
  RMDir /r "$INSTDIR\licenses"
  File /r "${STAGING_DIR}\*.*"
  WriteUninstaller "$INSTDIR\${UNINSTALLER}"

  WriteRegStr HKCU "${INSTALL_REGISTRY_KEY}" InstallLocation $INSTDIR
  WriteRegStr HKCU "${UNINSTALL_KEY}" DisplayName "${PRODUCT_NAME}"
  WriteRegStr HKCU "${UNINSTALL_KEY}" DisplayVersion "${VERSION}"
  WriteRegStr HKCU "${UNINSTALL_KEY}" Publisher "Awesome Downloader contributors"
  WriteRegStr HKCU "${UNINSTALL_KEY}" UninstallString '"$INSTDIR\${UNINSTALLER}"'
  WriteRegStr HKCU "${UNINSTALL_KEY}" QuietUninstallString '"$INSTDIR\${UNINSTALLER}" /S'
  WriteRegStr HKCU "${UNINSTALL_KEY}" InstallLocation $INSTDIR
  WriteRegStr HKCU "${UNINSTALL_KEY}" DisplayIcon "$INSTDIR\${APP_EXECUTABLE_FILENAME},0"

  CreateShortcut "$SMPROGRAMS\${PRODUCT_NAME}.lnk" "$INSTDIR\${APP_EXECUTABLE_FILENAME}"
  ; An update keeps the user's choice to delete the desktop shortcut; a migration
  ; replaces the one the Electron uninstaller just removed.
  ${IfNot} ${isUpdated}
  ${OrIf} $legacyDir != ""
  ${OrIf} ${FileExists} "$DESKTOP\${PRODUCT_NAME}.lnk"
    CreateShortcut "$DESKTOP\${PRODUCT_NAME}.lnk" "$INSTDIR\${APP_EXECUTABLE_FILENAME}"
  ${EndIf}

  !insertmacro customInstall

  ; electron-updater's silent installs relaunch only with --force-run; interactive ones use the finish page.
  ${If} ${Silent}
  ${AndIf} ${isForceRun}
    Exec '"$INSTDIR\${APP_EXECUTABLE_FILENAME}" --updated'
  ${EndIf}
SectionEnd

Function un.onInit
  SetShellVarContext current
  !insertmacro closeRunningApp
FunctionEnd

Section "Uninstall"
  !insertmacro customUnInstall
  ReadRegStr $R0 HKCU "${INSTALL_REGISTRY_KEY}" LegacyBrowserSetupOwner
  ${If} $R0 != ""
  ${AndIfNot} ${isUpdated}
    !insertmacro AwesomeShellExecResult "runas" "$PLUGINSDIR\AwesomeBrowserSetup.exe" '/remove /owner=$\"$R0$\"' $0 $1
  ${EndIf}
  DeleteRegValue HKCU "${RUN_KEY}" "${PRODUCT_NAME}"
  ; An update keeps the torrent registration: until the app starts again, links would have no handler.
  ${IfNot} ${isUpdated}
    DeleteRegKey HKCU "Software\Classes\AwesomeDownloader.Torrent"
    DeleteRegValue HKCU "Software\Classes\.torrent\OpenWithProgids" "AwesomeDownloader.Torrent"
    DeleteRegKey HKCU "Software\Classes\AwesomeDownloader.Magnet"
    DeleteRegValue HKCU "Software\RegisteredApplications" "${PRODUCT_NAME}"
    ; Another torrent client may own magnet links. Our command starts with the quoted path of an exe in $INSTDIR.
    ReadRegStr $R0 HKCU "Software\Classes\magnet\shell\open\command" ""
    StrLen $R1 '"$INSTDIR\'
    StrCpy $R0 $R0 $R1
    ${If} $R0 == '"$INSTDIR\'
      DeleteRegKey HKCU "Software\Classes\magnet"
    ${EndIf}
  ${EndIf}
  Delete "$SMPROGRAMS\${PRODUCT_NAME}.lnk"
  Delete "$DESKTOP\${PRODUCT_NAME}.lnk"
  SetOutPath $TEMP
  RMDir /r $INSTDIR
  DeleteRegKey HKCU "${UNINSTALL_KEY}"
  DeleteRegKey HKCU "${INSTALL_REGISTRY_KEY}"
SectionEnd
