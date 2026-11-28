@echo off
chcp 65001 >nul
set PYTHONIOENCODING=utf-8
set HF_ENDPOINT=https://hf-mirror.com
title 大肥鱼也要看 - 常驻听（一直听你说话）
cd /d "%~dp0"

echo ============================================
echo   常驻听：启动一次，一直听
echo ============================================
echo.
echo  · 模型只加载一次（首次约 1 分钟），之后一直在线
echo  · 说完一句约 0.5 秒内出文字，写进 shots\heard.log
echo  · 手机 App 关掉服务 / 断网 12 秒后，这里会自动退出
echo  · 想手动停：按 Ctrl+C，或直接关掉这个窗口
echo.

HearWhisper.exe --ip auto --model base --resident

echo.
echo 已退出。按任意键关闭窗口。
pause >nul
