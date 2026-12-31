# FastVideo Media Player 0.1.0.76 (up to UHD)

Also available for **[macOS (Apple silicon)](https://github.com/peteraellig/fast-video-player-macos)**.

Formerly **fast video player**. For receiving OMT and NDI there is a separate program, the FastVideo OMT Player.

A Windows playout tool for single clips or a cue list. It sends video and audio over **NDI**, **OMT**, **HDMI** and **SDI** (Blackmagic DeckLink / UltraStudio), with local audio monitoring.

**[Download the Windows x64 installer · version 0.1.0.76](https://github.com/peteraellig/fast-video-player/releases/download/v0.1.0.76/FastVideoMediaPlayer-Setup-0.1.0.76.exe)**

![CuePlayer main screen with cue list and video preview](logo/Mainscreen.png)

## Features

- **UHD playback and upscaling.** The player uses the GPU for video decoding and scaling where supported, reducing CPU load on less powerful PCs. If playback repeatedly misses the selected output rate or drops frames, the player warns you and suggests a smaller output format or moving the OMT/NDI receiver to another PC.
- **Cue list.** Save playlists as `.cuelist` files. Reorder clips by dragging them, using the ▲ and ▼ buttons, or pressing Alt + arrow keys.
- **First frame ready.** When playback is stopped, the selected clip's first frame appears on all outputs.
- **End actions per clip.** Choose Hold last, Black, Cut next, Fade next, Loop or Loop fade, jump or jump fade. The playlist stores the fade time (100–1000 ms). With Jump, you can loop parts of or the entire playlist indefinitely.
- **Seamless transitions.** Two playback decks let the next clip preroll while the current clip plays.
- **Countdown.** Use the **Last 10 s** button to jump to the final 10 seconds (rehearsal mode). An on-screen countdown shows the time remaining.
- **Audio choice per clip.** Send all channels of the file (up to 16), select a stereo pair, play any single channel in mono on output channels 1+2, or mute the clip. Single-channel selection is useful for files with one language per track.
- **Multichannel output.** OMT, NDI and SDI carry 2, 8 or 16 audio channels (Settings, “Audio out”). SDI depends on the card.
- **Audio level meters.** See the level of every channel in the file.
- **Outputs.** OMT or NDI / SDI / HDMI / local audio.
- **Update note.** At program start the player checks whether a new version is available and can download and install it. You can turn the question off in Settings.
- **API Control.** HTTP control is disabled by default and can be enabled in the ‘Remote control’ tab for this PC or for the network (port 8095; optionally, only specific IP addresses; firewall rule via a button). Afterwards, Companion, vMix, Stream Deck or a browser can control the player using simple URLs such as /api/go or /api/cue/3/play and check its status with /api/state, as the player does not send any data on its own initiative.  
Under /api and in the player’s Help window, you will find all the URLs with examples for browsers, Companion, vMix, Stream Deck and PowerShell.  

## Supported files

| Media | Formats |
| --- | --- |
| Video containers | `.mp4`, `.mov`, `.m4v`, `.mkv`, `.mxf`, `.avi`, `.wmv`, `.webm`, `.mpg`, `.mpeg`, `.ts`, `.m2ts`, `.mts`, `.flv` |
| Audio-only files | `.mp3`, `.wav`, `.aac`, `.m4a`, `.flac` |
| Video codecs via FFmpeg | H.264, H.265/HEVC, MPEG-2 (including XDCAM in MXF), ProRes, DNxHD/DNxHR, MJPEG, DV, VP8/VP9, AV1, WMV/VC-1 |
| vMix recordings | VMX1 video, decoded with libvmx |
| Audio codecs | PCM, AAC, MP3, AC-3, FLAC, Opus |
| Still Images | JPG, JPEG, PNG, BMP, GIF (only first image), TIFF / TIF

FFmpeg reads all audio tracks together, in the file's own channel order (other sample rates than 48 kHz are converted). Interlaced files are deinterlaced.

The codec list includes formats FFmpeg normally handles. The combinations below have been tested with real files. When you add a file, the player checks it and shows “not supported” if it cannot decode the picture.

## Tested

| Container | Tested configuration |
| --- | --- |
| MP4 | H.264 video with stereo audio |
| MOV | ProRes video with one 8-channel audio track |
| MXF | Eight mono audio tracks |
| MXF | 16-channel test file |
| AVI | VMX1 video with one 8-channel audio track |
|     | all image formats

**Output tests** 
- covered 2160p 50/60, 1080p50/60, 1080i50, 720p50/60 over NDI, OMT.
- covered 1080p50, 1080i50/60, 720p50 over SDI. The SDI test used an Blackmagic SDI card.

**Not yet tested or supported** 
- 59.94 output, 2160p over SDI
- files with more than two audio channels at sample rates other than 48 kHz. In those files, channel order may be incorrect.
- ProRes 4444 mit Alpha or 10-Bit-DNxHR

## Requirements and installation

Run the installer on 64-bit Windows 10 or 11. It includes the .NET runtime. The interface requires the Microsoft Edge WebView2 Runtime.
For NDI output, install the NDI runtime separately. For SDI output, install Blackmagic Desktop Video separately.

## Build from source

Install the .NET 10 SDK on Windows. The project expects the OMT SDK files `libomt.dll` and `libvmx.dll` in `../sdi_converter/third_party/omt/Libraries/Winx64/`, relative to the project directory.

Run `dotnet build CuePlayer.csproj -c Release` to build the player. To create a self-contained installer, install Inno Setup and run `setup\build.cmd`. The installer is written to `publish/`.

## License

CuePlayer is released under the [BSD Zero Clause License (0BSD)](LICENSE). Bundled third-party components retain their respective licenses, listed in the [third-party notices](licence/THIRD-PARTY-NOTICES.txt).

by Peter Aellig and Claude Opus 5.5
