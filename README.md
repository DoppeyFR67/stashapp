<img src="docs/images/banner.webp" width="100%" alt="stash. Copy it. Snap it. Record it. Find it all again. A plastic pointing hand taps through a list of copied things.">

**Stash is a little Windows app that remembers everything you copy.** It takes screenshots and records your screen too.

You only need two shortcuts:

| Press | You get |
| :-- | :-- |
| <kbd>Win</kbd> + <kbd>V</kbd> | Everything you copied |
| <kbd>Win</kbd> + <kbd>Shift</kbd> + <kbd>S</kbd> | A screenshot, GIF or video |

<br>

<img src="docs/images/copy.webp" width="100%" alt="Copy now. Find it later. Searching the clipboard for the word cat.">

Text, pictures, files, links, colours. Type to search, press <kbd>Enter</kbd> to paste, and pin the things you use all the time.

<br>

<img src="docs/images/snap.webp" width="100%" alt="Snap it. Scribble on it. A screenshot of a chat with an arrow drawn on it and a password blurred out.">

Drag a box or click a window. Draw, highlight, add arrows and text, or hide the bits nobody should see. Then hit **Copy**.

<br>

<img src="docs/images/record.webp" width="100%" alt="Record it. Point at stuff. The plastic hand draws a red circle around the sun during a recording.">

Make a GIF, or a video with sound. Turn on the pointing hand to tap and draw on your screen while you record. Yes, it makes a little tap sound.

<br>

## It stays on your PC

- **No account and no internet.** Stash never sends anything anywhere.
- **Passwords are skipped** if your password manager marks them as private.
- **It keeps your last 500 things.** Pinned ones stay until you remove them.

## Get it

There's no download yet, so you build the installer yourself. You need Windows 10 or 11.

**1. Get the two free tools it needs**

```powershell
winget install Microsoft.DotNet.SDK.10 JRSoftware.InnoSetup
```

**2. Run this in the project folder**

```powershell
powershell -ExecutionPolicy Bypass -File installer\build.ps1
```

**3. Open `installer\Output\StashSetup.exe`.** That's it. Stash sits next to your clock and starts with Windows.

## On a Mac?

There's a version for you too: **[Stash for macOS](https://github.com/DoppeyFR67/stash-mac)**.

<br>

<sub>Want to know how it works inside? Read the <a href="docs/NOTES.md">engineering notes</a>.</sub>

<sub>Free to use and change under the <a href="LICENSE">MIT license</a>.</sub>
