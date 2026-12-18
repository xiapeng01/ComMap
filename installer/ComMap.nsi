; ComMap NSIS installer.
; Both installers share this script and are differentiated by /D parameters:
;   /DAPP_VERSION=0.1.1234.5678
;   /DVARIANT_ID=FrameworkDependent|SelfContained
;   /DVARIANT_NAME="without runtime|with runtime"
;   /DPAYLOAD_DIR=<publish output directory>
;   /DOUTFILE=<setup exe path>
;   /DCHECK_DOTNET_RUNTIME=1   (only for the package that does not ship the runtime)
;   /DCHECK_VC_RUNTIME=1

!define APP_NAME "ComMap"
!define APP_PUBLISHER "Mica Apps"
!define APP_EXE "ComMap.exe"

!ifndef APP_VERSION
  !define APP_VERSION "0.0.0.0"
!endif
!ifndef VARIANT_ID
  !define VARIANT_ID "FrameworkDependent"
!endif
!ifndef VARIANT_NAME
  !define VARIANT_NAME "without runtime"
!endif
!ifndef CHECK_DOTNET_RUNTIME
  !define CHECK_DOTNET_RUNTIME 0
!endif
!ifndef CHECK_VC_RUNTIME
  !define CHECK_VC_RUNTIME 0
!endif
!ifndef PAYLOAD_DIR
  !error "PAYLOAD_DIR must be defined with /DPAYLOAD_DIR=..."
!endif
!ifndef OUTFILE
  !define OUTFILE "ComMap-${APP_VERSION}-${VARIANT_ID}-setup.exe"
!endif

!define UNINSTALL_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\ComMap-${VARIANT_ID}"

Name "${APP_NAME} ${APP_VERSION} (${VARIANT_NAME})"
OutFile "${OUTFILE}"
InstallDir "$LOCALAPPDATA\${APP_NAME}\${VARIANT_ID}"
RequestExecutionLevel user
SetCompressor /SOLID lzma
ShowInstDetails show
ShowUnInstDetails show

Var InstallAbort
Var NetFrameworkName
Var NetFrameworkFound

Page directory
Page instfiles
UninstPage uninstConfirm
UninstPage instfiles

; ---------------------------------------------------------------------------
; 安装前检查：进程占用 / VC++ 运行库 / .NET 运行时
; ---------------------------------------------------------------------------
Function .onInit
  SetRegView 64
  StrCpy $InstallAbort "0"

  Call CheckAppNotRunning
  Call CheckVcRuntime
  Call CheckDotNetRuntimes

  StrCmp $InstallAbort "1" 0 installProceed
  Abort
  installProceed:
FunctionEnd

Function un.onInit
  SetRegView 64
FunctionEnd

; ComMap 正在运行时覆盖安装会失败并留下半成品目录，直接阻止安装。
Function CheckAppNotRunning
  ClearErrors
  ; find.exe 找到目标进程时退出码为 0，未找到为 1，用退出码判断即可，无需任何插件。
  ExecWait '"$SYSDIR\cmd.exe" /c tasklist /FI "IMAGENAME eq ComMap.exe" /NH | "$SYSDIR\find.exe" /I "ComMap.exe" >NUL' $0
  IfErrors appCheckDone
  StrCmp $0 "0" 0 appCheckDone
  MessageBox MB_OK|MB_ICONEXCLAMATION "检测到 ComMap 正在运行，请先关闭 ComMap 后再重新运行安装程序。"
  StrCpy $InstallAbort "1"
  appCheckDone:
FunctionEnd

; 自包含包仍然依赖系统上的 VC++ 2015-2022 x64 运行库。
Function CheckVcRuntime
!if ${CHECK_VC_RUNTIME} == 1
  ReadRegStr $0 HKLM "SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64" "Installed"
  StrCmp $0 "1" vcRuntimeOk
  MessageBox MB_YESNO|MB_ICONEXCLAMATION "未检测到 Microsoft Visual C++ 2015-2022 (x64) 运行库，ComMap 可能无法启动。是否继续安装？" IDNO vcRuntimeAbort
  Return
  vcRuntimeAbort:
  StrCpy $InstallAbort "1"
  vcRuntimeOk:
!endif
FunctionEnd

; 检测 .NET 10 共享框架是否已安装：目录形如 C:\Program Files\dotnet\shared\<框架>\10.0.x。
; 输入：$NetFrameworkName = 框架目录名；输出：$NetFrameworkFound = "1" 已安装 / "0" 未安装
Function HasNet10Framework
  ClearErrors
  FindFirst $1 $2 "$PROGRAMFILES64\dotnet\shared\$NetFrameworkName\10.*"
  IfErrors 0 netFound
  ClearErrors
  FindFirst $1 $2 "$PROGRAMFILES32\dotnet\shared\$NetFrameworkName\10.*"
  IfErrors 0 netFound
  StrCpy $NetFrameworkFound "0"
  Return
  netFound:
  FindClose $1
  StrCpy $NetFrameworkFound "1"
FunctionEnd

; 不带运行时的安装包需要 .NET 10 运行时、.NET 10 桌面运行时与 ASP.NET Core 10 运行时。
; 探测逻辑始终编译，仅提示行为受 CHECK_DOTNET_RUNTIME 开关控制。
Function CheckDotNetRuntimes
  StrCpy $5 ""

  StrCpy $NetFrameworkName "Microsoft.NETCore.App"
  Call HasNet10Framework
  StrCmp $NetFrameworkFound "1" 0 netCheck1
    StrCpy $5 ".NET 10 运行时"
  netCheck1:

  StrCpy $NetFrameworkName "Microsoft.WindowsDesktop.App"
  Call HasNet10Framework
  StrCmp $NetFrameworkFound "1" 0 netCheck2
    StrCpy $5 "$5、.NET 10 桌面运行时"
  netCheck2:

  StrCpy $NetFrameworkName "Microsoft.AspNetCore.App"
  Call HasNet10Framework
  StrCmp $NetFrameworkFound "1" 0 netCheck3
    StrCpy $5 "$5、ASP.NET Core 10 运行时"
  netCheck3:

!if ${CHECK_DOTNET_RUNTIME} == 1
  StrCmp $5 "" netRuntimeOk
  MessageBox MB_YESNO|MB_ICONEXCLAMATION "本机缺少：$5 。本安装包不包含运行时，ComMap 将无法启动。是否继续安装？" IDNO netRuntimeAbort
  Return
  netRuntimeAbort:
  StrCpy $InstallAbort "1"
  netRuntimeOk:
!endif
FunctionEnd

Section "Install"
  ; 升级安装前先清空安装目录，避免旧版本残留文件被程序集解析优先加载而引发版本错配。
  ; .onInit 中的 CheckAppNotRunning 已确认 ComMap 未运行，此处删除是安全的。
  RMDir /r "$INSTDIR"
  SetOutPath "$INSTDIR"
  File /r "${PAYLOAD_DIR}\*.*"

  CreateDirectory "$SMPROGRAMS\${APP_NAME}"
  CreateShortCut "$SMPROGRAMS\${APP_NAME}\${APP_NAME} (${VARIANT_ID}).lnk" "$INSTDIR\${APP_EXE}"
  CreateShortCut "$DESKTOP\${APP_NAME} (${VARIANT_ID}).lnk" "$INSTDIR\${APP_EXE}"

  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayName" "${APP_NAME} ${APP_VERSION} (${VARIANT_NAME})"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayVersion" "${APP_VERSION}"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "Publisher" "${APP_PUBLISHER}"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegDWORD HKCU "${UNINSTALL_KEY}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINSTALL_KEY}" "NoRepair" 1

  WriteUninstaller "$INSTDIR\Uninstall.exe"
SectionEnd

Section "Uninstall"
  Delete "$SMPROGRAMS\${APP_NAME}\${APP_NAME} (${VARIANT_ID}).lnk"
  Delete "$DESKTOP\${APP_NAME} (${VARIANT_ID}).lnk"
  RMDir "$SMPROGRAMS\${APP_NAME}"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir /r "$INSTDIR"
  DeleteRegKey HKCU "${UNINSTALL_KEY}"
SectionEnd
