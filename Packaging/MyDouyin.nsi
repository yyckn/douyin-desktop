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

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "SimpChinese"
Var PreviousInstall

Function .onInit
  ; The x86 app also runs under WOW64. The two native builds require a matching OS.
  ${IfNot} ${AtLeastBuild} 19041
!ifdef ARM64_BUILD
  ${OrIfNot} ${IsNativeARM64}
!else ifndef X86_BUILD
  ${OrIfNot} ${IsNativeAMD64}
!endif
    MessageBox MB_ICONSTOP "此安装包适用于 Windows 10 2004 或更新版本的 ${APP_ARCH} 系统。" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}


  ReadEnvStr $0 "DOTNET_ROOT_${ENV_ARCH}"
  IfFileExists "$0\shared\Microsoft.NETCore.App\10.0.*" runtimeFound
!ifdef X86_BUILD
  ReadEnvStr $0 "DOTNET_ROOT(x86)"
  IfFileExists "$0\shared\Microsoft.NETCore.App\10.0.*" runtimeFound
!endif
  ; .NET registers architecture-specific install locations in the 32-bit view.
  SetRegView 32
  ReadRegStr $0 HKLM "SOFTWARE\dotnet\Setup\InstalledVersions\${APP_ARCH}" "InstallLocation"
  IfFileExists "$0\shared\Microsoft.NETCore.App\10.0.*" runtimeFound
!ifdef X86_BUILD
  IfFileExists "$PROGRAMFILES32\dotnet\shared\Microsoft.NETCore.App\10.0.*" runtimeFound
!else
  ReadEnvStr $0 "DOTNET_ROOT"
  IfFileExists "$0\shared\Microsoft.NETCore.App\10.0.*" runtimeFound
  SetRegView 64
  ReadRegStr $0 HKLM "SOFTWARE\dotnet\Setup\InstalledVersions\${APP_ARCH}" "InstallLocation"
  SetRegView 32
  IfFileExists "$0\shared\Microsoft.NETCore.App\10.0.*" runtimeFound
  IfFileExists "$PROGRAMFILES64\dotnet\shared\Microsoft.NETCore.App\10.0.*" runtimeFound
!endif
  MessageBox MB_ICONINFORMATION|MB_YESNO "首次启动需要 .NET 10 Runtime（${APP_ARCH}）。安装可以继续，是否打开微软的运行时下载页面？" /SD IDNO IDNO done
  ExecShell "open" "https://dotnet.microsoft.com/download/dotnet/10.0"
  Return
  runtimeFound:
  ReadRegStr $PreviousInstall HKCU "${UNINSTALL_KEY}" "InstallLocation"
  done:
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

; Return the main window in $3 only if its executable matches this installation.
Function FindInstalledWindow
  StrCpy $3 0
  findNext:
  System::Call 'user32::FindWindowExW(p 0, p r3, p 0, w "${APP_NAME}") p.r3'
  StrCmp $3 0 done
  System::Call 'user32::GetWindowThreadProcessId(p r3, *i .r4) i.r5'
  StrCmp $5 0 findNext
  System::Call 'kernel32::OpenProcess(i 0x1000, i 0, i r4) p.r5'
  StrCmp $5 0 findNext
  System::Call 'kernel32::QueryFullProcessImageNameW(p r5, i 0, w .r6, *i ${NSIS_MAX_STRLEN}) i.r7'
  System::Call 'kernel32::CloseHandle(p r5)'
  StrCmp $7 0 findNext
  StrCmp $6 "$INSTDIR\MyDouyin.exe" done findNext
  done:
FunctionEnd

; Native TaskDialog: custom close action (100), Retry (4) and Cancel (2).
Function AskToCloseApp
  System::Call '*(&w64 "${APP_NAME} 安装") p.r4'
  System::Call '*(&w64 "${APP_NAME} 正在运行") p.r5'
  System::Call '*(&w128 "请先保存未完成的内容。关闭应用后，安装程序将自动继续。") p.r6'
  System::Call '*(&w32 "关闭抖音并继续安装") p.r7'
  System::Call '*(i 100, p r7) p.r8'
  ; TASKDIALOGCONFIG is 96 bytes in the 32-bit NSIS installer.
  System::Alloc 96
  Pop $9
  ; TD_WARNING_ICON is MAKEINTRESOURCEW(-1), a zero-extended WORD.
  System::Call '*$9(i 96, p $HWNDPARENT, p 0, i 8, i 0x18, p r4, p 65535, p r5, p r6, i 1, p r8, i 4)'
  System::Call 'comctl32::TaskDialogIndirect(p r9, *i .r0, p 0, p 0) i.r1'
  System::Free $9
  System::Free $8
  System::Free $7
  System::Free $6
  System::Free $5
  System::Free $4
  StrCmp $1 0 done
  MessageBox MB_ICONEXCLAMATION|MB_YESNOCANCEL|MB_DEFBUTTON2 "是否关闭${APP_NAME} 并继续安装？选择“否”将重新检查。" /SD IDCANCEL IDYES closeApp IDNO retryCheck
  StrCpy $0 2
  Return
  closeApp:
  StrCpy $0 100
  Return
  retryCheck:
  StrCpy $0 4
  done:
FunctionEnd

Function CheckForRunningApp
  ; Request write access without modifying either file. A mapped executable
  ; cannot be opened for writing until Windows has released it.
  StrCpy $2 0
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
  IfSilent cancel
  IntCmp $2 0 prompt
  IntOp $2 $2 - 1
  Sleep 200
  Goto checkAgain
  prompt:
  Call FindInstalledWindow
  StrCmp $3 0 locked
  Call AskToCloseApp
  StrCmp $0 4 checkAgain
  StrCmp $0 100 0 cancel
  ; Revalidate after the dialog. WM_CLOSE lets the app save and stop core.exe.
  Call FindInstalledWindow
  StrCmp $3 0 checkAgain
  System::Call 'user32::PostMessageW(p r3, i ${WM_CLOSE}, p 0, p 0) i.r0'
  StrCmp $0 0 locked
  StrCpy $2 50
  Goto checkAgain
  locked:
  MessageBox MB_ICONEXCLAMATION|MB_RETRYCANCEL "安装文件被占用或无法写入。请确认抖音 Desktop 已关闭，并检查安装目录的写入权限，然后点击“重试”。" /SD IDCANCEL IDRETRY checkAgain
  cancel:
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
!ifdef TILE_PACKAGE
  ; Only Windows 10 has resizable Start tiles. Keep the Win32 link if deployment fails.
  ${If} ${AtMostBuild} 21999
    File /oname=StartTiles.msix "${TILE_PACKAGE}"
    nsExec::ExecToLog '"$WINDIR\Sysnative\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -Command "Add-AppxPackage -Path .\StartTiles.msix -ExternalLocation (Get-Location).Path -ErrorAction Stop"'
    Pop $0
    ${If} $0 == 0
      WriteRegStr HKCU "${UNINSTALL_KEY}" "TileLocation" "$INSTDIR"
      !insertmacro RemoveOwnedLink "$SMPROGRAMS\${APP_NAME}.lnk"
    ${EndIf}
    Delete "$INSTDIR\StartTiles.msix"
  ${EndIf}
!endif
  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayName" "${APP_NAME}"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayVersion" "${FILE_VERSION}"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayIcon" "$INSTDIR\MyDouyin.exe"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegDWORD HKCU "${UNINSTALL_KEY}" "EstimatedSize" ${SIZE_KIB}
  WriteRegDWORD HKCU "${UNINSTALL_KEY}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINSTALL_KEY}" "NoRepair" 1
  ; Older clients also use this installer for silent, side-by-side upgrades.
  ; Migrate existing pins before returning, without activating either window.
  ${If} $PreviousInstall != ""
    ExecWait '"$INSTDIR\MyDouyin.exe" --repair-taskbar' $0
  ${EndIf}
SectionEnd

Section "Uninstall"
  SetShellVarContext current
  SetOutPath "$TEMP"
  ReadRegStr $0 HKCU "${UNINSTALL_KEY}" "TileLocation"
  ${If} $0 == "$INSTDIR"
    nsExec::ExecToLog '"$WINDIR\Sysnative\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -Command "Get-AppxPackage -Name yyckn.DouyinDesktop | Where-Object Publisher -eq $\'CN=yyckn$\' | Remove-AppxPackage"'
    Pop $0
  ${EndIf}
  !include "${UNINSTALL_LIST}"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
  !insertmacro RemoveOwnedLink "$SMPROGRAMS\${APP_NAME}.lnk"
  !insertmacro RemoveOwnedLink "$DESKTOP\${APP_NAME}.lnk"
  DeleteRegKey HKCU "Software\Classes\AppUserModelId\MyDouyin.WinUI.Downloads"
  DeleteRegKey HKCU "Software\Classes\mydouyin-download"
  DeleteRegKey HKCU "${UNINSTALL_KEY}"
SectionEnd
