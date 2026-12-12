@echo off
REM WPF 端已于 2026-12-08 退役（源码删除，历史在 git 里）。
REM 桌面端入口统一走 run-desktop.cmd；这个脚本保留只为兼容旧习惯。
call "%~dp0run-desktop.cmd" %*
