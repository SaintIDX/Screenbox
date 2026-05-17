@echo off
cd /d "%~dp0"

python -c "import PyQt5" 2>nul
if errorlevel 1 (
    echo Asennetaan riippuvuudet...
    pip install -r requirements.txt
)

python screenbox.py
