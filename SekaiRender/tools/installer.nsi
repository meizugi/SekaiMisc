; SekaiRender — Windows Setup Installer (NSIS 3 MUI2)
; Built via tools/build_installer.py

Unicode True
ManifestDPIAware true

!ifndef APP_NAME
  !define APP_NAME "SekaiRender"
!endif
!ifndef APP_EXE
  !define APP_EXE "SekaiRender.exe"
!endif
!ifndef APP_VERSION
  !define APP_VERSION "1.0.0"
!endif
!ifndef APP_PUBLISHER
  !define APP_PUBLISHER "SekaiMisc"
!endif
!ifndef STAGE_DIR
  !error "STAGE_DIR must be defined via /DSTAGE_DIR=..."
!endif
!ifndef OUT_FILE
  !error "OUT_FILE must be defined via /DOUT_FILE=..."
!endif
!ifndef ASSETS_DIR
  !error "ASSETS_DIR must be defined via /DASSETS_DIR=..."
!endif

!define UNINST_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\SekaiRender"

Name "${APP_NAME} ${APP_VERSION}"
OutFile "${OUT_FILE}"
InstallDir "$LOCALAPPDATA\Programs\SekaiRender"
InstallDirRegKey HKCU "${UNINST_KEY}" "InstallLocation"
RequestExecutionLevel user
ShowInstDetails show
ShowUninstDetails show
SetCompressor zlib

!include "MUI2.nsh"
!include "FileFunc.nsh"

; Branding & Proseka Icon / 3DMV Artwork
!define MUI_ABORTWARNING
!define MUI_ICON "${ASSETS_DIR}\app_icon.ico"
!define MUI_UNICON "${ASSETS_DIR}\app_icon.ico"
!define MUI_WELCOMEFINISHPAGE_BITMAP "${ASSETS_DIR}\installer_welcome.bmp"
!define MUI_WELCOMEFINISHPAGE_BITMAP_STRETCH AspectFitHeight
!define MUI_UNWELCOMEFINISHPAGE_BITMAP "${ASSETS_DIR}\installer_welcome.bmp"
!define MUI_UNWELCOMEFINISHPAGE_BITMAP_STRETCH AspectFitHeight
!define MUI_HEADERIMAGE
!define MUI_HEADERIMAGE_RIGHT
!define MUI_HEADERIMAGE_BITMAP "${ASSETS_DIR}\installer_header.bmp"
!define MUI_HEADERIMAGE_UNBITMAP "${ASSETS_DIR}\installer_header.bmp"

ReserveFile "${ASSETS_DIR}\installer_welcome.bmp"
ReserveFile "${ASSETS_DIR}\installer_header.bmp"

; Welcome Page copy (plain ASCII so it never mojibakes)
!define MUI_WELCOMEPAGE_TITLE "Welcome to ${APP_NAME} Setup"
!define MUI_WELCOMEPAGE_TEXT "This wizard will install ${APP_NAME} on your computer.$\r$\n$\r$\nPlay and export Project SEKAI 3DMVs and 3D Gacha Pull animations in HD/60fps with custom character lineups, costumes, synced audio, pause, mute, Cut-In scenes, and Solo Virtual Lives - no Unity or Python required.$\r$\n$\r$\nSongs, outfits, and gacha assets are downloaded automatically on demand when you select them.$\r$\n$\r$\nClick Next to continue."

; Finish Page - Launch App checkbox
!define MUI_FINISHPAGE_TITLE "${APP_NAME} Installed"
!define MUI_FINISHPAGE_RUN "$INSTDIR\${APP_EXE}"
!define MUI_FINISHPAGE_RUN_TEXT "Launch ${APP_NAME}"
!define MUI_PAGE_CUSTOMFUNCTION_PRE EnsureFinishWizardBitmap

; Installer Pages
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH

Function EnsureFinishWizardBitmap
  InitPluginsDir
  IfFileExists "$PLUGINSDIR\modern-wizard.bmp" +2 0
    File "/oname=$PLUGINSDIR\modern-wizard.bmp" "${ASSETS_DIR}\installer_welcome.bmp"
FunctionEnd

; Uninstaller Pages
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "English"

; Version info embedded in Setup EXE properties
VIProductVersion "${APP_VERSION}.0"
VIAddVersionKey /LANG=${LANG_ENGLISH} "ProductName" "${APP_NAME}"
VIAddVersionKey /LANG=${LANG_ENGLISH} "FileDescription" "${APP_NAME} Setup"
VIAddVersionKey /LANG=${LANG_ENGLISH} "CompanyName" "${APP_PUBLISHER}"
VIAddVersionKey /LANG=${LANG_ENGLISH} "FileVersion" "${APP_VERSION}"
VIAddVersionKey /LANG=${LANG_ENGLISH} "ProductVersion" "${APP_VERSION}"

Section "${APP_NAME} (Required)" SecCore
  SectionIn RO
  SetOutPath "$INSTDIR"

  ; Clean stale Python/UI runtime files during in-place upgrades while preserving data/ and output/
  RMDir /r "$INSTDIR\_internal"

  ; Always overwrite application, Unity player, and tool binaries
  ClearErrors
  SetOverwrite on
  File "${STAGE_DIR}\${APP_EXE}"
  File /r "${STAGE_DIR}\_internal"
  File /r "${STAGE_DIR}\player"
  File /r "${STAGE_DIR}\tools"
  IfErrors 0 core_files_ok
    SetErrorLevel 2
    Abort "Failed to overwrite SekaiRender files. Close any running SekaiRender windows and try again."
  core_files_ok:

  ; Preserve newer in-app updated JP master DB / abcache / bundles on upgrade,
  ; while installing bundled data for fresh installs and older installations.
  SetOverwrite ifnewer
  SetOutPath "$INSTDIR\data"
  File /r "${STAGE_DIR}\data\*.*"
  SetOverwrite on
  SetOutPath "$INSTDIR"

  ; Create writable output folder
  CreateDirectory "$INSTDIR\output"

  ; Write uninstaller
  WriteUninstaller "$INSTDIR\Uninstall.exe"

  ; Compute installed size for Windows Apps & Features
  ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
  IntFmt $0 "0x%08X" $0

  ; Register in HKCU Add/Remove Programs (no admin required)
  WriteRegStr HKCU "${UNINST_KEY}" "DisplayName" "${APP_NAME}"
  WriteRegStr HKCU "${UNINST_KEY}" "DisplayVersion" "${APP_VERSION}"
  WriteRegStr HKCU "${UNINST_KEY}" "Publisher" "${APP_PUBLISHER}"
  WriteRegStr HKCU "${UNINST_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${UNINST_KEY}" "DisplayIcon" "$INSTDIR\${APP_EXE},0"
  WriteRegStr HKCU "${UNINST_KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKCU "${UNINST_KEY}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegDWORD HKCU "${UNINST_KEY}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINST_KEY}" "NoRepair" 1
  WriteRegDWORD HKCU "${UNINST_KEY}" "EstimatedSize" "$0"
SectionEnd

Section "Create Desktop Shortcut" SecDesktop
  SetOutPath "$INSTDIR"
  CreateShortCut "$DESKTOP\${APP_NAME}.lnk" "$INSTDIR\${APP_EXE}" "" "$INSTDIR\${APP_EXE}" 0
SectionEnd

Section "Create Start Menu Shortcut" SecStartMenu
  SetOutPath "$INSTDIR"
  CreateDirectory "$SMPROGRAMS\${APP_NAME}"
  CreateShortCut "$SMPROGRAMS\${APP_NAME}\${APP_NAME}.lnk" "$INSTDIR\${APP_EXE}" "" "$INSTDIR\${APP_EXE}" 0
  CreateShortCut "$SMPROGRAMS\${APP_NAME}\Uninstall ${APP_NAME}.lnk" "$INSTDIR\Uninstall.exe" "" "$INSTDIR\Uninstall.exe" 0
SectionEnd

!insertmacro MUI_FUNCTION_DESCRIPTION_BEGIN
  !insertmacro MUI_DESCRIPTION_TEXT ${SecCore} "Core application, standalone 3DMV & Gacha Unity player, audio decoder, FFmpeg, and JP catalog."
  !insertmacro MUI_DESCRIPTION_TEXT ${SecDesktop} "Adds a ${APP_NAME} shortcut with the Project SEKAI icon to your Desktop."
  !insertmacro MUI_DESCRIPTION_TEXT ${SecStartMenu} "Adds ${APP_NAME} and its Uninstaller to the Windows Start Menu."
!insertmacro MUI_FUNCTION_DESCRIPTION_END

Section "Uninstall"
  ; Remove shortcuts
  Delete "$DESKTOP\${APP_NAME}.lnk"
  Delete "$SMPROGRAMS\${APP_NAME}\${APP_NAME}.lnk"
  Delete "$SMPROGRAMS\${APP_NAME}\Uninstall ${APP_NAME}.lnk"
  RMDir "$SMPROGRAMS\${APP_NAME}"

  ; Remove installed runtime & cache directories (preserve user output/ MP4s if non-empty)
  Delete "$INSTDIR\${APP_EXE}"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir /r "$INSTDIR\_internal"
  RMDir /r "$INSTDIR\player"
  RMDir /r "$INSTDIR\tools"
  RMDir /r "$INSTDIR\data"
  RMDir "$INSTDIR\output"
  RMDir "$INSTDIR"

  ; Remove Add/Remove Programs entry
  DeleteRegKey HKCU "${UNINST_KEY}"
SectionEnd
