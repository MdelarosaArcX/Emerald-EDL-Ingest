# 13. Live Edit guide

Live Edit is the window where an operator views what has been recorded, marks and exports ranges, drops in other media, deletes scenes, sets sound levels, and puts the delayed recording to air with those edits applied.

This guide covers how the window is built, how to use it, and what every button does. It describes commit `dd8e4a7`, based on reading the source. The window was not run for this guide, so the two figures are drawings made from the window's layout file, not screenshots, and their data is made up.

## The ideas to know first

| Term | Meaning |
|---|---|
| Ruler | The timeline's time scale. It is the time of day, counted from the midnight of the day shown, so a file that began at 11:34:52 is drawn at 11:34:52. |
| Segment | One recorded file. A recording is many segments in a row, 30 seconds each by default. |
| Recording | One folder of segments, named for when it started, such as `2026-11-05_09-00-00`. The timeline shows one recording per day: the one on air, otherwise the newest. |
| Proxy and master | Each segment has a small H.264 proxy, which Live Edit plays, and usually a DNxHD master, which Export cuts from. |
| Playhead | The light blue line. It is where you are looking. |
| On-air mark | The red line. It is where the transmitter is, and it appears only while something is on air. |
| Delay | How far air runs behind the recording. |
| No edit zone | From the on-air mark to 10 seconds ahead of it, shaded red. Air has reached this part or is about to, so it cannot be changed. |
| EDL | The list of edits made on the timeline. Edits change this list only. Nothing on the timeline changes a recorded file. |
| Ingest media | Files placed on the timeline: ranges exported here, or files dragged in from Explorer. |

**Edits reach air through Go Live or the playback deck's tidal lock.** Both arm the same `LiveAir` engine and transmit with `LiveAirTransmitter`, so deleted scenes, dropped ingest media and levels play into either. `LiveAir.Owner` says which deck armed it and runs the transmitter; only one can be live at a time. Closing Live Edit does not end a tidal lock armed on the playback deck.

## Structure

### The screen

![Layout of the Live Edit window, with areas labelled A to E](images/live_edit_layout.png)

| Area | Name | What it is for |
|---|---|---|
| A | Header | The day shown, the recording, on-air state, EDL state, delay, Logs and Go Live |
| B | Big screen | Whatever the playhead is on. It belongs to the timeline. |
| C | Media panel | A small preview monitor and two lists: Capture Media and Ingest Media. Previewing here never moves the playhead. |
| D | Transport bar | Playing, air, editing, sound and position controls, with the selection line under them |
| E | Timeline | The ruler and the lanes, top to bottom: graphics, XML, the ingest layers (V1 at the bottom; each clip one block, picture and sound together, its waveform faint across it), CAPTURE MEDIA (the recording: each segment one block, picture and sound together, its waveform faint across it). Clips are half the height they were and the timeline is only as tall as its lanes, so the big screen gets the rest, then the scrollbar. Each lane is named in the column on the left. |

The ingest layers are always there: one, V1, to start with. **+ LAYER** in the top left corner of the timeline adds one, up to eight. Drag the gap between the big screen and the media panel to resize them, and drag the gap under the preview monitor to make it taller.

### The code

Live Edit is the project `src/Emerald.LiveEdit`. It runs in the same process as the capture deck, which opens it. It references `Emerald.Core` and `Emerald.Media` directly, and uses `Emerald.Video` and `Emerald.Deltacast` through Media.

| File | Lines | Holds |
|---|---|---|
| `LiveEditWindow.xaml` | 781 | The window layout |
| `LiveEditWindow.xaml.cs` | 5,434 | Store listing, player, timeline drawing, marks, keys, export, bookmarks, preview monitor |
| `LiveEditWindow.Live.cs` | 1,024 | No edit zone, Go Live, sending the EDL, delay readout, Delete Scene, Logs |
| `LiveEditWindow.Audio.cs` | 792 | Sound lanes, cuts, levels, waveforms |
| `LiveEditWindow.Undo.cs` | 219 | Undo and redo |
| `LiveEditWindow.Held.cs` | 170 | Showing the unfinished segment from the delay buffer |
| `LiveEditWindow.Recording.cs` | 107 | The REC view |
| `LiveEditWindow.Layers.cs` | 259 | Ingest layers: the lanes and their names, adding and removing layers, the rules for what may go above V1 |
| `GoLiveDialog`, `IngestDropDialog`, `ExportDialog`, `BookmarkDialog`, `LiveLogWindow` | 1,332 | One dialog or window each, XAML and code |

The rules that need no window live in `src/Emerald.Core`: `IngestPlacement` (placement modes), `IngestTimeline` (ruler to recording frames), `IngestLayers` (flattening the layers into what air plays), `AudioEdits` (levels), `TimelineZoom` (zoom steps), `FramePick` (typed positions), `Bookmarks`, `EdlLedger` (versions and retries), `EdlLogger` and `LiveAir` (transmission state).

```mermaid
flowchart LR
    Deck["Capture deck"] -->|"segment files"| Store["High-res and low-res folders"]
    Deck -->|"frames"| Ring["Delay buffer"]
    Store --> Win["LiveEditWindow"]
    Win -->|"Export"| Ingest["ingest folder"]
    Ingest --> Win
    Win -->|"EDL versions"| Air["LiveAir"]
    Air -->|"cues and levels"| Tx["LiveAirTransmitter"]
    Ring --> Tx
    Tx --> Out["SDI TX"]
```

### What is saved

| Item | Where | After closing the window |
|---|---|---|
| Placed items (with the layer each is on), the number of ingest layers, deleted scenes, scene cuts, sound levels, sound cuts, graphics | The `liveedit_recording` table of `emerald.db`, one row per capture recording (its folder name), the edits as JSON. Written about 2 s after each change, on changing day and on closing. | Kept. Opening Live Edit again puts each recording's edits back when it shows on the ruler. |
| XML feed set-up (hot folder, file, wait, Read, place, font, colour) | The `liveedit_value` table of `emerald.db`, row `xml_feed`: one for the whole application, not per recording. Also still written to `settings.json`. | Kept. Changed in place whenever the XML FEED tab is changed. |
| Picture templates (Graphics tab) | The `liveedit_value` table of `emerald.db`, row `graphics_templates`, by file name; a copy in `.emerald-graphics.json` in the graphics folder | Kept |
| Marks and undo history; XML items on the XML lane | Memory only | Lost. Both are also cleared whenever the day changes, including at a midnight rollover. |
| Bookmarks | `%APPDATA%\Emerald\bookmarks\yyyy-MM-dd.json` | Kept |
| Exports | The recording's folder on the ingest media path (`ingestMediaFolder`; default `<store>\ingest\`, or `ingest\` inside the high-res folder): the media and a `.json` with the metadata in `high\`, the 960×540 low-res copy in `low\`. Exports from before folders sit at the top level with a `.preview.mp4`. | Kept |
| Go Live choices | `settings.json` | Kept |
| Edit history | The `log_edl` table of `emerald.db`, one row per entry with the whole entry as JSON | Kept for `logRetentionDays` (14), then deleted |
| Waveforms | Memory, and `<data folder>\peaks\`, a small file per segment | Kept while used; deleted after `max(30, logRetentionDays)` days unused |

Moving to another day keeps placed items, deleted scenes and sound edits, each at its original moment in time.

**Which recording an edit is kept with.** The recording it was read back from; for a new edit, the recording it is in, or else the nearest one on the ruler, so an insert dropped just past a recording's end is kept with that recording. Only recordings whose edits have been read back this time are written, so a recording not yet shown can never be overwritten with nothing. Until 14 December all of this was lost when the window closed. If the database cannot be opened, Live Edit works as before and logs `liveedit.storefailed`.

### Where it reads from

Live Edit follows the capture deck's two folders: proxies from the low-res folder, masters from the high-res one, which may be on different drives. It reads them fresh from `settings.json` (`AppSettings.SavedStoreFolders`), so a change saved on the deck, or a recording started into new folders, is picked up at the next refresh and logged as `liveedit.capturefolder`. **Folder** on the Capture Media tab opens the old store folder when there is one, otherwise the low-res folder.

**The newest recording first.** The first time Live Edit opens, its first read of the store reads only the newest recording folder, the one being recorded, and shows it. Then it reads every other folder behind it. The store bar says "reading older recordings..." meanwhile.
- Measured on 28 Nov: on a store of 1,227 clips, the full read took 76 s while recording, with nothing on the timeline.
- What has been read is kept for as long as Emerald runs (`LiveEditWindow._kept`). Opening Live Edit again reads only files that are new or have just closed.

**Waveforms are read once.** Drawing a segment's sound means decoding the whole file, from the drive the recorder is writing to. So the first time a segment is shown its waveform is read, one segment at a time, at low priority, and kept on disk. After that, even on another day or after a restart, it comes from the cache. A day not opened before fills in its waveforms gradually. An overlay's waveform is read from its small `.preview.mp4` when there is one.

## How to use it

### Open it

Press **Live Edit** in the navigation at the top of the capture deck. There is no Start Menu shortcut or command-line switch for it. Pressing it again brings the open window to the front.

Do not use the small **Live Edit** button in the deck's lower panel. It opens the playback deck instead ([known issue](#known-issues)).

Closing the capture deck closes Live Edit too.

### Find and watch material

1. Use the **←** and **→** in the header to choose a day. New segments appear by themselves within a couple of seconds of closing.
2. Click the timeline to move the playhead, then press **Space** to play. If the playhead is in a gap, Space goes to the nearest playable segment and plays that.
3. Zoom with the mouse wheel, **+** and **-**. Press the mouse wheel and drag to pan.
4. To reach an exact frame, type it in the go-to box and press **Enter**. [Accepted forms](#typing-a-position) are listed below.
5. To check a file without losing your place, click it in the list to preview it in the small monitor. Double-click it to take the timeline there.

The segment still being recorded is amber and has no file that can be opened yet. Where the delay buffer holds it, the big screen shows it from there, labelled `RECORDING - from the delay buffer`, with its sound and waveform, also from the delay buffer. It can be marked and edited like any other part. Playing runs from the last closed file into it, and when the recorder closes it while it plays, the file takes over without a break. Further back than the delay holds, the screen says so. To watch the incoming recording itself, press **● REC**.

### Mark a range

1. Put the playhead on the first frame and press **I** or **Mark In**.
2. Put it on the end and press **O** or **Mark Out**. The range is shaded green.

Each mark is a green line down the whole timeline, from the ruler to the sound lanes, like the playhead, with **MARK IN** or **MARK OUT** at the top. The marks are for everything on the timeline (ingest media, graphics, sound), not only the recording. Drag either line, from anywhere along it or by its name, left or right to move it; the playhead follows, so the big screen shows the marked frame.

Pressing a mark again on the same frame removes it. A Mark In after the out point removes the out point, and a Mark Out before the in point removes the in point. Playback that starts before Mark Out stops when it reaches it.

**Marks snap.** A mark put within 8 pixels of the last Mark Out, or of the start or end of an edit already on the timeline (ingest media, a deleted scene, a scene cut), goes exactly onto it, and the playhead with it. So the next edit can start on the frame the last one ended, back to back, without hunting for the frame. Dragging a mark snaps the same way. Hold **Shift** while marking or dragging to put the mark exactly where the playhead or pointer is. The window is in pixels, so zoomed in to frames it is only a few frames wide.

### Export a range

1. Mark the range and press **Export**.
2. Check the range shown, change the name if you wish, and add metadata if useful.
3. Press **Export**. The panel switches to Ingest Media and shows a progress bar with the percentage and roughly how long is left. Press **Cancel** on it to stop; nothing half-made is left behind. When it finishes, the recording's folder opens with the new clip selected.

The export goes into the folder of the recording it was cut from, on the [ingest media path](#ingest-media-folders): the cut in `high\` (what goes to air) and a 960×540 low-res copy in `low\` (what the list shows and the timeline plays). The low-res copy is made on the video card (NVENC or Quick Sync) when there is one that works, otherwise with libx264.

Keep in mind:

- The cut comes from the masters when every segment in the range has one, otherwise from the proxies. A proxy cut starts at the first keyframe at or after Mark In, so it may start late.
- Masters are 5 minutes long, so the newest few minutes are always in a master still being recorded. If the range reaches into it, Export **waits** for that master to close and then cuts from it. The button shows **Waiting for master, m:ss**; press it again to call the export off.
- A proxy still being recorded is left out when the cut is from proxies.
- The marks are taken as the timeline shows them. With an insert before them, or a deleted scene, the export is the recording that plays at those marks. Until 11 December the marks were read as recording frames, so an export after an insert came out late by the insert's length, and after a deleted scene early.
- **With ingest media in the range, the export is what the timeline plays there**, in order: the recording, and the ingest media inserted or laid over it, the top layer where layers overlap (17 December). Each piece of media comes from its high-res file, from where it plays, at its speed (a fit to fill stays sped up or slowed down) and at its level. Media with only its picture, laid over the recording, has the recording's sound under it, and media with only its sound has the recording's picture, as on air. An insert with no sound is silent. Ingest sound goes out on every track.
- Such a range is rendered, not stream-copied, because ingest media can be any codec, size and rate: the recording's stretches are cut exactly first, then everything is scaled into the recording's picture and encoded once in the recording's own format (DNxHD in a .mov from masters, H.264 in an .mp4 from proxies), keeping all its sound tracks. 10 s with five pieces of media took under 3 s here; a long range takes longer than a plain cut. The log line says `with the ingest media in it`.
- A range of the recording alone is still a stream copy, as before.
- A deleted scene inside the range is left out: the recording either side of it is cut separately and joined. Sound levels and cuts on the recording, graphics and XML text are not applied.
- A name already in the folder is refused rather than overwritten.

### Ingest media folders

All ingest media lives on one **ingest media path**: Live Edit's exports, the Ingest Controller's clips, and video dropped in by hand. There is one folder per capture recording, named like the recording (`yyyy-MM-dd_HH-mm-ss`), each with `high\` and `low\`.

- **Choose the path** with **Path** on the INGEST MEDIA tab. Blank uses the default, the store's `ingest` folder. A recording folder (high-res or low-res) itself is refused, because the storage warden deletes old recordings there.
- **A folder is made as soon as a recording starts**, by the capture deck or the EDL, so the recording on air always has one.
- **An empty folder is removed when its recording ends.** If nothing was exported or dropped into it, it is deleted when the recording stops (`capture.ingestfolderremoved`): Stop pressed, the set duration reached, the recorder stopping by itself, Emerald closed while recording, or the EDL window's own recording ending. Until 17 December the deck found the recording by a state set only once the receiver had reported its format, and only on Stop: the log shows it never once removed a folder, and a recorder that stopped by itself or a closed Emerald always left one behind. The folder name is now kept from when the recording started. Live Edit does the same for older empty folders each time it opens (`liveedit.ingesttidy`): only those of recordings that started more than 24 hours ago, because a window opened just as a recording starts cannot yet tell it is live (on 16 December that took the folder of the recording just started). Only folders named like a recording, with no file anywhere inside, are removed; never the favourites or the one recording now.
- **Favourites.** The **☆** at the right of each clip moves it, high-res, low-res and its `.json`, into the **★ Favorites** folder, always at the top of the folder list. A name already there gets a number added. Anything placed on the timeline from that clip follows it, including the edits kept for other recordings. It is refused while the clip is on air or inside the no edit zone, and if Windows will not move the file (in use) nothing moves. There is no star inside the favourites; move a clip out of them in Explorer.
- **INGEST MEDIA opens on the folder list**, newest first, with the recording on air at the top marked **ON AIR**. Double-click a folder (or press Enter) to see its clips; **← Folders** (or Backspace) goes back. Files from before folders existed appear as **Earlier exports** at the bottom. The favourites are above everything.
- **Only low-res copies are listed**, so only low-res is dragged onto the timeline. What is placed, and what goes to air, is the high-res beside it.
- **It refreshes by itself** when a folder is made, an export finishes or a file is dropped in. **Refresh** reads it again on demand.
- **Video dropped into a recording folder in Explorer** is moved into its `high\`, and a low-res copy is made automatically. A bar on the tab shows which file and how far. Video dropped onto the INGEST MEDIA tab is copied into the open folder (or the recording on air) the same way.
- **Ingest Controller clips** go into the folder of the recording on air when the job starts, or a new folder named for that moment if nothing is recording, as long as the Ingest Controller's directory is the ingest media path (its default).

### Place ingest media

1. **Set a mark in** on the timeline (**I**). A drop is refused without one, whatever the mode. To use one of the two range modes, mark a range.
2. Open **INGEST MEDIA**, open a folder, and drag a clip onto an ingest layer or the segments (a drop on the segments goes on V1), or drag a playable file from Explorer. The ruler does not accept a drop.
3. In the dialog, choose a mode. The clip goes on as one item, picture and sound together (a file with only one of them goes on as what it has). **PLACE AT** starts at mark in, wherever the clip was dropped; change it to place the clip elsewhere.
4. Read the summary box, which says exactly what will happen, then press **Place**.

Choose the mode by what should happen to the recording:

| Mode | Starts at | Runs for | Speed | Effect |
|---|---|---|---|---|
| Overlay | PLACE AT | The file's length | Normal | Covers the recording. Nothing moves. |
| Fit to fill | Mark In | The marked range exactly | Changed to fit | Covers the range. Pitch and motion change. |
| Replace | Mark In | The file or the range, whichever is shorter | Normal | Covers the range. If the file is shorter, the original plays on after it. |
| Insert | PLACE AT | The file's length | Normal | Goes in between. Everything later moves later and the delay grows by the file's length. |

The dialog opens just above the timeline at mark in. **Alt+1** to **Alt+4** choose Overlay, Fit to fill, Replace and Insert, **Enter** places and **Esc** cancels.

**Back to back.** Mark in at the end of an ingest item (marks snap to its end) and drop the next clip there, the same file or another: it goes straight after it. Inserted after an insert, both play one after the other and the delay grows by both. This works past the end of the recording too: the clip does not have to start over captured media.

**On top of another item.** Mark in inside an ingest item and drop a clip there: it is laid on top of that item. The item plays up to the mark, then the new clip, then the rest of the item from where it had got to.
- Laid over (Overlay, Fit to fill, Replace), the new clip hides that much of the item and the timeline keeps its length. On an insert, any part that runs past the insert's end covers the recording after it.
- Inserted, the new clip goes in the middle of the item and everything after moves later by its length.
- The item is split into pieces on its layer, each of which can be moved, stretched or removed on its own. One Undo puts it back.
- Refused once the item has started going to air. An audio-only clip, or a clip on an audio-only item, is placed as before rather than on top.

**Layers.** Ingest media sits on layers, V1 at the bottom. A clip on a higher layer plays over whatever is under it on the layers below, picture and sound, for as long as it runs; the item underneath carries on afterwards from where it had got to. The part of a lower item that is covered is shaded.
- **+ LAYER** (top left of the timeline) adds a layer at the top. The **×** beside a layer's name removes it; a layer with something on it cannot be removed, and the layers above move down. V1 cannot be removed. Adding and removing are steps of Undo.
- Drop a clip on the layer it should go on. Drag an item up or down to move it to another layer; it keeps its time unless it would overlap an item already on that layer, when it goes against it, or is refused if there is no room.
- **Any clip can go on any layer.** An insert makes the whole timeline longer, under every layer, so on a layer above V1 it is laid over instead: dropped or dragged there, it becomes an overlay in the same place for the same length (a stretched one a fit to fill), and the timeline after it is that much shorter. Dragged back down to V1 in the same drag, it is an insert again.
- Only an item with a picture can go above V1 (only an older, sound-only item can lack one). Sound alone would take the picture of the item below away too.
- **A higher layer can cover inserted media.** Laid over an insert on V1, the part of the clip over the insert plays in the insert's place: the insert plays up to it, then the clip, then the rest of the insert, all at the one point of the recording; the timeline and the delay stay as long as they were. Any part over the recording is laid over the recording. The clip stays where it was put on the ruler, even when the clip under it moves the timeline along.
- Nothing on a higher layer can cover a deleted scene or a scene cut, or an item that is **on air now**: air plays that item to its end as it was sent. Place the clip after it.
- **The big screen plays the top layer, as air does.** Where V2 covers V1, the preview shows and sounds V2, at V2's level. Until 17 December the big screen told pieces apart only by their file: with the same file on V1 and V2 it played on through one piece instead of moving to the other, and stepped over what was left of the V1 item after it. Each piece is now followed by itself, and pieces of one item that run on from each other in the file still play without a seek.
- Dragged down onto V1 where V1 already has media, a clip goes in **as an insert** at the nearer edge of the item it lands on: between the inserts there, or before or after an item laid over the recording.
- The layers and which layer each item is on are kept with the recording, with its other edits.

**Moving and stretching.** On its layer, drag the middle of an item to move it (up or down to change layer), or an edge to make it longer or shorter:
- A longer or shorter item plays the same media in its new length, slowed down or sped up: it becomes a **fit to fill** (an insert stays an insert, and the delay grows or shrinks with it). The block is drawn dashed when it is not at normal speed.
- An item stops against the edit either side of it, so dragging it up to the next closes the gap exactly. Near another edit's edge, a mark or the playhead, its start or end goes onto it.
- Nothing air has reached or is about to reach can be moved or stretched, not even its end: the new speed would apply to all of it.
- Each drag is one step of Undo.

To remove an item, click it on its lane and press **Del**. To change its sound, click it and press **[** or **]**.

### Graphics: pictures over the programme

Graphics are PNG pictures, with their transparency, and animated GIFs laid over the picture on air. Examples are a logo, a sponsor card or a lower third.

1. Open the **GRAPHICS** tab beside Ingest Media and press **Import**. Only PNG and GIF files can be chosen. They are copied into the `graphics` folder beside `media` in the Emerald folder, which git ignores. You can also drop files from Explorer onto the list.
   - **Select a picture** in the list to set how it goes on before dropping it: **W**, **H** (with **Keep shape**) and **Opacity**. These are saved at once as the picture's **template** and used every time it is dropped. **Reset** goes back to its own size, fully solid.
   - **Hide** leaves a picture out of the list without deleting it; tick **Show hidden** to see it again and **Show** it. **Delete** deletes the file, after asking; a picture still on the timeline cannot be deleted.
   - The templates are kept in `emerald.db` (row `graphics_templates`), by file name, with a copy in the hidden `.emerald-graphics.json` in the graphics folder. Until 14 December only that file was used, and every change after the first was lost: Windows will not write over a hidden file that way.
2. Drag a picture from the list onto the big screen. It goes on the **GRAPHICS** lane at the top of the timeline:
   - It starts at the playhead and lasts 10 seconds.
   - It goes on at its template's size, place, opacity and fades. Without one it keeps its own size, centred where you dropped it; a picture bigger than the screen is made smaller to fit, and one that fits is kept wholly on the screen. Until 11 December a big picture went on at its own size and could be almost entirely off the screen.
   - It goes on the lowest lane free for that stretch. A higher lane is drawn on top on air.
3. On the lane:
   - Drag the middle of a block to move it.
   - Drag either edge to make it shorter or longer.
   - Click it to select it. **Del** removes it.
4. The selected graphic's properties open at the left of the big screen:
   - **X, Y:** its position, in pixels of the 1920x1080 picture.
   - **W, H:** its size. It starts at the picture's own size; **Real size** puts that back, and **Keep shape** changes both together.
   - **Fade in, Fade out:** in seconds. 0 means it cuts in or out.
   - **Opacity:** in percent. 100 is the picture as it is, 50 half see-through. It applies on top of the fades, on air and on the big screen.
   - **Save as this picture's template:** the next time this picture is dropped it goes on at this size, place, opacity and fades.
   - **Timing:** its start, length and end.

   Drag a number left or right to change it (Shift: faster, Ctrl: finer), or click it and type.
5. You can also move the selected graphic by dragging it on the big screen, or size it by dragging a corner. Hold Shift to change its shape.

The big screen shows the graphics under the playhead as air will show them, fades and GIF animation included.

**Text.** Press **Add text** on the Graphics tab. A text graphic goes on the lane at the playhead for 10 seconds, centred on the screen, with "Your text here" selected so you can type over it. It moves, trims, sizes and fades exactly like a picture. Its properties add:
- **Text:** the words. Enter starts a new line.
- **Font, Size, B, I:** any font installed on the machine, its size in programme pixels, bold and italic.
- **Lines:** to the left, centred or to the right, for text of more than one line.
- **Colour:** click the swatch for a picker (drag in the square for shade, along the bar for hue, or click a common colour), or type hex in the box and press Enter: `#RRGGBB`, `#RGB`, or `#AARRGGBB` for see-through text.

Changing the words, font or size keeps the graphic stretched as much as before; **Text size** sets it back to the text's own size. Text is sharp at any size, because air is given it drawn at exactly the size it is shown.

**On air.** A graphic goes to air with the timeline, through Go Live or the playback deck's tidal lock, when the on-air marker reaches it. It goes out on SDI and on the IP stream alike. It stays on the pictures it was laid over: over an ingest item it follows that item's media, and an insert or a deleted scene before it does not shift it off them.

**The no edit zone applies.** Once air has reached a graphic's start, it cannot be moved, resized, faded differently at the start, or removed. Its end can still be dragged later or earlier, and its fade out changed, as long as the end (or where the fade out starts) is ahead of the zone. Until 3 December a new fade out on a graphic already on air was refused by playback though Live Edit took it, and every edit after it was refused too, so air kept the graphic as it was. A file that is missing when air reaches it is left off and logged (`graphics.missing`); air carries on.

The timeline, graphics included, is not saved when Live Edit closes, as before.

### XML feed: live text from a hot folder

Another system (a scoreboard, a newsroom, a script) writes an XML file into a folder. Emerald reads its text and puts it on the screen, and on air, and changes it whenever the file is overwritten.

The set-up below is kept once for the whole application, in `emerald.db` (`liveedit_value`, row `xml_feed`), not per recording. Change it here at any time; Live Edit reads it back every time it opens. Until 14 December it was kept only in `settings.json`, where the capture deck could write an older copy back over it when it closed.

1. Open the **XML FEED** tab beside Graphics.
2. **Hot folder:** press **Browse** and choose the folder, or type its path and press Enter.
3. **File name:** the one file that is read, `onair.xml` by default. `.xml` is added if you leave it off. Any other file dropped in the folder, XML or not, is ignored.
4. **Show after (s):** how long to wait after a new file lands before its text shows, on the big screen and on air. 0 shows it at once. The first file read, and a file read again because you changed the folder, name or Read, show at once.
5. **Read:** which text.
   - Empty: all the text in the file, one line per element that has text.
   - An element name, such as `title`: the text of every element with that name.
   - An XPath starting with `/`, such as `/news/item[1]/title` or `/news/ticker/@speed`: exactly those.
6. **Position (top left):** where the text goes, in pixels of the 1920x1080 picture. The top left corner, 0,0, by default. While the tab is open the text, or "XML text shows here" before any file, is drawn on the big screen. You can drag it there too.
7. **Font, Size, B, I, Lines, Colour:** as for a text graphic.
8. Press **Add to timeline**. An XML item goes on the **XML** lane under the Graphics lane, at the playhead, for 10 seconds.

On the XML lane, XML items move, trim from either end, fade and delete exactly like graphics, with the same no edit zone rules. Only one shows at a time: a new one stops short of the next, and a move or trim onto another is not taken. Their properties show the timing and fades. Place and look are on the tab, and apply to every XML item.

**Now showing** on the tab shows the text in use, and the line under it says when it was read, or that a new file is waiting.

**When a new file reaches air.** Once a new file is read, and the tab's **Show after** wait has passed:
- **While live** (Go Live or the playback deck's tidal lock), it goes on air **5 seconds later**, timed by the clock, not a programme delay later. On the timeline it appears 5 seconds ahead of the on-air marker, inside the 10 second no edit zone, and meets the marker on its second. With Show after at 5 s, a file dropped at 10:00:00 is on air at 10:00:10.
- **With nothing live**, it shows at once, at every playhead.
- The tab's status line counts down: "On air in 5 s, at 10:00:10." The log says the same (`xml.read`).
- A new file under an XML item already on air changes it on air the same way. This is allowed inside the no edit zone, because it is not an edit.

A change of place or look on the tab reaches air the same way, 5 seconds later while live. The big screen shows the current place and look at every playhead, so you can see where you are putting it.

**When the file is bad:**
- One still being written is tried again for a few seconds.
- One that is not valid XML, or is larger than 4 MB, is logged (`xml.bad`) and the text before it stays on.
- A file that is deleted leaves the last text on.
- A file with no text shows nothing.

Files are read with no DTD and no external entities, so a file cannot make Emerald read other files or reach the network.

The folder is watched for the file landing, being overwritten or being renamed into place. A check four times a second backs this up for network folders. Reading happens off the screen's thread, so a slow or lost network folder does not freeze Live Edit.

### Delete a scene

1. Mark the range and press **Delete Scene**.

On air the range becomes black and silence for its exact length. Nothing moves, the delay stays the same, and the recorded files are untouched.

- **To change one:** click it, which puts the marks on it. Move a mark and press **Delete Scene** again.
- **To put one back:** click it and press **Del**. This works only while its start is ahead of the no edit zone. After that, you can give back only the end: move Mark Out earlier and press Delete Scene.

**Over ingest media** (17 December). The marked range can run over ingest media on any layer. Its part in the range is deleted with the rest, and what is left of it either side stays where it was, playing what it played:

- **Inserted media** in the range is taken out: the insert gets that much shorter, and so does the delay it adds. There is no recording under an insert to make black. A range that is all inserted media deletes only that.
- **Media laid over the recording** loses its part in the range, and the recording under it goes black with the rest of the range.
- A clip on a higher layer over inserted media after the range stays over the same frames of that media.
- An item that has gone to air or is about to cannot be cut into: the message says where it ends, so you can mark from after that.

A range that runs across other deleted scenes, or into a scene cut, is refused.

### Change the sound

1. Click the **AUDIO** lane to pick up a piece of sound. You get the whole segment under the pointer, or the marked range if you click inside it.
2. To set a level on only part of a segment, put the playhead there and press **C** or **✂ Cut** first, then click the piece you want.
3. Press **[** or **]**, or **−dB** or **+dB**, to change it one decibel at a time, from -60 to +12 dB.

These levels go to air and are heard in the preview. The **MUTE** button and the volume slider affect only this PC's speakers. To remove sound completely, delete the scene, which takes the picture too.

### Listen to an audio pair

A recording with more than one audio pair has a lane for each, named for its channels as in the EDL and on the capture deck: **CH 1-2**, **CH 3-4** and so on.

Choosing a pair is **for the editor's ears only**. Click a lane's name, or double-click in its lane, and the preview plays that pair at once, and keeps playing it until another is clicked. If the preview was stopped, it starts playing. The pair heard is marked **▶** and its waveform is bright; the others are dimmed. Nothing about it goes to air, and it is not saved or undone.

**On air**, every pair the receiver carried goes out on its own SDI channels: CH 1-2 on channels 1-2, which is the default pair a downstream device monitors, CH 3-4 on channels 3-4, and so on. Which pair is heard on air is chosen downstream, on the hardware (router or monitor), not in Emerald. Levels and deleted sound set in Live Edit apply to every pair. Under an inserted item, the item's sound goes out on every pair, so whichever pair the hardware has chosen hears it.

A track added to the recording's files, such as music, can be listened to in the preview. It is not in the delay, so it does not go to air.

The sound lanes draw each continuous run of the recording as one block, and the part still being recorded as another; the files' own boundaries are shown in the infinite view.

From one segment into the next, the preview plays without a break: the next file is opened eight seconds ahead, set going just before this one ends, and put on screen at the join, while the sound runs on from one file into the other. Into and out of an ingest item placed on the timeline (insert, replace, fit to fill) works the same way: the item, or the recording after it, is held ready on its frame, set going just before the change at the speed it plays at, and put on screen at it; the timeline is redrawn a quarter of a second later, out of the picture's way. A preview that stands still is told to play again and logged as `liveedit.stoodstill`.

In the preview, the sound of a recording with several tracks is played by Emerald itself (`PreviewSound`), because Windows would play the last track whatever was chosen. After a click far from where you were, it may be silent for a moment while it is read. The small previews play CH 1-2, from a copy kept in the data folder's `tracks` folder (the newest 12).

### Use bookmarks

Press **B** or **Bookmark**. The dialog lists the day's bookmarks, with the timecode box already filled in from the playhead. Type a name and press **Add**. To change one, select it, edit it and press **Update**. Bookmarks draw as amber lines, and **Up** and **Down** step between them.

### Go live

Place any edits you want ready, then:

1. Press **● Go Live**.
2. Choose the board, TX ports and delay, and read the summary box. There is no insert room to choose: inserts may grow the delay as far as this computer's memory, and then the delay drive, holds.
3. Press **Go Live**. If the capture deck is not recording, the button shows **■ Waiting to go live** until it starts.
4. Black goes out while the delay fills, and the big screen counts down under **ON AIR IN**. If the deck already has a delay buffer filling with enough room, this wait can be shorter.
5. When on air, the button becomes a solid red **■ END LIVE**, and a red mark and no edit zone appear on the timeline.

**While live,** every edit ahead of the no edit zone is sent to the transmitter as a new EDL version. The header shows `EDL v4 sent`, then `EDL v4 ✓` when the transmitter has taken it. If it says `NOT ACKNOWLEDGED`, press **Ctrl+Shift+E** to send it again. If an edit is refused, the reason appears in red on the selection line. Undo the change or make it further ahead.

**To end,** press the same button and confirm. The TX goes to black immediately, and nothing else on the timeline airs. Closing the window while live asks first, then does the same.

**Go Live and the playback deck's tidal lock are one transmission.** Only one can be armed or on air at a time, and each window shows the other's and can end it:
- **In Live Edit:** the playback deck's tidal lock shows on this button with **(Playback)**, for example **■ END LIVE (PLAYBACK)**. Press it and confirm to end it; Go Live can then be used here.
- **On the playback deck:** Live Edit's Go Live shows in the tidal lock panel as **LIVE EDIT: ARMED**, **LIVE EDIT: ON AIR** and so on, with its delay and TX ports. The arm button becomes **END LIVE EDIT'S AIR**. Press it and confirm to end it; tidal lock can then be armed there.

Either way the TX goes to black, and the log says which window ended it.

Live Edit works the same whichever deck started the air. Its countdown, delay readout, on-air mark and EDL are the same. The delay is read from the transmitter that is running: Live Edit's own for Go Live, or `LiveAir.DelayFrames` for the playback deck's. So inserts and deleted scenes show in the delay either way. Both countdowns read the delay line's `FramesWritten` every tick, and the transmitter also reports filling progress once a second.

```mermaid
stateDiagram-v2
    [*] --> Off
    Off --> Armed: Go Live
    Failed --> Armed: Go Live
    Armed --> CountingDown: deck recording
    CountingDown --> OnAir: delay full
    OnAir --> Draining: recording stopped
    CountingDown --> Draining: recording stopped
    Draining --> Off: played out
    Armed --> Off: End Live
    CountingDown --> Off: End Live
    OnAir --> Off: End Live
    Draining --> Off: End Live
    Armed --> Failed: fault
    CountingDown --> Failed: fault
    OnAir --> Failed: fault
    Draining --> Failed: fault
```

### Compare with air

- **▶ ON AIR** plays from the on-air mark and stays locked to it, so this screen can sit beside the playback monitor. The header shows the difference in frames. Any action that pauses ends the lock.
- **⟳ SYNC** reads the store again, then does the same.
- **AUTO**, on by default, checks every 30 seconds while locked and corrects a drift of more than 2 frames.

### Work past midnight

A recording that runs past midnight continues on the same ruler, after 23:59. The window moves to the next day when the on-air mark does, or at midnight if you stayed on today and nothing holds it back. A time you type past midnight means the one nearest the playhead, or the drop point in the Place dialog, so `00:10:00:00` typed at 00:05 the next morning stays on that morning. To name the later day outright, type `24:10:00:00`. While the ruler runs past a day, the Place dialog shows the date beside PLACE AT.

The ruler only reaches the next day once the recording has. Until then, a time after midnight means the start of the ruler. While something is on air that is refused as being in the no edit zone; with nothing on air it is placed there, so check the time shown before pressing Place. If the window changes day while the Place dialog is open, nothing is placed and you are asked to drop the file again.

## Buttons and controls

The tables list every control in the window, by area. "Key" is the keyboard equivalent.

![The transport bar's controls, grouped](images/live_edit_transport.png)

### Header (area A)

| Control | What it does | Key |
|---|---|---|
| **←** / **→** | Show the day before or after. Going to another day stops the ruler following today, and going back to today resumes it. Clears the marks and undo history. | |
| **Logs** | Opens the [Logs window](#logs-window). | |
| **● Go Live** | Opens the [Go Live dialog](#go-live-dialog). While a transmission is waiting, filling, on air or draining, the button ends it, after you confirm. | |

The Go Live button's label shows the state:

| Label | State |
|---|---|
| ● Go Live | Off or failed |
| ■ Waiting to go live | Waiting for the capture deck to record |
| ■ End Live (on air in 1:23) | Filling the delay |
| ■ END LIVE (solid red) | On air |
| ■ End Live (draining) | Recording stopped, the rest of the delay is playing out |

### Preview monitor (area C)

| Control | What it does | Available |
|---|---|---|
| Seek bar | Scrubs within the file | When its length is known |
| **▶** / **II** | Plays or pauses the preview | When a file has opened |
| **■** | Stops and returns to the file's start | When a file has opened |
| **Delete** | Permanently deletes an unreadable file and its companions (preview copy, metadata, and its master only if that master holds nothing else), after showing the list and size. **Cannot be undone.** It refuses a segment still being recorded. | Only when a file fails to open |

What the monitor shows follows the open tab:

| Tab | Monitor |
|---|---|
| **Capture**, **Ingest Media** | The player above, for the selected file |
| **Graphics** | The picture selected in the list, whole and on a checkerboard so transparency shows (GIFs move), with its name and size under it. **Click it** to open it large in a pop-up window (never bigger than the picture's own size, at most 85 % of the screen); Esc or a click closes the pop-up. |
| **XML Feed** | No player and no picture: the text the XML file holds now, with the file name and the time it was last read. It updates whenever the file is read again. |

Switching away from the player pauses it.

The volume slider and MUTE do not control this monitor. After 5 minutes with nothing playing it closes its file, so the storage limit can delete it; pick the file again to preview it.

### Lists (area C)

| Control | What it does |
|---|---|
| **CAPTURE MEDIA** | Lists the current recording's segments, newest first, with the one being recorded on top. The master column reads **master in-progress** while the 5-minute master holding that segment is still being recorded. |
| **INGEST MEDIA** | Lists the recording folders on the ingest media path, newest first, the one on air at the top. Double-click a folder to list its low-res clips. |
| **Path** | Ingest tab only. Chooses the ingest media path. |
| **Folder** | Opens the folder for the tab showing in Explorer: on the Ingest tab, the open recording folder or the ingest media path |
| **Refresh** | Reads the list being shown again: the capture store, or the ingest media. The ingest list also refreshes by itself. |
| Capture list row | Click to preview, double-click to take the timeline there |
| Ingest folder row | Double-click or Enter to open it. **ON AIR** marks the recording running now. |
| Ingest list row | Click to preview and see its metadata. With a mark in set, drag onto the timeline to place it at the mark. Backspace or **← Folders** goes back. |

### View controls (area D, left)

| Control | What it does | Key |
|---|---|---|
| **−** / **+** | Shows more or less time. See [zoom steps](#zoom-steps). | **-** / **+**, wheel |
| **❄** Freeze | While something is on air, the timeline normally slides under a fixed on-air mark. Freeze holds it still and lets the marks move across. It turns on by itself when you scroll or pan. Unfreezing carries on from the stretch on screen. | |
| **∞** Infinite | On (default): every segment as a block, zoomable to the whole day. Off: the recording as one bar showing how much has aired and how much is in hand, and the view opens no wider than the delay. | |

### Playing and air (area D, centre)

| Control | What it does | Key |
|---|---|---|
| **◄◄** / **►►** | Move back or forward one [zoom step](#zoom-steps) | **Shift+←** / **Shift+→** |
| **▶** / **⏸** | Plays or pauses. The button is greyed out when no file is under the playhead, as in a gap, but Space still works. | **Space** |
| **▶ ON AIR** / **■ ON AIR** | Plays locked to the on-air mark, or stops doing so | **Shift+A** |
| **⟳ SYNC** | Reads the store again and locks to the on-air mark | **Shift+S** |
| **AUTO** | Corrects drift every 30 seconds while locked. Has no effect otherwise. | |
| **● REC** / **■ REC** | Shows the incoming recording on the big screen, picture only, or goes back. Only while recording. Moving the playhead also goes back. | **R** |

### Editing (area D, centre)

| Control | What it does | Key | Available |
|---|---|---|---|
| **↶ Undo** / **Redo ↷** | Undo or redo placements, deleted scenes, levels and sound cuts, up to 50 steps. Marks and bookmarks are not included. A run of level presses counts as one step. Refused if it would change the no edit zone. | **Ctrl+Z** / **Ctrl+Y** or **Ctrl+Shift+Z** | When there is something to undo or redo |
| **Mark In** / **Mark Out** | Set the mark at the playhead, or remove it if it is already there | **I** / **O** | Always |
| **Delete Scene** | Makes the marked range black and silence on air, or changes the selected deleted scene to that range. Ingest media in the range is deleted with it: inserted media comes out, media laid over the recording goes black with it | | Both marks set |
| **Bookmark** | Opens the [Bookmarks dialog](#bookmarks-dialog) | **B** | Always |
| **Export** | Opens the [Export dialog](#export-dialog) | | Both marks set |

### Sound on this PC (area D, centre)

| Control | What it does | Key |
|---|---|---|
| **MUTE** | Silences the timeline's preview on this PC | **M** |
| Volume slider | Sets how loud the timeline's preview plays on this PC, with the level shown in dB beside it | |

Neither changes anything recorded or on air.

### Position (area D, right)

| Control | What it does |
|---|---|
| Go-to box | Type a position and press **Enter** to go there, or **Esc** to cancel |
| Timecode | The playhead's time. Display only. |
| `f 35,356/90,000  clip 356/750` | Frames into the recording and into the current file. Display only. |

### Timeline (area E)

| Part | Left click | Notes |
|---|---|---|
| Ruler | Moves the playhead. Hold and drag to scrub the big screen. | Middle-drag pans. Right-click opens the edit menu (below). |
| GRAPHICS lane | Selects a graphic. Drag the middle to move it, an edge to trim it. | Only there once a graphic is placed |
| XML lane | Selects an XML item. Drag the middle to move it, an edge to trim it. | Only there once an XML item is placed |
| Ingest layer (V1, V2 ...) | Anywhere on a clip selects it - the whole clip, picture and sound. Moves the playhead. Drag the middle to move it, up or down to another layer; drag an edge to stretch it (fit to fill). On an empty part, hold and drag to scrub. | Refused in the no edit zone. Accepts a drop, on the layer it is let go over. |
| **+ LAYER** / **×** in the name column | Adds a layer at the top / removes that layer | Up to eight. A layer with something on it is not removed. |
| CAPTURE MEDIA | Moves the playhead and picks up the piece of the recording's sound there (for C, [ and ] and the three buttons in the lane's name cell). A deleted scene is selected with its marks. Hold and drag to scrub. | Refused in the no edit zone, and the playhead stays put. Accepts a drop. |
| Scrollbar | Scrolls without moving the playhead | Turns Freeze on |
| **×** on a details card | Closes the card | |

To put the playhead inside the no edit zone, click the ruler or press **A**.

The timeline shows no tooltips: they were slow to open and close over a timeline redrawn every frame, and could hold the screen up.

**Right-click menu on the ruler.** Right-click the timecode ruler to open a menu where you clicked:

| Item | What it does | Available |
|---|---|---|
| **Select** | Selects the ingest media at that time, so you can drag it on its layer | When there is ingest media at that time, ahead of the no edit zone |
| **Del1** | Deletes the marked range and cuts the delay: air skips from Mark In to Mark Out, so the range never goes out and the delay is that much shorter from there. While live it is refused if it would leave less than 15 s of delay. | With Mark In and Mark Out set |
| **Del2** | Deletes the marked range to black, the same as **Delete Scene**: black and silence for its whole length, and the delay stays the same | With Mark In and Mark Out set |

Del1 and Del2 both take the ingest media in the range with them, on every layer (see **Delete a scene**). Inserted media is taken out by either, so the delay is that much shorter. Del1 cuts the recording part out, and media laid over it goes with it. Del2 makes the recording part black. Only the recording part counts towards Del1's 15 s limit. Both refuse a range that runs into a deleted scene or a cut, and Del2 one that runs across other deleted scenes.

| Button in the CAPTURE MEDIA name cell (✂, −, +) | What it does | Key |
|---|---|---|
| **✂ Cut** | Divides the sound at the playhead so each side can be set separately. Does not change what airs. | **C** |
| **−dB** / **+dB** | Lowers or raises the sound picked up by 1 dB | **[** / **]** |

The **[** and **]** keys and the two level buttons work on the selected ingest clip; with a piece of the recording's sound picked up, on that.

### Other keys

| Key | What it does |
|---|---|
| **←** / **→** | One frame, at any zoom |
| **Ctrl+←** / **Ctrl+→** | One second |
| **Home** / **End** | First frame of the first segment, or last frame of the last |
| **A** | Go to the on-air mark |
| **↑** / **↓** | Previous or next bookmark, showing its note |
| **Del** or **Backspace** | Remove the selected item, or restore the selected deleted scene |
| **Ctrl+Shift+E** | Send the EDL again |

Keys do nothing while the cursor is in a text box.

### Zoom steps

The window opens at 1 hour.

| Width shown | ◄◄ / ►► step | | Width shown | ◄◄ / ►► step |
|---|---|---|---|---|
| 24 hours | 1 hour | | 1 min | 1 s |
| 12 hours | 30 min | | 30 s | 1 s |
| 6 hours | 15 min | | 10 s | ½ s |
| 3 hours | 10 min | | 2 s | 5 frames |
| 1 hour | 1 min | | 1 s | 1 frame |
| 30 min | 30 s | | frames (20 across) | 1 frame |
| 10 min | 10 s | | | |
| 5 min | 5 s | | | |

### Typing a position

These work in the go-to box. The Place and Bookmarks boxes use the same rules, but read a relative form differently: Place counts from the drop point, and Bookmarks from the playhead, or from the selected bookmark when you press Update.

| Type | Means |
|---|---|
| `10:23:45:12` | That timecode |
| `24:10:00:00` | Past midnight: that place on the ruler, the next day. Refused if the ruler does not reach it. |
| `10:23:45` | That time, frame 0 |
| `23:45` | Minutes and seconds in the playhead's current hour |
| `35000` | Frame number, counted from the midnight the ruler starts on |
| `+50` / `-50` | Frames from the playhead |
| `+2s` / `-2s` | Seconds from the playhead |

## Dialogs

### Go Live dialog

| Control | What it does |
|---|---|
| Board | Boards that have a TX port |
| TX ports | Tick the ports to send on. A port another transmission holds is greyed out, with its user named. |
| IP stream only (no SDI) | Go live without the card: air is paced by the computer's clock and goes out as the IP stream alone. Ticking it unticks every port; unticking the last port ticks it. The IP stream is then ticked and cannot be unticked. With no board, it is ticked and is the only choice. |
| Delay | No delay, 30 s, 1, 2, 5 or 10 min, **from first segment**, or **when first segment is ready**. The last two settle the delay from how much is recorded when the deck hands over. |
| Insert room | Not a choice: unlimited. Inserts grow the delay in memory, raw and then compressed (DNxHD); when memory is full the rest goes to the delay line's file on the delay drive, raw, about 100 MB per second of delay (360 GB an hour at 1080p25), and is read back from there. An insert is refused only past the free space on that drive (less 4 GB), or past 2 hours of inserts in all. The playback deck's tidal lock works the same way. |
| Summary | The delay, about how big the buffer is before inserts, and the ports |
| **Cancel** / **Go Live** | Go Live needs a board and at least one port, or IP only and an address under Send to. It saves these choices for next time; the ports are remembered through IP only. |

### Place ingest media dialog

| Control | What it does |
|---|---|
| Overlay, Fit to fill, Replace, Insert | The [placement modes](#place-ingest-media), also **Alt+1** to **Alt+4**. Fit to fill and Replace are greyed out with no marked range. The dialog opens just above the timeline at mark in. |
| PLACE AT box | Where the item starts, filled in with mark in. Type another timecode to place it elsewhere. Locked to Mark In for the two range modes. |
| **Mark in** | Puts the box back to mark in |
| (no track choice) | A clip goes on as one item, picture and sound together. A file with only a picture, or only sound, goes on as what it has. |
| Summary box | What this choice will do. A problem shown here in red also disables Place. |
| **Cancel** / **Place** | Cancel places nothing. **Esc** cancels and **Enter** places. |

### Export dialog

| Control | What it does |
|---|---|
| Name | The file name, already suggested. The extension is added for you. |
| Metadata | Free text, saved to the `.json` beside the export and shown when the item is selected |
| **Cancel** / **Export** | Export is unavailable if the range covers no finished media |

### Bookmarks dialog

| Control | What it does |
|---|---|
| List | The day's bookmarks. Selecting one loads it into the fields, and double-clicking goes to it. |
| Name, Timecode | The fields for Add and Update |
| **Add** | Adds a bookmark at that timecode. One bookmark per frame. |
| **Update** | Changes the selected bookmark, including moving it |
| **Delete** | Removes the selected bookmark, without asking |
| **Go to** | Closes the dialog and moves the playhead to the selected bookmark |
| **Close** | Closes the dialog. Changes are saved at that point. |

### Logs window

The top list shows every placed item and deleted scene in the order air reaches it: **ON AIR AT**, **IN** (time until then), **ITEM**, **LENGTH** and **STATUS**.

| Status | Meaning |
|---|---|
| NOT LIVE | Nothing is live |
| WAITING | Live, not yet reached |
| CUED | Its media is open and ready |
| ON AIR | Playing now |
| AIRED | Played |
| MISSED | Air passed it and it did not play |
| PAST | Behind the mark, with nothing live from here |
| FAILED | It could not play |

The lower list is Live Edit's part of the application log, its newest 600 lines. **Clear** empties this view only, and the record on disk is kept. **Copy** (or Ctrl+C) copies the selected lines, or every line shown when none is selected.

**All logs** opens a window with only the log: every line of today from every part of Emerald (capture, tidal lock, EDL, playout, ingest, Live Edit and the rest), read back from the database (earlier sessions today too) and then live, with no limit on how many lines. Each message is shown in full, wrapped. It keeps the newest line in view until you scroll back. It stays open when the Logs window or Live Edit is closed. Progress lines, which are never written to the database, are left out. The **Logs** button in the Monitor opens the same kind of window with the Monitor's filters (area, day, level, search).

## Reading the screen

### Timeline colours

| Looks like | Means |
|---|---|
| Blue block | Segment not yet aired |
| Green outline | The segment loaded in the player |
| Orange block | Already aired |
| Amber, labelled `(recording)` | Still being recorded. Its length is assumed until it closes. |
| Green shading, and green lines down the whole timeline labelled MARK IN and MARK OUT | Marked range and marks |
| Amber line | Bookmark |
| Short black line at the bottom of the lane | Frames lost here. The EDL log has the details. |
| Black block with red outline, `■ DELETED` | Deleted scene. Dashed until conformed, then solid with `v12 ✓`. `SILENCE` on the sound lane. |
| Blue block on an ingest layer | Placed clip, picture and sound as one, its waveform faint across it and its level in the name when changed. Dashed outline means its speed is changed. |
| Dark shading over an ingest item | The part a clip on a higher layer covers: air plays the higher one there |
| Grey cover over a segment | The part a placed item replaces |
| Green waveform | Sound still to air. Amber once aired. Light blue on an ingest item. |
| Amber shading on CAPTURE MEDIA | Changed level, with its dB |
| White line on CAPTURE MEDIA | A sound cut |
| Purple block on the GRAPHICS lane | A picture or text graphic. Dark ramps at the ends are its fades. |
| Teal block on the XML lane, `XML` and the text's first line | An XML item |

"Conformed" means the transmitter has confirmed this edit as it reached the no edit zone.

### Readouts

| Where | Example | Means |
|---|---|---|
| Header | `no on-air mark - tidal lock is off` | Nothing is on air, and why |
| Header | `LIVE 10:27:14:06` | Live Edit's transmission and where it is |
| Header | `ON AIR 10:27:14:06` | The playback deck's transmission, which does not play these edits |
| Header | `DELAY 00:02:00:00 → 00:02:30:00 in 1:23` | The delay now, what it becomes, and how soon |
| Header | `EDL v4 ✓` | The transmitter is on the latest version |
| Selection line | `AUDIO 10:00:00:00 - 10:00:30:00 ...` | What is selected, or in red, why an edit was refused |
| Under the lists | `58 clips in D:\...` | Clip count, folder and other messages |

### Messages

| Message | What to do |
|---|---|
| `NO EDIT ZONE - ...` | Work further ahead of the on-air mark. |
| `That insert is ... long and there is room for ...` | The delay has grown as far as memory and the free space on the delay drive hold, or past 2 hours of inserts. Free space on the delay drive, remove an insert air has not reached yet, use Overlay or Replace instead, or go live again with a shorter delay. Del2 (delete to black) makes no room: it goes out as black for its own length. |
| `The inserts on the timeline would make the delay ...` | Inserts placed before Go Live add up to more than there is room for. The ones that do not fit are not played (REFUSED in the logs window) and the recording carries on. |
| `PLAYBACK REFUSED THE EDL - version ...` | Undo the change. See B1 under [Known issues](#known-issues). |
| `Click the audio lane to pick up a piece of sound first` | Click the recording on CAPTURE MEDIA, or select an ingest clip, then adjust. |
| `The marked range runs into a scene cut.` | Delete the scene on either side of the cut. Ingest media in a range is no longer refused (17 December): it is deleted with it. |
| `... has gone to air or is about to, so none of it can be deleted now` | The range reaches into an item air is playing or about to play. Mark from after the time the message gives. |
| `Cannot go live: ffmpeg was not found` | Install ffmpeg or set its path. See [Installation](09_INSTALLATION_AND_DEPLOYMENT.md). |
| `No board with a TX port was found. Air can go out as the IP stream only.` | Check the card and its driver, or go live IP only. |
| `... no preview copy beside it` | Export the range again. |

## Known issues

These are faults in the current code, not setup mistakes. IDs refer to the [technical assessment](11_TECHNICAL_ASSESSMENT.md). Entries marked "new" were found while writing this guide and are not in the assessment. None of these has been fixed unless its row says so.

### Can affect air

| ID | Problem | What to do |
|---|---|---|
| A3 | **Fixed in code.** The sound of a placed item was read at the wrong position and stayed in the first moments of the file. The fix is tested through the decoder but has not been heard at the card. | Listen to one placed item on a test output before relying on placed sound. |
| A2 | Stopping the recording while live freezes the output on a silent frame within about a second, instead of playing out the delay. If the recording stopped before the delay filled, it holds black. | Press **END LIVE** when ready to leave air. |
| B24 | Losing the source on a delayed feed holds a frozen, silent frame and does not fail. | Watch the output, and press **END LIVE** if needed. |
| A4 | **Fixed in code.** A source with more than one audio pair corrupted the sound on air. Every pair now goes out on its own channels, CH 1-2 first. Tested without a card; not yet heard at one. | Listen to each pair on a test output before relying on it. |
| | An export carries the first audio track only. | Use the masters when every track is needed. |
| B1 | Once an edit is refused as too late, every later edit is refused until it is undone. | Undo the refused change. |
| B20 | Fixed: inserts placed before Go Live are now checked. One that does not fit is not played, and the recording carries on. | None needed. |

### Can cost work or give wrong results

| ID | Problem | What to do |
|---|---|---|
| | Placed items, deleted scenes and sound edits are not saved. | Keep the window open for the whole job. |
| B2 | With an insert before the marks, Export takes the wrong material, off by the insert's length. | Export before placing inserts, or check the result. |
| B17 | Go Live and other windows can overwrite each other's saved settings. | Check your settings after using Go Live. |

### Minor

| ID | Problem | What to do |
|---|---|---|
| New | The small **Live Edit** button in the capture deck's lower panel opens the playback deck. (`src/Emerald.App/ShellWindow.xaml:1052`) | Use the top navigation. |
| New | The **▶** button is greyed out while the big screen shows the unfinished segment from the delay buffer, including while it plays. (`src/Emerald.LiveEdit/LiveEditWindow.xaml.cs:3812`) | Use **Space**. |
| B18 | The last segment can stay marked as recording after a stop, which also holds back the day rollover. | Press **Refresh** if it does not clear. |
| C14 | The on-air mark is wrong during Fit to fill. | Trust the output, not the mark, for that stretch. |
| C15 | A deleted scene isn't black in the preview on frames from the delay buffer. Air is not affected. | None needed. |
| C16 | The Export button becomes available again during an export. | Wait for the banner to finish. |
| C49 | The placeholder can read "about every 0 min". | Ignore the figure. |

## Not verified

- **The window was not run for this guide.** Behaviour comes from the code, and no control was clicked. Colours and labels come from the code, but exact appearance and how the symbols display were not seen.
- **Nothing was seen on a card.** That includes everything about what airs.
- **The new known issues** were found by reading the code and were not reproduced in the running app.
