@echo off
setlocal EnableExtensions
chcp 65001 >nul

set "SCRIPT_DIR=%~dp0"
set "PS_EXE=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
if not exist "%PS_EXE%" (
  echo [WinDiskLens] 未找到 64 位 Windows PowerShell: "%PS_EXE%"
  pause
  exit /b 4
)

echo ============================================================
echo   WinDiskLens v1.0  (仅只读分析，不删除/不迁移/不改系统)
echo ============================================================
echo.
echo  - 扫描目标 : C:\ (仅读取元数据，不读取任何用户文件正文)
echo  - 默认输出 : D:\WinDiskLens (绝不静默写入 C 盘)
echo  - 隐私提示 : 报告仅保存在本地，可能包含路径、用户名与软件清单
echo.
set "OUT_ROOT=D:\WinDiskLens"
set /p "USER_OUT=请输入输出目录 (直接回车默认 D:\WinDiskLens，输入 Q 退出): "
if /i "%USER_OUT%"=="Q" exit /b 0
if not "%USER_OUT%"=="" set "OUT_ROOT=%USER_OUT%"

echo.
echo 即将开始只读扫描，输出目录: "%OUT_ROOT%"
set /p "CONFIRM=确认开始？(Y/N): "
if /i not "%CONFIRM%"=="Y" exit /b 0

"%PS_EXE%" -NoProfile -File "%SCRIPT_DIR%src\Invoke-WinDiskLens.ps1" -OutputRoot "%OUT_ROOT%"
set "EXIT_CODE=%ERRORLEVEL%"

echo.
echo [WinDiskLens] 退出码: %EXIT_CODE%
pause
exit /b %EXIT_CODE%
