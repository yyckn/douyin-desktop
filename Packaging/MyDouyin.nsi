Unicode true

!include "MUI2.nsh"
!include "WinVer.nsh"
!include "x64.nsh"

!include "Win\COM.nsh"
!define APP_NAME "抖音 Desktop"
!define UNINSTALL_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\MyDouyin.WinUI3"

Name "${APP_NAME}"
OutFile "${OUTPUT_FILE}"
InstallDir "$LOCALAPPDATA\Programs\MyDouyin.WinUI"
InstallDirRegKey HKCU "${UNINSTALL_KEY}" "InstallLocation"
RequestExecutionLevel user
SetCompressor zlib

VIProductVersion "${FILE_VERSION}"
VIAddVersionKey "ProductName" "${APP_NAME}"
VIAddVersionKey "FileDescription" "${APP_NAME} Setup"
VIAddVersionKey "FileVersion" "${FILE_VERSION}"
VIAddVersionKey "LegalCopyright" "Copyright 2026 margbug01 (upstream). See NOTICE."

!define MUI_ICON "${PUBLISH_DIR}\Assets\MyDouyin.ico"
!define MUI_FINISHPAGE_RUN "$INSTDIR\MyDouyin.exe"
!define MUI_FINISHPAGE_RUN_NOTCHECKED

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "SimpChinese"

Function .onInit
  ${IfNot} ${IsNativeAMD64}
  ${OrIfNot} ${AtLeastBuild} 19041
    MessageBox MB_ICONSTOP "此安装包适用于 Windows 10 2004 或更新版本的 x64 系统。" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}


  ReadEnvStr $0 "DOTNET_ROOT_X64"
  IfFileExists "$0\shared\Microsoft.NETCore.App\10.0.*" runtimeFound
  ReadEnvStr $0 "DOTNET_ROOT"
  IfFileExists "$0\shared\Microsoft.NETCore.App\10.0.*" runtimeFound
  SetRegView 64
  ReadRegStr $0 HKLM "SOFTWARE\dotnet\Setup\InstalledVersions\x64" "InstallLocation"
  SetRegView 32
  IfFileExists "$0\shared\Microsoft.NETCore.App\10.0.*" runtimeFound
  IfFileExists "$PROGRAMFILES64\dotnet\shared\Microsoft.NETCore.App\10.0.*" runtimeFound
  MessageBox MB_ICONINFORMATION|MB_YESNO "首次启动需要 .NET 10 Runtime（x64）。安装可以继续，是否打开微软的运行时下载页面？" /SD IDNO IDNO runtimeFound
  ExecShell "open" "https://dotnet.microsoft.com/download/dotnet/10.0"
  runtimeFound:
FunctionEnd

!macro RemoveOwnedLink LINK
  ${If} ${FileExists} "${LINK}"
    !insertmacro ComHlpr_CreateInProcInstance ${CLSID_ShellLink} ${IID_IShellLink} r0 ""
    ${If} $0 P<> 0
      ${IUnknown::QueryInterface} $0 '("${IID_IPersistFile}",.r1)'
      ${If} $1 P<> 0
        ${IPersistFile::Load} $1 '("${LINK}",0).r2'
        ${If} $2 = 0
          ${IShellLink::GetPath} $0 '(.r3,${NSIS_MAX_STRLEN},0,0).r2'
          ${If} $2 = 0
          ${AndIf} $3 == "$INSTDIR\MyDouyin.exe"
            Delete "${LINK}"
          ${EndIf}
        ${EndIf}
        ${IUnknown::Release} $1 ""
      ${EndIf}
      ${IUnknown::Release} $0 ""
    ${EndIf}
  ${EndIf}
!macroend

Function CheckForRunningApp
  ; Request write access without modifying either file. A mapped executable
  ; cannot be opened for writing until Windows has released it.
  checkAgain:
  StrCpy $1 "$INSTDIR\MyDouyin.exe"
  checkFile:
  IfFileExists "$1" 0 nextFile
  System::Call 'kernel32::CreateFileW(w r1, i 0x40000000, i 7, p 0, i 3, i 0, p 0) p.r0'
  StrCmp $0 -1 inUse
  System::Call 'kernel32::CloseHandle(p r0)'
  nextFile:
  StrCmp $1 "$INSTDIR\core.exe" done
  StrCpy $1 "$INSTDIR\core.exe"
  Goto checkFile
  inUse:
  MessageBox MB_ICONEXCLAMATION|MB_RETRYCANCEL "抖音 Desktop 正在运行或安装文件被占用。请先关闭应用，再点击“重试”继续更新。$\r$\n$\r$\n如果已经关闭，请检查安装目录的写入权限。" /SD IDCANCEL IDRETRY checkAgain
  SetErrorLevel 32
  Abort
  done:
FunctionEnd

Section "Install"
  Call CheckForRunningApp
  SetShellVarContext current
  SetOutPath "$INSTDIR"
  SetOverwrite on
  File /r "${PUBLISH_DIR}\*"

  WriteUninstaller "$INSTDIR\Uninstall.exe"
  !insertmacro RemoveOwnedLink "$SMPROGRAMS\MyDouyin WinUI 3.lnk"
  !insertmacro RemoveOwnedLink "$DESKTOP\MyDouyin WinUI 3.lnk"
  CreateShortcut "$SMPROGRAMS\${APP_NAME}.lnk" "$INSTDIR\MyDouyin.exe" "" "$INSTDIR\MyDouyin.exe"
  CreateShortcut "$DESKTOP\${APP_NAME}.lnk" "$INSTDIR\MyDouyin.exe" "" "$INSTDIR\MyDouyin.exe"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayName" "${APP_NAME}"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayVersion" "${FILE_VERSION}"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayIcon" "$INSTDIR\MyDouyin.exe"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegDWORD HKCU "${UNINSTALL_KEY}" "EstimatedSize" ${SIZE_KIB}
  WriteRegDWORD HKCU "${UNINSTALL_KEY}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINSTALL_KEY}" "NoRepair" 1
SectionEnd

Section "Uninstall"
  SetShellVarContext current
  SetOutPath "$TEMP"
  !include "${UNINSTALL_LIST}"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
  !insertmacro RemoveOwnedLink "$SMPROGRAMS\${APP_NAME}.lnk"
  !insertmacro RemoveOwnedLink "$DESKTOP\${APP_NAME}.lnk"
  DeleteRegKey HKCU "Software\Classes\AppUserModelId\MyDouyin.WinUI.Downloads"
  DeleteRegKey HKCU "Software\Classes\mydouyin-download"
  DeleteRegKey HKCU "${UNINSTALL_KEY}"
SectionEnd
