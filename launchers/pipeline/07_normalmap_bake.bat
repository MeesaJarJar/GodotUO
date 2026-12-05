@echo off
rem Pipeline step 07 (optional): bakes a tangent-space normal map for every static sprite into offline PNG overrides.
REM ============================================================================
REM  PIPELINE STEP 07 - offline static-art normal-map bake.
REM  Optional. Derives one tangent-space normal map per static sprite from
REM  luminance gradients and alpha edges, and writes native-resolution RGBA
REM  PNGs under the client override folder (GUO_ART_OVERRIDE, else
REM  %%APPDATA%%\GUO\overrides). The client then just samples them nearest;
REM  there is no runtime estimation.
REM
REM    07_normalmap_bake.bat count              count stored static sprites
REM    07_normalmap_bake.bat bake [--limit N]   bake (resumable)
REM    07_normalmap_bake.bat verify             prove size + alpha per sprite
REM
REM  See tools\normalmap_bake\README.md.
REM ============================================================================
call "%~dp0..\_shared\common.bat" || exit /b 1
"%UO_PYTHON%" "%UO_TOOLS%\normalmap_bake\run.py" %*
exit /b %ERRORLEVEL%
