# Build handoff

When completing a build for the user, keep a separately named release ZIP under `bin/Release` and extract the full verified ZIP into `bin/Release/TestBuild` before reporting completion. Verify that the extracted files match the ZIP and link to `bin/Release/TestBuild/DesktopIconHider.exe` so the user can launch it directly.

If the tray app is running and locking the files, use its normal exit before replacing them. Leave the EXE ready for the user to launch unless they ask you to start it.
