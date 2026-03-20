# Song Asset Format

Each song lives in its own folder with:

- `song.json` to declare the asset bundle
- one `.mid` file for note timing and pitch lanes
- one `.lyrics` file for lyric timing and note mapping
- one optional `.mp4` file for the background video

`song.json` example:

```json
{
  "title": "City Lights",
  "artist": "The Echo Line",
  "backgroundVideoPath": "city-lights.mp4",
  "midiFilePath": "city-lights.mid",
  "lyricsFilePath": "city-lights.lyrics"
}
```

`.lyrics` example:

```text
# title=City Lights
# artist=The Echo Line
00:00.000|0|We
00:00.500|1|own
00:01.000|2|the
```

Format notes:

- Lines starting with `#` are metadata.
- Lyric rows use `mm:ss.fff|noteIndex|text`.
- `noteIndex` maps the lyric to the matching MIDI note.
- `backgroundVideoPath` should point to an `.mp4` file when you have one ready.
