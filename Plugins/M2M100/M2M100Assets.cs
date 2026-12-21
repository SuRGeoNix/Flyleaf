using System.Security.Cryptography;

namespace FlyleafLib.Plugins.M2M100;

internal static class M2M100Assets
{
    const string Revision = "30cbdb427b4dc2e8462b4403538d79b4094b0d0e";
    const string Origin = "https://huggingface.co/Xenova/m2m100_418M/resolve/" + Revision + "/";

    sealed record Asset(string Name, string RemotePath, long Length, string Sha256);

    static readonly Asset[] Files =
    [
        new(M2M100Session.EncoderFile, "onnx/" + M2M100Session.EncoderFile, 287856370, "13A94E354A9140764EB81102D77D3EC6952D796E6F113C651EEB3C3443DA0386"),
        new(M2M100Session.DecoderFile, "onnx/" + M2M100Session.DecoderFile, 344128178, "007654BCABB6CEA6FD3BDE34CE933137B431330B3755781145D7B6906270B45A"),
        new(M2M100Session.SentencePieceFile, M2M100Session.SentencePieceFile, 2423393, "D8F7C76ED2A5E0822BE39F0A4F95A55EB19C78F4593CE609E2EDBC2AEA4D380A"),
        new(M2M100Session.VocabularyFile, M2M100Session.VocabularyFile, 3708092, "B6E77E474AEEA8F441363ACA7614317C06381F3EACFE10FB9856D5081D1074CC")
    ];

    static readonly HttpClient Http = new();
    static readonly SemaphoreSlim DownloadGate = new(1, 1);
    internal static readonly string DirectoryPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Flyleaf", "M2M100", Revision);
    internal static readonly long TotalBytes = Files.Sum(file => file.Length);
    internal static bool Available => Files.All(IsInstalled);

    static bool IsInstalled(Asset file) => new FileInfo(Path.Combine(DirectoryPath, file.Name)) is { Exists: true } info && info.Length == file.Length;

    internal static async Task DownloadAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        await DownloadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            long completed = 0;
            foreach (var file in Files)
            {
                if (!IsInstalled(file))
                    await DownloadFileAsync(file, completed, progress, cancellationToken).ConfigureAwait(false);
                completed += file.Length;
                progress?.Report((double) completed / TotalBytes);
            }
        }
        finally { DownloadGate.Release(); }
    }

    static async Task DownloadFileAsync(Asset file, long completed, IProgress<double>? progress, CancellationToken token)
    {
        string destination = Path.Combine(DirectoryPath, file.Name);
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var response = await Http.GetAsync(Origin + file.RemotePath, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
            {
                byte[] buffer = new byte[128 * 1024];
                int count;
                long reported = completed;
                while ((count = await source.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
                {
                    if (output.Length + count > file.Length)
                        throw new IOException($"{file.Name} exceeded the expected download size.");
                    hash.AppendData(buffer.AsSpan(0, count));
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    if (completed + output.Length - reported >= 1024 * 1024)
                    {
                        reported = completed + output.Length;
                        progress?.Report((double) reported / TotalBytes);
                    }
                }
                if (output.Length != file.Length || Convert.ToHexString(hash.GetHashAndReset()) != file.Sha256)
                    throw new IOException($"{file.Name} did not match the expected M2M100 model file.");
            }
            token.ThrowIfCancellationRequested();
            if (!IsInstalled(file))
                File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
