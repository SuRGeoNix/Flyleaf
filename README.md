# <img src="Images/Flyleaf_TitleBar_128.png" width="32" alt=""> *Flyleaf*

**Windows media player & .NET media engine powered by FFmpeg and DirectX**

[![Flyleaf](https://img.shields.io/github/v/release/SuRGeoNix/Flyleaf?filter=flyleaf-v%2A&sort=date&label=Flyleaf)](https://github.com/SuRGeoNix/Flyleaf/releases/latest)
[![FlyleafLib](https://img.shields.io/nuget/v/FlyleafLib?label=FlyleafLib)](https://www.nuget.org/packages/FlyleafLib)
[![FlyleafME](https://img.shields.io/nuget/vpre/FlyleafME?label=FlyleafME)](https://www.nuget.org/packages/FlyleafME)

**[Download](https://github.com/SuRGeoNix/Flyleaf/releases/latest)** · [Documentation](https://github.com/SuRGeoNix/Flyleaf/wiki) · [Samples](https://github.com/SuRGeoNix/Flyleaf/tree/master/Samples)

![Flyleaf](Images/Flyleafv3.12.png)

## Packages

### FlyleafLib — Media Engine

The core .NET media library for applications that need fast, flexible audio and video playback through FFmpeg and DirectX.

### UI Controls

**FlyleafHost** is the core video host control and ships with FlyleafLib for WPF and WinForms. For WinUI, install the separate `FlyleafLib.Controls.WinUI` NuGet package. **FlyleafME** is a higher-level WPF control built on FlyleafHost, with customizable playback controls, overlays, and panels.

| Package | Description | Links |
| --- | --- | --- |
| **FlyleafME** | Modern, customizable WPF Media Element control (.NET 10) | [NuGet](https://www.nuget.org/packages/FlyleafME#releasenotes-body-tab) · [Quick start](FlyleafME/README.md) |
| **FlyleafME Legacy** (`FlyleafLib.Controls.WPF`) | Original WPF Media Element control | [NuGet](https://www.nuget.org/packages/FlyleafLib.Controls.WPF#releasenotes-body-tab) |
| **FlyleafHost.WinUI** (`FlyleafLib.Controls.WinUI`) | Hardware-accelerated WinUI media surface | [NuGet](https://www.nuget.org/packages/FlyleafLib.Controls.WinUI#releasenotes-body-tab) |

### Plugins

Extend FlyleafLib with support for web media, torrents and subtitle services. Each plugin is distributed separately through NuGet.

| Plugin | Description | Links |
| --- | --- | --- |
| **YTDLP** | Play web media through yt-dlp with optional browser cookies | [NuGet](https://www.nuget.org/packages/FlyleafLib.Plugins.YTDLP#releasenotes-body-tab) · [Source](https://github.com/SuRGeoNix/Flyleaf.Plugins.YTDLP) |
| **BitSwarm** | Stream media from torrents while they download | [NuGet](https://www.nuget.org/packages/FlyleafLib.Plugins.BitSwarm#releasenotes-body-tab) · [Source](https://github.com/SuRGeoNix/Flyleaf/tree/master/Plugins/BitSwarm) · [BitSwarm](https://github.com/SuRGeoNix/BitSwarm) |
| **LibAss** | Render styled SRT and ASS/SSA subtitles, including embedded tracks | [NuGet](https://www.nuget.org/packages/FlyleafLib.Plugins.LibAss#releasenotes-body-tab) · [Source](https://github.com/SuRGeoNix/Flyleaf/tree/master/Plugins/LibAss) |
| **OpenSubtitlesOrg** | Search for and download subtitles online | [NuGet](https://www.nuget.org/packages/FlyleafLib.Plugins.OpenSubtitlesOrg#releasenotes-body-tab) · [Source](https://github.com/SuRGeoNix/Flyleaf/tree/master/Plugins/OpenSubtitlesOrg) |
| **SubtitlesConverter** | Detect and convert subtitle encodings to UTF-8 | [NuGet](https://www.nuget.org/packages/FlyleafLib.Plugins.SubtitlesConverter#releasenotes-body-tab) · [Source](https://github.com/SuRGeoNix/Flyleaf/tree/master/Plugins/SubtitlesConverter) |
| **Whisper** | Generate captions on-device from file and live audio, and export SRT | [NuGet](https://www.nuget.org/packages/FlyleafLib.Plugins.Whisper#releasenotes-body-tab) · [Source](https://github.com/SuRGeoNix/Flyleaf/tree/master/Plugins/Whisper) |
| **M2M100** | Translate text subtitles and generated captions offline across 100 languages | [NuGet](https://www.nuget.org/packages/FlyleafLib.Plugins.M2M100#releasenotes-body-tab) · [Source](https://github.com/SuRGeoNix/Flyleaf/tree/master/Plugins/M2M100) |

## Overview

✅ **Play Everything** <sub>(Audio, videos, images, and playlists from local and network sources)</sub>

- *Extends FFmpeg's supported protocols and formats with additional plugins <sub>(YTDLP, BitSwarm)</sub>*
- *Accepts Custom I/O Streams and Plugins to handle non-standard protocols / formats*

✅ **Play it Smoothly** <sub>(Even with high resolutions 8K / HDR)</sub>
- *Coded from scratch to gain the best possible performance with FFmpeg & DirectX using video acceleration and custom pixel shaders*
- *Threading implementation with efficient cancellation which allows fast open, play, pause, stop, seek and stream switching*

✅ **Embed in Your App**
- *Provides a DPI aware, hardware accelerated Direct3D Surface (FlyleafHost) which can be hosted as normal control to your application and easily develop above it your own transparent overlay content*
- *All the implementation uses UI notifications (PropertyChanged / ObservableCollection etc.) so you can use it as a ViewModel directly*
- *For WPF, FlyleafME provides a composable playback UI with customizable controls and panels*

## Features

### *FFmpeg*
- *HLS Live Seeking <sub>Seek within the available live HLS window when enabled with a supported FFmpeg build</sub>*
- *Custom FFmpeg Builds <sub>Optional builds with Flyleaf-specific optimizations and patches for persistent HTTP/HTTPS connections in HLS, Windows Schannel TLS 1.3, and MPEG-TS HEVC seeking. See [Flyleaf FFmpeg Releases](https://github.com/SuRGeoNix/FFmpeg/releases) for recommended binaries and patch details.</sub>*
- *Capture Devices <sub>Pass the format, input and options with a single URL, e.g. fmt://gdigrab?desktop&framerate=30</sub>*
- *FFmpeg ABI <sub>FlyleafLib can use any Windows shared FFmpeg build compatible with its [Flyleaf.FFmpeg.ABI](https://github.com/SuRGeoNix/Flyleaf.FFmpeg.ABI) bindings</sub>*
### *Playback*
- *Open / Play / Pause / Stop*
- *Playback Speed / Reverse Playback*
- *Low-Latency Playback <sub>(Configurable live latency limits, such as a 500 ms maximum, with playback speed correction)</sub>*
- *Zero-Latency Playback <sub>(Presents the latest available live video frame as soon as it is decoded)</sub>*
- *Seek Backward / Forward <sub>(Short / Medium / Large Step)</sub>*
- *Seek to Time / Seek to Frame / Seek to Chapter / Frame Stepping*
### *Video*
- *Video Output <sub>(Enable / Disable, GPU Adapter Selection, VSync)</sub>*
- *Video Processors <sub>(FlyleafVP / D3D11VP / SwsScale)</sub>*
- *Hardware-Accelerated Decoding & Zero-Copy Rendering <sub>(Cropping with vertex shaders)</sub>*
- *Deinterlacing <sub>(D3D11VP only - Supports double rate)</sub>*
- *360° Video & Fisheye Dewarping <sub>(FlyleafVP only)</sub>*
  - Equirectangular *<sub>(sphere view)</sub>*
  - Single-lens fisheye dewarping with sphere and panorama views, plus independently navigable quad sphere and quad panorama views
  - Side-by-side dual-lens fisheye dewarping with sphere and full-sphere panorama views
- *HDR playback <sub>(FlyleafVP only)</sub>*
  - **Display-aware HDR pipeline** with automatic or configurable target black and peak luminance, from tone mapping through output encoding. Native HDR uses linear scRGB, and SDR output uses inverse BT.1886.
  - **IPTPQc4 gamut mapping** with a display-aware 3D LUT for perceptual BT.2020-to-BT.709 conversion on the SDR path
  - **HDR10 / HDR10+** with HDR Detect to measure frame luminance for dynamic PQ spline tone mapping
  - **HLG** uses BT.2100-3 system gamma calculated from the target display’s peak luminance, with the extended-range formula below 400 or above 2,000 nits
  - **Dolby Vision** with RPU-based picture reconstruction for supported variants of Profiles 5, 7, 8, and 10 (AV1)
    - Profile 7 Full Enhancement Layer (FEL) reconstruction
    - CM 2.9 and CM 4.x support, including L1/L3 luminance metadata, L2/L8 trims, L5 active area, and L9/L10 source gamut and target display metadata
    - HDR Detect measures luminance when Dolby Vision luminance metadata is unavailable or when HDR Detect is explicitly selected
  - See [Flyleaf HDR Engineering](https://github.com/SuRGeoNix/Flyleaf-HDR-Engineering) for the pipeline design, implementation details, and validation
- *Scaling & Super Resolution*
  - Upscaling with Bilinear or Catmull–Rom <sub>(FlyleafVP only)</sub>
  - Downscaling with Bilinear or Area <sub>(FlyleafVP only)</sub>
  - Super Resolution <sub>(D3D11VP only - NVIDIA / Intel)</sub>
- *Chroma Siting <sub>(Aligns chroma samples in subsampled YUV using source metadata, with left siting as the default)</sub>*
- *Embedded ICC Profiles <sub>(FlyleafVP only)</sub>*
- *Video Framing*
  - Video Size <sub>(Fit to Window with Keep / Fill / Custom aspect ratio, or Original Size)</sub>
  - Panning & Zooming <sub>(Drag to reposition the picture, or zoom in and out)</sub>
  - Mirroring (Horizontal / Vertical Flip) <sub>(FlyleafVP only)</sub>
  - Rotation
  - Cropping
- *Video Filters <sub>(Brightness / Contrast / Hue / Saturation)</sub>*
- *Split-Frame / Alpha Packing <sub>(FlyleafVP only - Special technique to support alpha with hardware acceleration)</sub>*
- *Recording & Snapshots*
### *Audio*
- *Enable / Disable*
- *Device Preference*
- *Add / Remove Delay <sub>(Short / Large Step)</sub>*
- *Volume <sub>(Up / Down / Mute)</sub>*
- *Native Audio Formats <sub>(Sample Formats / Sample Rates / Channel Layouts)</sub>*
- *Languages support <sub>System's default languages as priorities for audio streams</sub>*
### *Subtitles*
- *Enable / Disable*
- *Add / Remove Delay <sub>(Short / Large Step)</sub>*
- *Bitmap Subtitles support*
- *Built-in synchronized lyrics for audio playback <sub>(LRC and Enhanced LRC)</sub>*
  - Load `.lrc` files directly or discover matching sidecars such as `Song.lrc` next to `Song.mp3` when local subtitle search is enabled
  - Enhanced LRC exposes the active word or syllable through `Player.Subtitles.ActiveLyricSpan` for karaoke-style highlighting
- *Styled ASS/SSA and SRT rendering <sub>LibAss plugin</sub>*
- *Advanced Character Detection and Convert to UTF-8 <sub>SubtitlesConverter plugin</sub>*
- *Speech-generated captions during file and live playback, with SRT export for seekable local media <sub>Whisper plugin</sub>*
- *Offline translation during playback and translated SRT export for text subtitle tracks <sub>M2M100 plugin</sub>*
- *Languages support <sub>System's default languages as priorities for subtitles streams</sub>*
### *UI Control (FlyleafHost)* <sub>*WPF / WinUI &amp; WinForms (Partially)*</sub>
- *Attach / Detach*
- *Activity / Idle Mode*
- *Drag Move <sub>(Self / Owner)</sub>*
- *Drag & Drop Swap*
- *Drag & Drop Open*
- *Full / Normal Screen*
- *Resize / Resize & Keep Ratio*
- *Z-Order*

To show the same video in two hosts, assign `Player` on the main host and set `ReplicaPlayer` on the second host to the same player. This works with WPF, WinForms, and WinUI. The second host owns its `ReplicaOutput`, which provides independent zoom, pan, and aspect ratio. Clear `ReplicaPlayer` to release the view. A replica shares the player's D3D11 device and HDR mode and renders video without the main host's subtitles, Direct2D drawing, or custom post-processing. The [WPF minimap sample](Tests/WpfFlyleafHost/OverlayStandAlone.xaml) uses a replica behind a WPF overlay.

### *UI Control (FlyleafME)* <sub>*WPF / .NET 10*</sub>

`FlyleafME` package · [Quick start](FlyleafME/README.md)

- *Customizable Playback Bar / Seek Bar / Context Menu*
- *Media Queue / Slideshow*
- *Docked / Floating / Overlay Panels <sub>(Playback, Video, Audio, Subtitles, Media Information, Queue, Settings)</sub>*
- *Customizable Subtitle Text / On-Screen Display*
- *Dark / Light / System Themes with Accent Colors*
### *UI Control (FlyleafME Legacy)* <sub>*WPF / .NET 8 and .NET 10*</sub>

`FlyleafLib.Controls.WPF` package

- *Flyleaf Bar Control / Slider*
- *Flyleaf Popup Menu*
- *Flyleaf Settings Dialog*
- *Color Themes <sub>Based on Material Design in XAML</sub>*
- *Style / Control Template Customization*
### Misc.
- *Mouse & Key Bindings <sub>All the implementation supports customizable mouse & key bindings which can be assigned to an embedded or a custom actions (find defaults [here](https://github.com/SuRGeoNix/Flyleaf/wiki/Player-(Key-&-Mouse-Bindings)))</sub>*
- *Audio Player <sub>Can be used as an audio player only without the need of UI Control</sub>*
- *Downloader / Remuxer <sub>The library can be used also for downloading & remuxing</sub>*
- *Extractor <sub>The library can be used also for extracting video frames (supports also by X frames Step)</sub>*

## Building from Source

FFmpeg native binaries are no longer included in the repository. They are distributed separately through [Flyleaf FFmpeg releases](https://github.com/SuRGeoNix/FFmpeg/releases).

After cloning the repository, run `Download-FFmpeg.bat` from the repository root to download the recommended FFmpeg build into the `FFmpeg/` directory.

```powershell
git clone https://github.com/SuRGeoNix/Flyleaf.git
cd Flyleaf
.\Download-FFmpeg.bat
```

The script downloads a pinned Windows x64 LGPL shared build, ensuring consistent FFmpeg versions across development environments. Running it again replaces the existing FFmpeg binaries.

Once downloaded, open `FlyleafLib.sln` in Visual Studio to build the library and samples.

> **Repository history update (November 2026):** Git history was rewritten to remove obsolete binaries and media assets, reducing packed storage by approximately 98.5%. If you cloned or forked Flyleaf before the rewrite, a fresh clone is recommended. Existing forks or branches based on the old history may need to be recreated or rebased.

## Acknowledgments

*Flyleaf wouldn't exist without them!*
* *For the Core*
  * ***[FFmpeg](http://ffmpeg.org/)*** / ***[Flyleaf.FFmpeg.ABI](https://github.com/SuRGeoNix/Flyleaf.FFmpeg.ABI)***
  * ***[Vortice](https://github.com/amerkoleci/Vortice.Windows)***
  * *Major open source media players and renderers* ***[FFplay](https://github.com/FFmpeg/FFmpeg/blob/master/fftools/ffplay.c)***, ***[Kodi](https://github.com/xbmc/xbmc)***, ***[Libplacebo](https://github.com/haasn/libplacebo)***, ***[MPCVR](https://github.com/Aleksoid1978/VideoRenderer/)***, ***[MPV](https://github.com/mpv-player/mpv)***, ***[VLC](https://github.com/videolan/vlc)***

* *For the Plugins*
  * ***[BitSwarm](https://github.com/SuRGeoNix/BitSwarm)***
  * ***[libass](https://github.com/libass/libass)*** / ***[AssRender-Vapoursynth](https://github.com/AmusementClub/assrender)***
  * ***[OpenSubtitles.org](https://www.opensubtitles.org/)***
  * ***[YT-DLP](https://github.com/yt-dlp/yt-dlp)*** / ***[Flyleaf.Plugins.YTDLP](https://github.com/SuRGeoNix/Flyleaf.Plugins.YTDLP)***
