# Whisper for Flyleaf

Optional local speech recognition for generated subtitles and SRT export. This plugin requires FlyleafLib 3.12.11 or later. The packaged CPU runtime requires Windows x64, AVX2, and the Microsoft Visual C++ 2022 x64 runtime.

In FlyleafME, open **Settings → Plugins → Whisper** to choose a model and download it before opening media. **Base** (148 MB) is the default multilingual model. **Small Q5** (190 MB) is a larger multilingual model. **Custom file** uses a local Whisper.cpp GGML model. The Whisper language picker uses FlyleafLib language names. Stored codes such as `el`, `gre`, `ell` and `el-GR` all select Greek. **Automatic** lets Whisper detect the language. A short vocabulary hint can help with names and specialized terms.

The **Downloads** section installs the selected model, the optional Silero speech detector, and the optional Vulkan runtime independently. Models stay in `%LOCALAPPDATA%\Flyleaf\Whisper`. Vulkan DLLs go into a versioned `whisper.net-<version>\runtimes\vulkan\win-x64` subfolder. **Subtitles → Generate subtitles** also offers a quick model download. FFmpeg handles audio decode and resampling, and Whisper runs locally.

Speech detection runs when enabled and the Silero model is available. The advanced **Speech threshold** setting defaults to 50%. Lower it to include quieter speech or raise it to filter more background audio. For songs, turn detection off to include sung vocals the detector may skip. After changing recognition settings, start generated captions again or start a new export. Each export keeps the settings it started with. Whisper can still miss lyrics mixed with music.

**Export SRT** is available for seekable local files. It reuses captions already generated for the current audio track and fills the remaining sections in the background. Live inputs use the selected playback audio and display captions as speech recognition finishes. The Subtitles panel shows the model and runtime during generated captions and export.

Set the recognition language under **Subtitles → Generate subtitles → Speech language** or in **Settings → Plugins → Whisper**. The context menu applies the selected language to active generated captions and saves it for future captions and exports.

For live streams, generated captions normally buffer several seconds of audio and video together so Whisper can return cues before playback reaches their timestamps. The playback buffer also allows longer speech windows for recognition. Zero-latency playback and explicit live latency limits retain the low-latency caption path.

To try a local build, build this project and copy its output to `Plugins\Whisper` next to the player. Keep the CPU DLLs in `runtimes\win-x64` under that directory. The NuGet package copies the plugin and runtime to their expected locations at build and publish time.

## GPU acceleration

Vulkan accelerates Whisper on compatible NVIDIA, AMD, and Intel Windows x64 drivers. Install it from **Settings → Plugins → Whisper → Downloads**. It uses the same model files for live captions and SRT export. **Use GPU** defaults to enabled and requests offload through the installed Vulkan runtime. The plugin ships its CPU runtime under `Plugins/Whisper/native/win-x64`. Restart Flyleaf after downloading Vulkan if Whisper already loaded the CPU runtime.
