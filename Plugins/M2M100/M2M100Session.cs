using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;

namespace FlyleafLib.Plugins.M2M100;

internal sealed partial class M2M100Session : IDisposable
{
    // Order of the language tokens appended to the M2M100 vocabulary.
    internal const string LanguageCodes = "af am ar ast az ba be bg bn br bs ca ceb cs cy da de el en es et fa ff fi fr fy ga gd gl gu ha he hi hr ht hu hy id ig ilo is it ja jv ka kk km kn ko lb lg ln lo lt lv mg mk ml mn mr ms my ne nl no ns oc or pa pl ps pt ro ru sd si sk sl so sq sr ss su sv sw ta th tl tn tr uk ur uz vi wo xh yi yo zh zu";
    internal const string EncoderFile = "encoder_model_quantized.onnx";
    internal const string DecoderFile = "decoder_model_merged_quantized.onnx";
    internal const string SentencePieceFile = "sentencepiece.bpe.model";
    internal const string VocabularyFile = "vocab.json";

    const int EndToken = 2;
    const int UnknownToken = 3;
    const int FirstTextToken = 4;
    const int MaxInputTokens = 512;
    const int MaxOutputTokens = 160;
    const string CachePrefix = "past_key_values.";
    static readonly string[] EncoderInputs = ["input_ids", "attention_mask"];
    static readonly string[] EncoderOutputs = ["last_hidden_state"];
    static readonly string[] DecoderInputs = ["encoder_attention_mask", "input_ids", "encoder_hidden_states", "use_cache_branch"];

    readonly SentencePieceTokenizer tokenizer;
    readonly Dictionary<string, int> vocabulary;
    readonly string[] pieces;
    readonly InferenceSession encoder;
    readonly InferenceSession decoder;
    readonly string[] decoderInputs;
    readonly string[] decoderOutputs;
    readonly OrtValue emptyCache;
    readonly bool[] crossAttention;

    internal M2M100Session(string directory, SessionOptions options)
    {
        using var sentencePiece = File.OpenRead(Path.Combine(directory, SentencePieceFile));
        tokenizer = SentencePieceTokenizer.Create(sentencePiece, false, false);
        using var vocab = File.OpenRead(Path.Combine(directory, VocabularyFile));
        vocabulary = JsonSerializer.Deserialize<Dictionary<string, int>>(vocab)
            ?? throw new InvalidDataException("The M2M100 vocabulary is empty.");
        pieces = new string[vocabulary.Count];
        foreach (var (piece, id) in vocabulary)
            pieces[id] = piece;

        encoder = new InferenceSession(Path.Combine(directory, EncoderFile), options);
        try
        {
            decoder = new InferenceSession(Path.Combine(directory, DecoderFile), options);
            var cacheInputs = decoder.InputMetadata.Keys.Where(key => key.StartsWith(CachePrefix, StringComparison.Ordinal)).ToArray();
            decoderInputs = [.. DecoderInputs, .. cacheInputs];
            decoderOutputs = ["logits", .. cacheInputs.Select(key => "present." + key[CachePrefix.Length..])];
            crossAttention = cacheInputs.Select(key => key.Contains(".encoder.", StringComparison.Ordinal)).ToArray();
            emptyCache = OrtValue.CreateAllocatedTensorValue(OrtAllocator.DefaultInstance, TensorElementType.Float, [1, 16, 0, 64]);
        }
        catch
        {
            decoder?.Dispose();
            encoder.Dispose();
            throw;
        }
    }

    internal string Translate(string text, int sourceIndex, int targetIndex, int beamWidth, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(text) || sourceIndex == targetIndex)
            return text;

        var tokens = tokenizer.EncodeToTokens(text, out _);
        if (tokens.Count > MaxInputTokens)
            return "";

        var ids = new long[tokens.Count + 2];
        ids[0] = pieces.Length + sourceIndex;
        for (int i = 0; i < tokens.Count; i++)
            ids[i + 1] = vocabulary.GetValueOrDefault(tokens[i].Value, UnknownToken);
        ids[^1] = EndToken;

        var mask = new long[ids.Length];
        Array.Fill(mask, 1L);
        using var inputIds = OrtValue.CreateTensorValueFromMemory(ids, [1, ids.Length]);
        using var inputMask = OrtValue.CreateTensorValueFromMemory(mask, [1, mask.Length]);
        using var runOptions = new RunOptions();
        using var cancel = cancellationToken.Register(() => runOptions.Terminate = true);
        try
        {
            using var encoded = encoder.Run(runOptions, EncoderInputs, [inputIds, inputMask], EncoderOutputs);
            int limit = Math.Clamp(tokens.Count * 3 + 8, 24, MaxOutputTokens);
            return Decode(encoded[0], inputMask, targetIndex, limit, beamWidth, runOptions, cancellationToken);
        }
        catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    string Decode(OrtValue hidden, OrtValue mask, int targetIndex, int limit, int beamWidth, RunOptions options, CancellationToken cancellationToken)
    {
        var token = new long[] { EndToken };
        var useCache = new bool[1];
        using var decoderToken = OrtValue.CreateTensorValueFromMemory(token, [1, 1]);
        using var cacheBranch = OrtValue.CreateTensorValueFromMemory(useCache, [1]);
        var inputs = new OrtValue[decoderInputs.Length];
        inputs[0] = mask;
        inputs[1] = decoderToken;
        inputs[2] = hidden;
        inputs[3] = cacheBranch;
        Array.Fill(inputs, emptyCache, DecoderInputs.Length, crossAttention.Length);

        using var first = decoder.Run(options, decoderInputs, inputs, decoderOutputs);
        token[0] = pieces.Length + targetIndex;
        useCache[0] = true;
        UpdateCache(inputs, first, includeCrossAttention: true);

        return beamWidth == 1
            ? DecodeGreedy(token, inputs, limit, options, cancellationToken)
            : DecodeBeams(token, inputs, first, limit, beamWidth, options, cancellationToken);
    }

    string DecodeGreedy(long[] token, OrtValue[] inputs, int limit, RunOptions options, CancellationToken cancellationToken)
    {
        IDisposableReadOnlyCollection<OrtValue>? previous = null;
        var output = new StringBuilder();
        var generated = new List<int>(limit);
        var repeated = new HashSet<int>();
        try
        {
            for (int i = 0; i < limit; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var next = decoder.Run(options, decoderInputs, inputs, decoderOutputs);
                previous?.Dispose();
                previous = next;
                FindRepeatedTrigrams(generated, repeated);
                int id = PickToken(next[0].GetTensorDataAsSpan<float>(), repeated);
                if (id == EndToken)
                    return output.ToString().Replace('▁', ' ').Trim();

                token[0] = id;
                generated.Add(id);
                output.Append(pieces[id]);
                UpdateCache(inputs, next, includeCrossAttention: false);
            }
            return "";
        }
        finally { previous?.Dispose(); }
    }

    static void FindRepeatedTrigrams(IReadOnlyList<int> generated, HashSet<int> repeated)
    {
        // Repeated trigrams can keep decoding on one short cue until the token limit.
        repeated.Clear();
        for (int i = 0; i + 2 < generated.Count; i++)
            if (generated[i] == generated[^2] && generated[i + 1] == generated[^1])
                repeated.Add(generated[i + 2]);
    }

    void UpdateCache(OrtValue[] inputs, IReadOnlyList<OrtValue> outputs, bool includeCrossAttention)
    {
        // The cached branch returns only new decoder state. Encoder state comes from the first run.
        for (int i = 0; i < crossAttention.Length; i++)
            if (includeCrossAttention || !crossAttention[i])
                inputs[DecoderInputs.Length + i] = outputs[1 + i];
    }

    int PickToken(ReadOnlySpan<float> logits, HashSet<int> repeated)
    {
        int best = EndToken;
        for (int i = FirstTextToken; i < pieces.Length; i++)
            if (logits[i] > logits[best] && !repeated.Contains(i))
                best = i;
        return best;
    }

    public void Dispose()
    {
        emptyCache.Dispose();
        decoder.Dispose();
        encoder.Dispose();
    }
}
