@echo off
rem Pipeline step 06 (optional): bakes every static sprite through the local DLSS5 network into offline PNG overrides.
REM ============================================================================
REM  PIPELINE STEP 06 - offline DLSS5 static-art bake.
REM  Optional. Runs each static sprite through your local DLSS5 network ONCE
REM  and writes same-resolution RGBA PNGs under the client override folder
REM  (GUO_ART_OVERRIDE, else %%APPDATA%%\GUO\overrides). The client then just
REM  draws them; there is no runtime inference. Weights stay in UO_DLSS_SRC.
REM
REM    06_dlss5_bake.bat count              count stored static sprites
REM    06_dlss5_bake.bat bake [--limit N]   bake (resumable)
REM    06_dlss5_bake.bat verify             prove size + alpha per sprite
REM    06_dlss5_bake.bat report             A/B contact sheet
REM
REM  See docs\dlss5_bake.md and tools\dlss5_bake\README.md.
REM ============================================================================
call "%~dp0..\_shared\common.bat" || exit /b 1
"%UO_PYTHON%" "%UO_TOOLS%\dlss5_bake\run.py" %*
exit /b %ERRORLEVEL%
