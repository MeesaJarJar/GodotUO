# tools/visual_test — drive and photograph a real desktop window

Windows-only helpers for the visual checks that a headless probe cannot make:
they find a window, bring it forward, move the OS pointer, click, scroll, and
capture the screen. Each piece is a small PowerShell script so a check can use
one step without the rest.

| Script | What it does |
|---|---|
| `listwin.ps1` | List visible top-level windows (title, handle, rect). |
| `listwinall.ps1` | The same including hidden and tool windows. |
| `focus.ps1` | Bring one window to the front. |
| `winrect.ps1` | Print or set a window's rectangle. |
| `deskshot.ps1` | Capture the desktop (or a window rect) to a PNG; defaults to `%TEMP%\guo-deskshot.png`. |
| `clickat.ps1`, `realclick.ps1`, `warpclick.ps1` | Click at a screen point, by window client coordinates or after warping the pointer. |
| `wheel.ps1` | Send wheel notches at a point. |
| `showwin.ps1` | Show or hide a window. |
| `driver.py` | Runs a sequence of the above for a scripted comparison run. |

Used by the side-by-side and render-diff launchers to put GUO and ClassicUO in
the same place and photograph both. Nothing here ships with the client; it is
dev tooling that needs an interactive desktop session.
