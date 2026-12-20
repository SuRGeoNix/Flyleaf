using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using global::Whisper.net.Ggml;
using global::Whisper.net.LibraryLoader;

namespace FlyleafLib.Plugins.Whisper;

internal sealed class WhisperAssets(string directory)
{
    const string VulkanVersion = "1.9.1";
    const int VulkanPackageSize = 36867136;
    const string VulkanPackageHash = "25FBEA771D8AAFFC4588A1D6AA1345A7BBC74912A8ADA895D1695BBACFC1135A";
    static readonly string[] VulkanFiles =
        ["whisper.dll", "ggml-whisper.dll", "ggml-base-whisper.dll", "ggml-cpu-whisper.dll", "ggml-vulkan-whisper.dll"];
    static readonly HttpClient Http = new();
    readonly SemaphoreSlim downloadLock = new(1, 1);

    internal string VadPath => Path.Combine(directory, "ggml-silero.bin");
    string VulkanRoot => Path.Combine(directory, $"whisper.net-{VulkanVersion}");
    static string VulkanFolder(string root) => Path.Combine(root, "runtimes", "vulkan", "win-x64");
    string LibrarySearchPath => Path.Combine(VulkanRoot, "Whisper.net.dll");
    internal bool IsDownloadedVulkanAvailable
        => VulkanFiles.All(file => File.Exists(Path.Combine(VulkanFolder(VulkanRoot), file)));

    internal void ConfigureRuntime()
    {
        bool hasVulkan = IsDownloadedVulkanAvailable;
        if (hasVulkan)
            RuntimeOptions.LibraryPath = LibrarySearchPath;
        RuntimeOptions.RuntimeLibraryOrder = hasVulkan
            ? [RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx]
            : [RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx];
    }

    internal string ModelPath(string model) => model switch
    {
        "base" => Path.Combine(directory, "ggml-base.bin"),
        "small-q5_1" => Path.Combine(directory, "ggml-small-q5_1.bin"),
        _ => null
    };

    internal Task DownloadModelAsync(string model, CancellationToken cancellationToken)
    {
        var path = ModelPath(model) ?? throw new InvalidOperationException("Choose a downloadable Whisper model.");
        var downloader = WhisperGgmlDownloader.Default;
        return model == "base"
            ? DownloadFileAsync(path, token => downloader.GetGgmlModelAsync(GgmlType.Base, cancellationToken: token), 147951465, cancellationToken)
            : DownloadFileAsync(path, token => downloader.GetGgmlModelAsync(GgmlType.Small, QuantizationType.Q5_1, token), 190085487, cancellationToken);
    }

    internal Task DownloadVadAsync(CancellationToken cancellationToken)
        => DownloadFileAsync(VadPath, token => WhisperGgmlDownloader.Default.GetGgmlSileroVadModelAsync(cancellationToken: token), null, cancellationToken);

    async Task DownloadFileAsync(string path, Func<CancellationToken, Task<Stream>> open, long? expectedSize, CancellationToken cancellationToken)
    {
        await downloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        string temporary = null;
        try
        {
            if (File.Exists(path))
                return;

            Directory.CreateDirectory(directory);
            temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await using var model = await open(cancellationToken).ConfigureAwait(false);
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                await model.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                if (output.Length == 0 || expectedSize.HasValue && output.Length != expectedSize.Value)
                    throw new IOException("The model download was incomplete.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            try { File.Move(temporary, path); }
            catch (IOException) when (File.Exists(path)) { } // Another instance finished first.
        }
        finally
        {
            if (temporary != null)
                try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            downloadLock.Release();
        }
    }

    internal async Task DownloadVulkanAsync(CancellationToken cancellationToken)
    {
        await downloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        string staging = null;
        try
        {
            if (IsDownloadedVulkanAvailable)
                return;

            staging = VulkanRoot + "." + Guid.NewGuid().ToString("N") + ".tmp";
            string extraction = VulkanFolder(staging);
            Directory.CreateDirectory(extraction);
            string archivePath = Path.Combine(staging, "vulkan.nupkg");
            string url = $"https://api.nuget.org/v3-flatcontainer/whisper.net.runtime.vulkan/{VulkanVersion}/whisper.net.runtime.vulkan.{VulkanVersion}.nupkg";

            using (var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                await using var contents = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var archiveFile = new FileStream(archivePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, useAsync: true);
                var buffer = new byte[65536];
                int read;
                while ((read = await contents.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
                {
                    if (archiveFile.Length + read > VulkanPackageSize)
                        throw new IOException("The Vulkan runtime package has an unexpected length.");
                    await archiveFile.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }

                archiveFile.Position = 0;
                byte[] hash = await SHA256.HashDataAsync(archiveFile, cancellationToken).ConfigureAwait(false);
                if (archiveFile.Length != VulkanPackageSize || Convert.ToHexString(hash) != VulkanPackageHash)
                    throw new IOException("The Vulkan runtime package did not match the expected release.");

                archiveFile.Position = 0;
                using var archive = new ZipArchive(archiveFile, ZipArchiveMode.Read, leaveOpen: true);
                foreach (string file in VulkanFiles)
                {
                    var entry = archive.GetEntry("build/win-x64/" + file) ?? throw new IOException($"The Vulkan runtime is missing {file}.");
                    await using var input = entry.Open();
                    await using var output = new FileStream(Path.Combine(extraction, file), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                }
            }

            File.Delete(archivePath);
            cancellationToken.ThrowIfCancellationRequested();
            try { Directory.Move(staging, VulkanRoot); }
            catch (IOException) when (Directory.Exists(VulkanRoot))
            {
                // Repair an incomplete cache without replacing files another instance may be using.
                string installed = VulkanFolder(VulkanRoot);
                Directory.CreateDirectory(installed);
                foreach (string file in VulkanFiles)
                {
                    string destination = Path.Combine(installed, file);
                    if (File.Exists(destination))
                        continue;

                    try { File.Move(Path.Combine(extraction, file), destination); }
                    catch (IOException) when (File.Exists(destination)) { } // Another instance installed this DLL.
                }
            }
        }
        finally
        {
            if (staging != null && Directory.Exists(staging))
                try { Directory.Delete(staging, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            downloadLock.Release();
        }
    }
}
