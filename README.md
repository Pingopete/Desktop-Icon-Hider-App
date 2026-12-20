# Desktop Icon Hider

A Windows 10 tray utility that fades native desktop icons individually on the primary display. Icons reveal near the pointer over exposed desktop, including beside a foreground app.

## Run

For an installed copy, exit any existing tray instance and open the [Windows installer](installer/DesktopIconHider-0.3.0-x64.msi). It installs for the current user, adds **Desktop Icon Hider** to Start, and registers it in Windows **Settings → Apps → Startup**. Windows manages the startup switch. The app requires the .NET 8 Desktop Runtime for x64.

For the portable build, extract all four files into one folder and run DesktopIconHider.exe.

Double-click the tray icon or choose **Settings**:

- **Fade radius** sets where icons start to appear. The scale is based on the shorter dimension of the primary display. For a new profile the default is approximately 2.697× that basis, or 485 px at 3840×2160. The upper end can reach every icon by distance.
- **Fully visible distance** sets how close an icon needs to be to become fully visible. At zero the prior automatic near-pointer reach is used. Raising it moves that boundary outward inside the same outer radius.
- **Fade-out tail** defaults to 0.5 seconds for a new profile. Choose **Off** for position-only fading or set a tail of up to 2 seconds.
- **Idle fade** dims nearby icons after the pointer rests for 2 seconds. Set the fade duration from 0.1 to 10 seconds, or choose **Off** at zero. The default is 3 seconds. Moving the pointer restores normal proximity fading immediately.
- **Cache icon and taskbar artwork (experimental)** loads icon graphics and taskbar snapshots in the background. Both taskbar modes fade the cached pixels while Windows receives clicks. Explorer takes over during ordinary taskbar interaction, icon selection, dragging, or renaming. Cache misses use the normal fade. The experiment starts off, and cached icon labels can look slightly different from Explorer's.

Settings are saved per Windows user. Existing saved radius and tail values take precedence. When loading the original two-distance settings, the app converts the previous outer distance to a radius multiplier.

Choose **Show all icons** or **Resume fading** from the tray. The same toggle is available with **Ctrl+Alt+Shift+I** when the shortcut appears in the tray menu. The tray action is available if another app has registered the shortcut.

Dragging on the desktop temporarily shows the native icons so Explorer can draw a continuous selection marquee. After release, selected icons stay visible while the desktop has focus. Renaming temporarily reveals the desktop icons so the native edit field stays usable.

The app caches icon positions and reuses unchanged fade regions. It listens for Explorer layout changes and refreshes after dragging, renaming or changing display scale. With Wallpaper Engine it also checks the layout every 15 seconds, more often if notifications are unavailable. Icon artwork, selection and text remain live in Explorer.

With Wallpaper Engine running, the app uses filtered live magnification. It updates cursor geometry separately from wallpaper repaints and prepares its live covers while idle. Icons use exact 8-bit opacity whenever the active shades fit across the available covers. Crowded gradients combine up to four layers per icon. During warm-up, nearby shades share a cover. Explorer continues to receive shortcut input. A solid-color Windows background is also supported.

## Taskbar

The taskbar build (`-p:EnableNativeTaskbarFade=true`) supports the native bottom taskbar on the primary monitor with no secondary taskbars. Double-click the tray icon to open Settings.

The **Taskbar** menu remembers your choice across launches. Older profiles keep their mode and use the icon distances automatically.

- **Off** leaves the bar to Windows. This is the default for new profiles.
- **Follow cursor** uses the icon fade around the pointer. Moving up narrows and dims the visible section. A moving pointer leaves a local trail when the tail is enabled.
- **Whole bar** applies the same brightness across the full width, based on the distance above the bar.

Both fade modes share **Fade radius**, **Fully visible distance**, **Fade-out tail** and **Idle fade** with the icons. Hovering an app hides the taskbar immediately and clears the tail. Touch the bottom edge of the primary display to open the taskbar over a maximized window. The app reuses the fade curve and regions while Windows draws the buttons, clock and notifications. For a single session run `DesktopIconHider.exe --fade-taskbar` with the previous instance closed.

Near-pointer icon fading continues when the pointer is over the primary taskbar.

The local gradient prepares its layers in the background when it first activates. During preparation you can move directly onto the bar to access it. The prepared layers stay hidden and idle in fullscreen so the fade can resume quickly afterward.

With Windows auto-hide on, the app leaves it on to keep the original desktop grid and maximized work area. It controls the position and opacity of the native bar while active. A fullscreen or borderless app covering the primary desktop temporarily returns the bar to Windows. Showing the desktop with Win+D lets the fade resume once Explorer's taskbar settles. Disabling the option or exiting restores the native bar.

## Local checks

Build with the .NET 8 SDK on Windows. To include the taskbar controls, use `dotnet build DesktopIconHider.csproj -c Release -p:EnableNativeTaskbarFade=true`.

From PowerShell, run `installer/Build-Installer.ps1 -AppSource <build folder> -OutputPath <msi path>` to package the four framework-dependent build files with WiX. The verification script checks the Start menu and startup entries and extracts the payload to a temporary project directory.

Build the project under tests/DesktopIconHider.Integration. Pass --checks, --fixture, --gradients, --crowded, --idle, --edge, --flicker, --tail-drag, --wide-owned, --latency, --latency-tail, --perf, or --live, followed by a report path. The checks cover settings, timing, visual fade behavior, startup, input state, and the maximum-radius geometry. Desktop fixtures use temporary owned windows on the primary display and record numeric results only.

The application also accepts --wallpaper-diagnostic followed by a report path for a read-only diagnostic.

The `--artwork-catalog` check reads the live Shell icons and tests bitmap reuse. The `--artwork-pixels` fixture checks the cached fade, native selection, and switching the experiment off. Both take a report path.

The `--taskbar-lease` integration check exercises settings, ordinary startup, fullscreen transitions and crash recovery using an isolated fixture. Build the integration project with `-p:DefineConstants=NATIVE_TASKBAR_FADE` to include the tray startup check. The `--taskbar-gradient` check measures strip geometry and, on an interactive desktop, the rendered colors. The `--taskbar-readiness` check reads the current state. Only run `--native-taskbar-trial` on a free primary desktop with Windows auto-hide enabled and no other taskbar controller. It briefly changes the real taskbar position and opacity and checks restoration, both work areas and icon positions.

