@echo off
chcp 65001 >nul
set PYTHONIOENCODING=utf-8
set HF_ENDPOINT=https://hf-mirror.com
title 大肥鱼也要看 - 听见（Whisper 语音识别）
cd /d "%~dp0"

echo ============================================
echo   听见：把手机麦克风的声音转成文字
echo ============================================
echo.
echo  首次运行会下载模型（base 约 145MB），
echo  国内网络已经默认走 hf-mirror.com 镜像。
echo  下载完就会开始听，说话就会出文字。
echo.
echo  想更准可以按 Ctrl+C 后改：HearWhisper.exe --model small
echo.

HearWhisper.exe --ip auto --model base

echo.
echo 程序已退出。按任意键关闭窗口。
pause >nul
