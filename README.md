# Desk Widgets

macOS-style desktop widgets for Windows: Clock, Calendar, Weather, Now Playing (Spotify), System Stats, Notes, Stocks,
Up Next (Google Calendar) and a Sound Visualizer.

![preview](preview.png)

<p align="center"><img src="docs/visualizer.gif" alt="The Sound Visualizer widget bouncing to music" width="480"></p>

## Download
1. Grab **DeskWidgets.zip** from the [latest release](../../releases/latest), unzip it anywhere.
2. Double-click `DeskWidgets.exe`. No install needed (uses .NET Framework 4.8, built into Windows 10/11).
3. Windows may say **"Windows protected your PC"** because the app isn't code-signed: click **More info → Run anyway**.
   Don't trust random exes? Build it yourself from the source in two seconds (see Build below).

To quit or uninstall: right-click the tray icon → Quit, then delete the folder (and `%APPDATA%\DeskWidgets` for settings).

## Use
- **Move** a widget: drag it anywhere. It's magnetic: it pulls into line with other widgets' edges, keeps an even
  16px gap beside its neighbours, and a 24px margin from the screen edges. Yellow guide lines show what it's lining up
  with. On release it eases into place; drop it on top of another widget and it slides to the nearest open slot.
- **Resize**: hover a widget and drag the little arc in its bottom-right corner (60%–200%). The size snaps to the
  screen margin, to neighbours' edges and back to 100%, and stops before it would grow into another widget.
  Right-click → Reset Size to go back.
- **Glass background**: frosted, blurred-wallpaper cards like macOS. On by default; toggle it from the tray menu or
  right-click any widget → Glass Background. It follows wallpaper changes automatically.
- **Sound Visualizer**: colourful bars that bounce to whatever your PC is playing (Spotify, YouTube, games…) and shift
  colour faster on the beat. It only reads output levels; nothing is recorded or saved. With no sound it idles in a gentle wave.
- **Add widgets**: right-click any widget → **Add Widget** and pick one. It pops in at the nearest open spot right
  beside the widget you clicked. (Removed one by accident? It's in that list.)
- **Widget options**: right-click a widget (clock style, 24-hour time, weather city, Celsius, light/dark, remove).
- **Weather**: click the weather widget and type your city (e.g. `Chicago` or `Paris, France`). Data comes from Open-Meteo (free, no account).
- **Google Calendar**: click the Up Next widget (or tray → Connect Google Calendar…) and paste your calendar's
  *Secret address in iCal format* (Google Calendar → Settings → your calendar → Integrate calendar). One link per line
  for several calendars; Outlook/iCloud .ics links work too. Refreshes every 10 minutes; event days get a dot on the month calendar.
- **Now Playing**: shows whatever Spotify is playing (or any app that uses Windows media controls, like YouTube in a browser),
  with album art and previous / play-pause / next buttons. No Spotify login needed.
- **Stocks**: right-click → Edit Symbols… (up to 4, e.g. `AAPL, TSLA, ^GSPC, BTC-USD`). Quotes from Yahoo Finance, refreshed every 2 minutes.
- **Tray icon** (four colored squares, near the clock): show/hide widgets, dark mode, glass background, reset layout,
  start with Windows, quit.
- Widgets sit on the desktop behind your windows and stay visible after Win+D (show desktop).

## Privacy
Settings, notes and calendar links are saved only on your PC, in `%APPDATA%\DeskWidgets\settings.json`. No account,
no tracking. The app only talks to Open-Meteo (weather), Yahoo Finance (stocks) and the calendar links you add.
Your Google Calendar *secret address* works like a password: never paste it in public. You can reset it in Google
Calendar settings if it leaks. Stock quotes use Yahoo's unofficial feed, which could change without notice.

## Build
```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```
Re-render the preview image: `DeskWidgets.exe --snapshot preview.png [dark]`
Check audio capture: `DeskWidgets.exe --audiotest out.txt` (writes spectrum self-test + 3 s of live levels)

Note: the glass effect is a blurred copy of your wallpaper, so desktop icons and animated wallpapers
(Wallpaper Engine etc.) aren't reflected in it.
