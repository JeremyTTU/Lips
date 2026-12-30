# Song Asset Format

## Song library locations

Place song folders in the per-user library. From the game's Settings screen, select
**Open Songs Folder** to open it in your file manager, then use **Reload Songs** after
adding or removing songs. **Open Preferences Folder** opens the directory containing
`settings.json`.

| OS | Song library | Preferences |
| --- | --- | --- |
| Windows | `%LOCALAPPDATA%\Lips\Songs` | `%LOCALAPPDATA%\Lips\settings.json` |
| macOS | `~/Library/Application Support/Lips/Songs` | `~/Library/Application Support/Lips/settings.json` |
| Linux | `$XDG_DATA_HOME/Lips/Songs` (default `~/.local/share/Lips/Songs`) | `$XDG_CONFIG_HOME/Lips/settings.json` (default `~/.config/Lips/settings.json`) |

Existing songs under the running installation's `Assets` directory and its
`settings.json` are copied on migration without overwriting existing user files.
The originals remain in place; migration can require additional disk space. Once
migration completes, the old folder is no longer scanned or copied again.

Each song lives in its own folder with:

- one UltraStar Deluxe `.txt` song file
- one optional audio file referenced by `#MP3`
- one optional `.mp4` file for the background video

UltraStar example:

```text
#TITLE:City Lights
#ARTIST:The Echo Line
#MP3:city-lights.mp3
#VIDEO:city-lights.mp4
#BPM:120
#GAP:0
: 0 4 60 We
: 4 4 62 own
: 8 4 64 the
E
```

Format notes:

- The loader reads only UltraStar Deluxe `.txt` files.
- `#TITLE`, `#ARTIST`, `#BPM`, and `#GAP` are supported metadata headers.
- `#VIDEOGAP` is supported and is applied as a background-video offset in gameplay.
- `#MP3` and `#VIDEO` are resolved relative to the song folder.
- `:` `*` `F` and `R` note rows are treated as singable notes.
- Beat timing is converted using the UltraStar timing model from `#BPM` and `#GAP`.
