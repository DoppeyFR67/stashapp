# Engineering notes

How Stash works inside, what was measured and why. For what the app does, see the [README](../README.md).

Source: `Stash/` in this repository. The installer puts the app in `%LOCALAPPDATA%\Programs\StashClipboard`.

## Build and checks

Run `dotnet build Stash/Stash.csproj -c Release` to build without installing.
Run `dotnet run --project tests/PerformanceChecks -c Release` for search/allocation, history persistence, thumbnail-cache limits, GIF cleanup, and WPF history-window checks. These use synthetic data in a temporary directory and do not start the clipboard watcher, register hotkeys, read the user's history, or capture the screen. The UI check briefly shows a non-activating window offscreen to verify that hiding it releases its bound rows.

Screenshot checks also cover 20 repeated 4K capture/close cycles, crop pixels/DPI, partial pixelation blocks, notification cleanup, background PNG persistence/deduplication, and STA clipboard payload creation/failure cleanup using an isolated clipboard sink. A plain WPF Application loads production resources so pumping the test dispatcher cannot run Stash's startup handler.

History writes use a stable snapshot on a background task; shutdown waits for that write before saving the latest state. Search examines existing text directly rather than concatenating entries and app names. Memory reclamation is managed by the runtime instead of forcing full collections and working-set eviction after captures.

## Memory and background work

- Decoded thumbnails share an 8 MiB / 32-entry least-recently-used cache. Each preview is at most 640 × 300 pixels; clipboard originals keep their full resolution. History items do not own decoded bitmaps.
- The history window is created on first use and detaches its rows when hidden. Clipboard changes do not build hidden item templates or extract their app icons.
- GIF recordings own their frame pool and release it after stop, cancellation, or failure. The queue targets a 32 MiB total frame-buffer budget with a minimum of one queued frame and a maximum of eight. Large frames can exceed that budget because the producer and encoder also need frames; screen capture and encoder scratch buffers are additional memory. Slow encoding applies backpressure instead of accumulating a 400 MiB queue.
- Text hashing uses a 4 KiB UTF-8 buffer, preserving existing hashes even across Unicode/surrogate boundaries. Copying the current text again skips hashing. Retention scans no longer allocate a list of every unpinned entry.
- An unchanged history is not rewritten on shutdown. Changed history still uses the existing atomic JSON snapshot format and 500-unpinned-item limit; text/rich text remain in memory, and a changed snapshot still serializes the retained history.

Synthetic Release checks on 2026-10-18: 100 previews retained 7.33 MiB of decoded pixel data (73.24 MiB if all stayed resident); hashing a 10M-character ASCII entry allocated 448 bytes instead of a 10,000,024-byte UTF-8 array. These are component measurements, not an installed-process RAM comparison. Completed recording pools were verified collectible, and synthetic GIFs decoded successfully.

## Screenshot burst fix (2026-10-18)

- Screenshot PNG compression, hashing, file writing, and OLE clipboard flushing run on a separate STA worker. The PNG is encoded once and reused for clipboard/history; a per-process marker prevents the watcher from decoding and encoding that same screenshot again.
- Only one screenshot copy runs at a time. Capture requests arriving during it collapse into one next capture. External clipboard image encoding also permits only one active image and rereads the latest clipboard after changes, without retaining an image queue. Shutdown finishes pending image writes before saving history.
- A crop owns only its selected pixels. Closed overlays release bitmap brushes and annotations; notifications own a maximum 128 × 88 preview, stop their timer on close, and release their images/animation clocks.
- Screen capture copies directly from the native DIB into the WPF bitmap. The magnifier reads one pixel and pixelation reads small strips, removing the extra full-screen managed buffers (45.7 MiB for 2560 × 1440 plus 3840 × 2160).

`tests/CaptureMemoryProbe` accepts the absolute path to a built `StashClipboard.dll`. It constructs the production overlays using synthetic pixels at those two monitor sizes; it never captures the desktop or starts Stash. Separate old/new processes measured:

| Probe state | Original private memory | Fixed private memory |
| --- | ---: | ---: |
| Two open overlay objects | 130.2 MiB | 115.8 MiB |
| Closed objects still referenced by the probe | 129.7 MiB | 69.4 MiB |

The retained managed pixels decreased by 45.7 MiB. Private/resident process memory also includes native WPF resources and unused heap pages, so the pixel reduction is not automatically an equal working-set reduction. Test-only forced collections make retained-object comparisons possible; the app does not force collections.

Six noisy 1080p PNGs encoded in 1.29 seconds while the dispatcher processed 73 timer ticks (largest interval 31.5 ms). The old forced full collections, temporary image copies, notification lifetimes, unbounded previews and large GIF buffer budget are concrete pressure sources addressed by these changes.

Automated tests do not exercise the real system clipboard or a user-driven screenshot burst; that desktop interaction remains a smoke-test limitation.

After installing this version, the idle app sampled 62.2 MiB private memory, 109.4 MiB working set, and 0 ms CPU over five seconds. This is an idle snapshot, not a controlled before/after burst saving.

## Video recording (2026-10-31)

The capture toolbar has **Record video** (key `M`) next to Record GIF (`G`). It writes an MP4 at 30 fps to `Pictures\Stash` and copies the file to the clipboard on Stop (or Win+Shift+S). It has no length limit. `Video/VideoRecorder.cs` uses the Media Foundation sink writer. One MTA thread grabs frames with the existing `ScreenGrabber` straight into MF buffers and writes audio up to the video clock, so silent periods stay in sync.

The encoding is tuned for the RTX 5080 (2026-10-31). It uses NVENC AV1 in constant-quality mode (quality 50) with a 10 s GOP, and frames go to the encoder as ARGB, so no CPU colour conversion is needed. The output is tagged BT.709 limited range. If AV1 is rejected, recording falls back to hardware H.264 High (quality 65) and then software H.264, and `stash.log` records the codec used. Regions below NVENC's AV1 minimum size, such as 64 × 40, use H.264. Comparisons used a lossless synthetic 1080p clip with scrolling code, a fractal zoom and a moving pattern, scored with VMAF/PSNR at BT.709 and frame-index alignment:

| Settings | Size (8 s) | VMAF |
| --- | ---: | ---: |
| First version: H.264 Constrained Baseline, ~9 Mbit/s CBR, 1 s GOP | 7.7 MB | 98.5 |
| H.264 High, quality 65, 10 s GOP | 3.1 MB | 97.4 |
| HEVC Main, quality 65, 10 s GOP | 3.0 MB | 97.4 |
| **AV1, quality 50, 10 s GOP (current)** | **2.5 MB** | **97.3** |

Text remained visually sharp while scrolling. The long GOP saved about 20%. NVENC ignored B-frame and preset settings. A real 3 s full-screen recording of a mostly static desktop was 0.55 MB, and NVENC showed active sessions. AV1 needs Windows' AV1 Video Extension, and current browsers or Discord to play.

Audio (`Video/AudioMixer.cs`, NAudio.Wasapi): system output is always captured with WASAPI loopback. The microphone toggle on the recording pill is off by default and remembered in `record-microphone`. The mic device is opened only while the toggle is on. Sources are converted to 48 kHz stereo, mixed and clamped to 16-bit PCM. On outputs without hardware volume (S/PDIF and HDMI digital outputs, many USB DACs) Windows applies the master volume in software before the loopback tap. At a low Windows volume with the amplifier turned up, the recording would otherwise come out far too quiet: at 14 % on a Realtek Digital Output, a −20 dBFS tone was captured at −55.5 dBFS. `MasterVolumeCompensation` reads the endpoint volume on every mix read and undoes it, ramping across the block when the slider moves. The gain is capped at +60 dB, and outputs with hardware volume are left alone. With compensation the same tone records at about −24 dBFS. Roughly 4–6 dB of that loss comes from the Realtek driver beyond the reported volume and is not corrected. The recorder needs about 0.8 s to start, and the pill's dot stays dim until frames are being written.

A scratch probe verified a 640 × 360 recording (h264 + aac 48 kHz stereo, correct orientation and colors), and that cancel deletes its file. Real audio content and the mic path were not exercised by automated checks.

## Pointer stick (2026-11-14)

The recording pill has a pointing-hand toggle (GIF and MP4). While it is on, a cut-out of a telescoping teacher's pointer with a plastic hand (`Assets/pointer-stick.png`, cut out of a photo) replaces the cursor inside the recorded area. The finger pad sits on the cursor. The stick comes up from below the area and telescopes to reach. Press the left button to slam the finger down: a 45 ms drop, impact lines and ring, a stick rattle, and a tap sound: one of five real taps cut from a real recording (`Assets/tap1-5.wav`, picked at random). The finger stays down while the button is held and lifts on release. Dragging while it is down draws a red line with a white edge under the finger. A tap that moves less than 3 DIPs draws nothing. Each part of the line stays fully visible for 1 s, then fades out over 2 s, so the oldest part disappears first. Right-click puts the stick away. The hand also slides away when the cursor leaves the area.

`Capture/PointerStick.cs` has three parts. `PointerStickMotion` is pure timing, covered by `tests/PerformanceChecks/PointerStickChecks.cs`. `PointerStickVisual` draws sprite slices and stretches the two tubes. `PointerStickWindow` is a topmost layered window over the region. Unlike the frame and pill, that window is not excluded from capture, so the stick is recorded. It has a 1/255-alpha background so it receives the clicks; clicks inside the area don't reach the app underneath. Its cursor is hidden. It redraws at most about 80 times a second. `TapSound` plays on the default output through WASAPI, so the video's system-audio loopback records each tap; a muted output records none.

An off-screen 2560 × 1440 probe redrawing at 229/s used about 16 % of one core. The real app was not run with a live mouse in automated checks.

## Hotkeys over admin windows (2026-11-15)

Windows does not pass keys typed into an elevated (admin) window to the low-level keyboard hook of a normal app, so the hook-based Win+V and Win+Shift+S went to Windows whenever such a window had focus. Registered hotkeys still fire over elevated windows. Injecting Stash's proxy key into an admin window that had focus proved this.

`GlobalHotkeys` registers Win+V and Win+Shift+S directly when Windows allows it. The hook skips any combo registered that way. For the rest it keeps proxying, which works everywhere except over admin windows. Startup logs which path each combo uses (`Hotkeys: ...`). Direct registration is retried every minute until both succeed. Explorer owns Win+V unless `HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\DisabledHotkeys` contains `V`. After setting it and restarting Explorer, Stash logs `Win+V is now registered directly`, and Win+V opens the history over admin windows too. Win+Shift+S stays on the hook: freeing it needs `S` in DisabledHotkeys, which would also disable Win+S search.

Stash creates `Start Menu\Programs\Stash.lnk` on every start when it is missing or points at a different exe, so it appears in Start search. Launching the exe while Stash is already running posts `WM_SHOW_HISTORY` to the `Stash.Hotkeys` message window, which opens the history. Otherwise the launch hands off to the task as before.

## Startup and launching

Use the `StashClipboard` Windows scheduled task. It runs as the interactive user, 15 seconds after sign-in, without elevation, with no runtime limit and three one-minute failure retries. The tray's Start with Windows toggle controls this task.

Launching the executable normally hands off to this task and exits. Only the task passes `--scheduled`; do not pass that argument yourself. Programs started from a packaged (MSIX) app, such as some editors and their terminals, can have their registry and AppData writes redirected into private package storage, which makes startup registrations invisible at Windows login. So do not bring back the old HKCU Run/StartupApproved mechanism, and do not launch a long-running instance directly from such an editor. Detecting the packaged context with GetCurrentPackageFullName did not reliably hand off, which is why every normal launch goes through the task.

The task is the only startup mechanism. StartupRegistration.cs creates a missing task, preserves explicit opt-out in startup-enabled, and respects disabling the task in Task Scheduler. It updates the executable path when necessary.

After publishing an update, stop the task, wait for StashClipboard to exit, replace the installed StashClipboard files, and start the task. Check `stash.log` from a normal Windows session rather than from a packaged editor, which may see a private copy of AppData.

## Data

Stash uses `%LOCALAPPDATA%\Stash` for clipboard history, images, preferences, and stash.log. The log records user, session, executable, and data directory on successful startup.
