# Last Alive

Valorant auto-clipper for Windows. Records every match and cuts a clip for each kill and each clutch.

## Use

1. Copy `publish/LastAlive.exe` to the PC and run it. First launch downloads ffmpeg (about 100 MB, once).
2. Leave it open and play. It records when a match loads and stops when it ends.
3. About a minute after the match, clips appear in `Videos\Last Alive`.

`F9` during a match marks the last 30 seconds to be saved as well.

## How it works

- **Capture**: ffmpeg Desktop Duplication into the GPU encoder (NVENC, AMF or Quick Sync), constant QP, at 60, 120, 240, 360 or 480 fps. Game audio is taken from the default output device.
- **Kills and clutches**: read from Riot's match record after the match, through the Riot Client already running on the PC. Last Alive never touches the game process.
- **Clutch**: you are the last one alive on your team against one or more enemies and your team wins the round. The clip runs from the moment you became last alive to the end of the round.
- **Stretched res**: detected by comparing the display mode in use with the monitor's own shape. The recording keeps the frames as the game rendered them; the "Stretched res" setting decides how clips are saved, and "Re-cut last match" applies a new choice to the match just played.

## Look

The window is a web page: `ui/index.html`. Open that file in any browser to see it with sample data (`?rec` shows the recording state, `?empty` the first run, `?settings` the settings page, `?pixel` the Pixel style). Edit it, refresh, then `./build.sh` puts it in the exe.

## Updates

Every push to `main` builds a release (`.github/workflows/release.yml`). A running copy of Last Alive checks GitHub every 20 minutes and replaces itself when it isn't recording or cutting clips. This only works while the repository is public.

## Build

`./build.sh` (needs the .NET 10 SDK in `~/.dotnet`). Runs the tests, then writes `publish/LastAlive.exe`.

`tests/LastAlive.Tests` covers clip planning and the ffmpeg clip commands. The capture path only runs on Windows.

The app icon is drawn by `tools/make_icon.py`.

The interface fonts are DM Sans (Clean) and Jersey 10 (Pixel), both under the SIL Open Font License 1.1 (`ui/font/OFL.txt`, `ui/font/jersey-10-OFL.txt`).

Last Alive isn't endorsed by Riot Games and doesn't reflect the views or opinions of Riot Games or anyone officially involved in producing or managing Riot Games properties. Riot Games and all associated properties are trademarks or registered trademarks of Riot Games, Inc.
