@echo off
setlocal EnableExtensions
chcp 65001 >nul
title sctdpiservices - Tek Tıkla Kur ve Çalıştır
cd /d "%~dp0"
set "SCT_PROJECT_DIR=%~dp0"

set "BUILD_ONLY=0"
if /I "%~1"=="--build-only" set "BUILD_ONLY=1"

echo ============================================================
echo   sctdpiservices - Tek Tıkla Kurulum ve Çalıştırma
echo ============================================================
echo.

if not exist "%~dp0build.ps1" (
    echo [HATA] build.ps1 dosyası bulunamadı!
    echo Lütfen bu dosyayı proje klasörünün içinden çalıştırın.
    echo.
    pause
    exit /b 1
)

rem If overwriting an existing exe while sctdpiservices.exe is running as Admin, self-elevate once
if exist "%~dp0sctdpiservices.exe" (
    tasklist /FI "IMAGENAME eq sctdpiservices.exe" 2>nul | find /I "sctdpiservices.exe" >nul
    if not errorlevel 1 (
        net session >nul 2>&1
        if errorlevel 1 (
            echo [!] sctdpiservices.exe şu an arka planda yönetici olarak çalışıyor.
            echo [*] Yeniden derlemek için Yönetici yetkisi isteniyor...
            powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath (Join-Path $env:SCT_PROJECT_DIR 'Kur_ve_Calistir.bat') -WorkingDirectory $env:SCT_PROJECT_DIR -Verb RunAs"
            if errorlevel 1 (
                echo.
                echo [HATA] Yönetici izni onaylanmadı. Sistem tepsisinden 'Kapatıp Çık' yapıp tekrar deneyin.
                echo.
                pause
                exit /b 1
            )
            exit /b 0
        )
    )
)

echo [*] Derleme başlatılıyor (GoodbyeDPI eksikse SHA-256 doğrulamalı indirilecek)...
echo.
powershell -NoProfile -ExecutionPolicy Bypass -Command "& (Join-Path $env:SCT_PROJECT_DIR 'build.ps1') -AutoDownload"
if errorlevel 1 (
    echo.
    echo ============================================================
    echo [HATA] Derleme başarısız oldu! Yukarıdaki hata mesajını inceleyin.
    echo ============================================================
    echo.
    pause
    exit /b 1
)

if "%BUILD_ONLY%"=="1" (
    echo.
    echo [OK] Derleme tamamlandı --build-only.
    exit /b 0
)

if not exist "%~dp0sctdpiservices.exe" (
    echo.
    echo [HATA] Derleme bitti ancak sctdpiservices.exe bulunamadı.
    echo Windows Defender veya antivirüs dosyayı karantinaya almış olabilir.
    echo.
    pause
    exit /b 1
)

echo.
echo [OK] Derleme tamamlandı! sctdpiservices.exe başlatılıyor...
powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath (Join-Path $env:SCT_PROJECT_DIR 'sctdpiservices.exe') -WorkingDirectory $env:SCT_PROJECT_DIR"
if errorlevel 1 (
    echo.
    echo [HATA] sctdpiservices.exe başlatılamadı - UAC izni iptal edilmiş olabilir.
    echo.
    pause
    exit /b 1
)

exit /b 0
