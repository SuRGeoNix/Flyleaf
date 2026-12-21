# M2M100 subtitle translation for Flyleaf

This Windows x64 plugin translates text subtitles and generated captions offline. Its M2M100 418M model supports 100 languages in one 638 MB download.

Download the model from **Settings → Plugins → M2M100** or from **Subtitles → Translate subtitles**. The subtitle menu shows the playback and export commands once the model is installed.

Select **Translate during playback…** to show translated subtitles. The language dialog uses the track's language when known and defaults to English otherwise. The target starts with the first compatible entry in your **Preferred languages**, excluding the source language. Select **Show all target languages** to choose another supported language. Select **Stop playback translation** to return to the original subtitles.

Select **Export translated SRT…** to translate the complete text track from a local file, network share, standalone subtitle URL, or seekable web video. Export retains media-relative timing and includes short cues. Embedded web tracks can require reading much of the media. Progress is shown in the Subtitles panel, and the same menu offers cancellation. Playback translation pauses during export and resumes if the source stays selected.

Under **Settings → Plugins → M2M100 → Export**, **Beam width** controls how many candidate translations the decoder considers during export. The default is 3. Use 1 for the same decoding as playback. Higher values can change the wording and increase export time. The original cue timestamps are used at every width.

Flyleaf reads ahead through the existing subtitle reader for external text tracks. For embedded subtitles, it uses a separate reader on local files, network shares and seekable web video by default. A remote seek cancels outdated read-ahead, and the background reader retries after a timeout. Starting or seeking can buffer briefly to prepare upcoming translations. Live playback adds no translation buffering.

Under **Settings → Subtitles → Translation**, choose where embedded read-ahead is enabled and how much time a translated cue needs before it can appear. The default is 500 ms of viewing time, accounting for playback speed. A cue that misses this window is skipped. PGS and other bitmap subtitle formats require OCR before they can be translated.

**Smooth rolling WebVTT** controls which lines appear in both the original and translated captions. It applies when a subtitle track opens.

The NuGet package places managed dependencies beside the plugin DLL in `Plugins/M2M100` and the ONNX Runtime native DLLs in `Plugins/M2M100/native/win-x64`, including for single-file publish. Models download separately to `%LOCALAPPDATA%\Flyleaf\M2M100`. Subtitle text stays on the device.

Build and pack the plugin with `dotnet pack Plugins/M2M100/M2M100.csproj -c Release`. A package consumer needs a FlyleafLib build with `ISubtitleTranslator` and a .NET 10 Windows host.

The model is derived from [Meta's MIT-licensed M2M100 418M checkpoint](https://huggingface.co/facebook/m2m100_418M). The [quantized ONNX conversion](https://huggingface.co/Xenova/m2m100_418M/tree/30cbdb427b4dc2e8462b4403538d79b4094b0d0e) provides the downloadable weights.
