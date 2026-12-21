using Microsoft.ML.OnnxRuntime;

namespace FlyleafLib.Plugins.M2M100;

internal sealed partial class M2M100Session
{
    sealed record Beam(int[] Tokens, int LastToken, double Score, IDisposableReadOnlyCollection<OrtValue> State);
    readonly record struct Candidate(Beam Parent, int Token, IDisposableReadOnlyCollection<OrtValue> State);

    string DecodeBeams(long[] token, OrtValue[] inputs, IDisposableReadOnlyCollection<OrtValue> first, int limit,
        int width, RunOptions options, CancellationToken cancellationToken)
    {
        List<Beam> beams = [new([], (int)token[0], 0, first)];
        List<IDisposableReadOnlyCollection<OrtValue>> states = new(width), nextStates = new(width);
        var candidates = new PriorityQueue<Candidate, double>(width * 2);
        var finished = new PriorityQueue<int[], double>(width);
        var repeated = new HashSet<int>();
        try
        {
            for (int step = 0; step < limit && beams.Count > 0; step++)
            {
                candidates.Clear();
                foreach (var beam in beams)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    token[0] = beam.LastToken;
                    UpdateCache(inputs, beam.State, includeCrossAttention: false);
                    var state = decoder.Run(options, decoderInputs, inputs, decoderOutputs);
                    nextStates.Add(state);

                    FindRepeatedTrigrams(beam.Tokens, repeated);
                    var logits = state[0].GetTensorDataAsSpan<float>();
                    // Raw logits from different decoder runs are not directly comparable.
                    double offset = beam.Score - LogNormalizer(logits);
                    KeepBest(candidates, new(beam, EndToken, state), offset + logits[EndToken], width * 2);
                    for (int id = FirstTextToken; id < pieces.Length; id++)
                        if (!repeated.Contains(id))
                            KeepBest(candidates, new(beam, id, state), offset + logits[id], width * 2);
                }

                // Siblings share the state of their parent. Keep it alive until all siblings have run.
                DisposeStates(states);
                (states, nextStates) = (nextStates, states);

                beams.Clear();
                int rank = 0;
                foreach (var (candidate, score) in candidates.UnorderedItems.OrderByDescending(item => item.Priority))
                {
                    if (candidate.Token == EndToken)
                    {
                        if (rank < width && candidate.Parent.Tokens.Length > 0)
                            KeepBest(finished, candidate.Parent.Tokens, score / (step + 1), width);
                    }
                    else
                    {
                        int[] tokens = [.. candidate.Parent.Tokens, candidate.Token];
                        beams.Add(new(tokens, candidate.Token, score, candidate.State));
                        if (beams.Count == width)
                            break;
                    }
                    rank++;
                }

                // Length normalization keeps search from systematically favoring short sentences.
                if (beams.Count > 0 && finished.Count == width && finished.TryPeek(out _, out double worstFinished) &&
                    worstFinished >= beams[0].Score / (step + 1))
                    break;
            }

            if (finished.Count == 0)
                return "";
            int[] best = finished.UnorderedItems.MaxBy(item => item.Priority).Element;
            return string.Concat(best.Select(id => pieces[id])).Replace('▁', ' ').Trim();
        }
        finally
        {
            DisposeStates(states);
            DisposeStates(nextStates);
        }
    }

    static double LogNormalizer(ReadOnlySpan<float> logits)
    {
        double maximum = double.NegativeInfinity;
        foreach (float logit in logits)
            maximum = Math.Max(maximum, logit);

        double sum = 0;
        foreach (float logit in logits)
            sum += Math.Exp(logit - maximum);
        return maximum + Math.Log(sum);
    }

    static void KeepBest<T>(PriorityQueue<T, double> queue, T value, double score, int count)
    {
        if (queue.Count < count)
            queue.Enqueue(value, score);
        else if (queue.TryPeek(out _, out double worst) && score > worst)
            queue.EnqueueDequeue(value, score);
    }

    static void DisposeStates(List<IDisposableReadOnlyCollection<OrtValue>> states)
    {
        foreach (var state in states)
            state.Dispose();
        states.Clear();
    }
}
