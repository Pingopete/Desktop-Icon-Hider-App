# Desktop Icon Hider

A Windows 10 tray utility that fades native desktop icons individually on the primary display. Icons reveal near the pointer over exposed desktop, including beside a foreground app.

## Run

**[Download the latest version](https://github.com/Pingopete/Desktop-Icon-Hider-App/releases/latest)** and run `DesktopIconHider-Setup-<version>.exe`. It needs 64-bit Windows 10 and nothing else: the .NET files it uses are included. It installs for the current user without administrator rights, adds **Desktop Icon Hider** to Start, starts it, and registers it in Windows **Settings → Apps → Startup**. The file is not signed, so Windows may show "Windows protected your PC": choose **More info**, then **Run anyway**. To remove the app, use Windows **Settings → Apps**.

To update, run the newer setup. It closes the running copy and replaces it in the same location. Your settings are stored in your Windows profile and carry forward. The tray menu shows the running version.

For the portable build, extract all four files from `DesktopIconHider-<version>.zip` on the same page into one folder and run `DesktopIconHider.exe`. It requires the .NET 8 Desktop Runtime for x64, or a newer one.

Double-click the tray icon or choose **Settings**. The window has no title bar: drag it by any empty area, and close it with the X or Esc.

- **Fade radius** sets where icons start to appear. The scale is based on the shorter dimension of the primary display. For a new profile the default is approximately 2.697× that basis, or 485 px at 3840×2160. The upper end can reach every icon by distance.
- **Fully visible distance** sets how close an icon needs to be to become fully visible. At zero the prior automatic near-pointer reach is used. Raising it moves that boundary outward inside the same outer radius.
- **Fade-out tail** defaults to 0.5 seconds for a new profile. Choose **Off** for position-only fading or set a tail of up to 2 seconds.
- **Fade smoothing** limits how quickly opacity changes in either direction. Choose **Off** for immediate response or set up to 1 second for a full fade.
- **Idle fade** dims nearby icons after the pointer rests for 2 seconds. Set the fade duration from 0.1 to 10 seconds, or choose **Off** at zero. The default is 3 seconds. Moving the pointer restores normal proximity fading immediately. Selected icons and a taskbar that you clicked or used with the keyboard fade the same way.
- **Cache icon and taskbar artwork** loads icon graphics and, when taskbar fading is enabled, a taskbar snapshot at startup. Both taskbar modes blend the artwork over the live desktop without copying the wallpaper. Cached icons show the same hover and selection highlight as Explorer, in the colors of the current Windows theme, and the full title of the selected icon. The taskbar artwork follows what Explorer paints while it is lit, including highlights, flashing buttons and the clock. Explorer still receives every click. It draws an icon itself only while that icon is renamed, touched by a selection marquee or under a drag. Until a complete taskbar snapshot is available, the bar uses Windows' whole-bar opacity. It starts off for a new profile.

The tray menu and the settings window follow the light or dark app mode of Windows. Choose **Theme** in either of them to always use **Light** or **Dark**. Windows contrast themes keep their own colors.

**Start with Windows** is the same switch as **Settings → Apps → Startup** and the Startup tab of Task Manager: changing one changes the other, and updates keep it. A portable copy adds itself to that list the first time you turn it on.

Settings are saved per Windows user. Existing saved radius and tail values take precedence. When loading the original two-distance settings, the app converts the previous outer distance to a radius multiplier.

Choose **Show all icons** or **Resume fading** from the tray. The same toggle is available with **Ctrl+Alt+Shift+I** when the shortcut appears in the tray menu. The tray action is available if another app has registered the shortcut.

While you drag, only the icons inside the selection marquee or under the dragged files show their native picture. The others keep fading. After release, selected icons stay visible while the desktop has focus, until **Idle fade** dims them. Moving the pointer or changing the selection shows them again. Renaming uncovers only the icon being renamed.

The app caches icon positions and reuses unchanged fade regions. It listens for Explorer layout changes and refreshes after dragging, renaming, closing a desktop menu or changing display scale. With Wallpaper Engine it also checks the layout every 15 seconds, more often if notifications are unavailable. Moving an icon does not discard the pictures of the others. While another window covers the desktop the icons stay masked, so Win+D does not flash all of them.

The app automatically detects when Wallpaper Engine is providing the primary display's backdrop. It masks icons there with live views of the wallpaper window, which Windows composes itself, so they take no graphics memory. If Windows refuses a view, the app copies the wallpaper with filtered live magnification instead. While an app covers the desktop for more than a second, only the masks stay, and the icon pictures are released until the desktop is back. For a Windows picture, it reads the image and its placement from Windows and caches the rendered background on the primary display. Windows solid colors also work. Explorer continues to receive shortcut input in each mode.

## Taskbar

The taskbar build (`-p:EnableNativeTaskbarFade=true`) supports the native bottom taskbar on the primary monitor with no secondary taskbars. Double-click the tray icon to open Settings.

The **Taskbar** menu remembers your choice across launches. Older profiles keep their mode and use the icon distances automatically.

- **Off** leaves the bar to Windows. This is the default for new profiles.
- **Follow cursor** uses the icon fade around the pointer. Moving up narrows and dims the visible section. A moving pointer leaves a local trail when the tail is enabled.
- **Whole bar** applies the same brightness across the full width, based on the distance above the bar.

Both fade modes share **Fade radius**, **Fully visible distance**, **Fade smoothing**, **Fade-out tail** and **Idle fade** with the icons. Hovering an app hides the taskbar immediately and clears the tail. After you click the bar, or use it with the keyboard, all of it stays visible until you click elsewhere or stop using it for the length of the idle fade. Open menus and Start keep it visible too. Keyboard focus that Explorer merely leaves on the bar, for example after Start closes, does not light it. Touch the bottom edge of the primary display to open the taskbar over a maximized window. The app reuses the fade curve and regions while Windows draws the buttons, clock and notifications. For a single session run `DesktopIconHider.exe --fade-taskbar` with the previous instance closed.

Near-pointer icon fading continues when the pointer is over the primary taskbar.

The local gradient prepares its layers in the background when it first activates. During preparation you can move directly onto the bar to access it. The layers are released after a second in fullscreen and prepared again afterward. If the layers cannot be shown, the whole bar fades evenly while the app tries again.

With Windows auto-hide on, the app leaves it on to keep the original desktop grid and maximized work area. It controls the position and opacity of the native bar while active. A fullscreen or borderless app covering the primary desktop keeps the bar hidden, so it is ready as soon as you press Win+D or open Start. Disabling the option or exiting restores the native bar.

The app compares the bar with what it should look like on every frame. It puts back opacity, position and stacking order when Explorer changes them, and it only makes the native bar transparent while its cached picture is confirmed to be visible. If the picture cannot be confirmed for a moment, the last one stays for a tenth of a second and then blends into the native bar. If Explorer restarts, the displays change or a repair does not hold, Windows gets the untouched bar back and the app tries again by itself. The tray menu and Settings show the reason while it waits.

If you force-close every DesktopIconHider process while the taskbar is faded, the taskbar can stay invisible. Start the app again or restart Windows Explorer to bring it back.

Each change is recorded in `%LOCALAPPDATA%\DesktopIconHider\taskbar.log`, which is limited to two files of 256 KB. A line with `native` says why Windows shows the whole bar: a menu or click (`hold`), a bar in use, or the class of the window in the way of the picture. Lines with `icons:` say when the covers of the desktop icons were kept, replaced or dropped, and why. The file holds window classes and program names but no window titles or icon names. **Copy taskbar diagnostics** in the tray menu copies the latest entries and the current state.

## Local checks

Build with the .NET 8 SDK on Windows. To include the taskbar controls, use `dotnet build DesktopIconHider.csproj -c Release -p:EnableNativeTaskbarFade=true`.

Run `powershell -NoProfile -ExecutionPolicy Bypass -File installer\Deploy.ps1` to build, package, install and start the app in one step. It raises `Version` when the installed copy already has it, closes the running copy with `--exit`, checks the installed files and goes back to the previous version if the new one does not start. It also writes the ZIP and MSI to `bin/Release` and refreshes `bin/Release/TestBuild`. Add `-BuildOnly` to stop before the installed copy is touched.

Run `powershell -NoProfile -ExecutionPolicy Bypass -File installer\Build-Setup.ps1` to build the setup EXE for a release in `bin/Release`. It packs the app with the .NET 10 Desktop Runtime of the build PC, so that PC needs the .NET 10 SDK too. `installer/Setup.cs` is the setup program; `/quiet` installs without a window.

To package by hand, raise `Version` in `DesktopIconHider.csproj` for each release. From PowerShell, run `installer/Build-Installer.ps1 -AppSource <build folder> -OutputPath <msi path>` to package the four framework-dependent build files with WiX. The installer uses the build's version. The verification script checks the Start menu, startup registration and extracted payload. Pass `-PreviousInstallerPath` to verify the upgrade against an earlier release.

Build the project under tests/DesktopIconHider.Integration. Pass --checks, --fixture, --gradients, --crowded, --idle, --edge, --flicker, --tail-drag, --wide-owned, --latency, --latency-tail, --perf, or --live, followed by a report path. The checks cover settings, timing, visual fade behavior, startup, input state, and the maximum-radius geometry. Desktop fixtures use temporary owned windows on the primary display and record numeric results only.

The application also accepts --wallpaper-diagnostic followed by a report path for a read-only diagnostic.

The `--artwork-catalog` check reads the live Shell icons and tests bitmap reuse. The `--artwork-pixels` fixture checks the cached fade, native selection, and switching the cache off. Both take a report path.

`--icon-transitions` and `--hover-plates` check focus, selection, moves, hand-over to Explorer and the hover highlight on a temporary list view. `--cover-memory` checks that the masks use no graphics memory and are back at once after an app covered the desktop. `--desktop-return` reorders the windows of a simulated desktop while the covers are placed, fails icon reads and swaps the wallpaper window, and checks that no icon is bared. `--taskbar-states`, `--taskbar-windows` and `--taskbar-coverage` put the taskbar fade through lost opacity, lost stacking order, slides, Explorer hangs and restarts, display changes and random event sequences on simulated taskbars. `--taskbar-hover` checks that painted highlights reach the artwork in time. `--strip-steps` measures the band width and rounding error of the cached taskbar's fade. `--hdr-fade` checks the colors of fading artwork through the blend that Windows uses in HDR. `--bar-probe` reads the real taskbar and changes nothing. `--theme` switches the menu and settings window between light and dark, saves pictures of both and checks **Start with Windows** in a temporary registry key. `assets/Make-Icon.ps1` redraws the app icon.

The `--taskbar-lease` integration check exercises settings, ordinary startup, fullscreen transitions and crash recovery using an isolated fixture. Build the integration project with `-p:DefineConstants=NATIVE_TASKBAR_FADE` to include the tray startup check. The `--taskbar-gradient` check measures strip geometry and, on an interactive desktop, the rendered colors. The `--taskbar-readiness` check reads the current state. Only run `--native-taskbar-trial` on a free primary desktop with Windows auto-hide enabled and no other taskbar controller. It briefly changes the real taskbar position and opacity and checks restoration, both work areas and icon positions.

