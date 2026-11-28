@echo off
chcp 65001 >nul
set PYTHONIOENCODING=utf-8
title 大肥鱼也要看 - 电脑端
cd /d "%~dp0"

echo ============================================
echo   大肥鱼也要看 · 电脑端
echo ============================================
echo.
echo  提示：手机 App 要先点「启动」，并和这台电脑连同一个 WiFi。
echo.

if exist "dfy\dfy.exe" (
    echo  正在启动「看 + 听 + 说话」界面...
    dfy\dfy.exe talk --ip auto
) else (
    echo  没找到 dfy\dfy.exe，检查一下文件夹是否完整。
)

echo.
echo 程序已退出。按任意键关闭窗口。
pause >nul
