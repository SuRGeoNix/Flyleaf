using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

using FlyleafLib.MediaFramework.MediaDemuxer;

namespace FlyleafLib.MediaFramework.MediaDecoder;

public unsafe partial class SubtitlesDecoder
{
    LyricsCue[] lyrics;
    internal bool HasLyrics => Volatile.Read(ref lyrics) != null;

    // FFmpeg's LRC demuxer provides sorted, timestamped UTF-8 lyric lines.
    // Keep them available for playback and paused seeks without re-reading the file.
    bool LoadLyrics()
    {
        List<LyricsCue> cues = [];
        Dictionary<long, long> timedLineStarts = [];
        demuxer.Metadata.TryGetValue(Demuxer.LyricsOffsetMetadata, out var offset);
        int.TryParse(offset, NumberStyles.Integer, CultureInfo.InvariantCulture, out int offsetMs);
        long offsetTicks = offsetMs * TimeSpan.TicksPerMillisecond;

        var packet = av_packet_alloc();
        if (packet == null)
            return false;

        var stream = SubtitlesStream.AVStream;
        var discard = stream->discard;
        stream->discard = AVDiscard.Default;
        try
        {
            int result;
            while (true)
            {
                demuxer.Interrupter.ReadRequest();
                result = av_read_frame(demuxer.FormatContext, packet);
                if (result < 0)
                    break;

                if (packet->stream_index == stream->index && packet->pts != AV_NOPTS_VALUE)
                {
                    long packetTime = av_rescale_q(packet->pts, stream->time_base, new() { Num = 1, Den = (int)TimeSpan.TicksPerSecond });
                    string text = Encoding.UTF8.GetString(new ReadOnlySpan<byte>(packet->data, packet->size));
                    text = text.TrimEnd('\0').Trim();
                    var tags = InlineLyricTimestamp().Matches(text);
                    long wordTimeAdjustment = -offsetTicks;
                    if (tags.Count > 0 && packet->pos >= 0)
                    {
                        // Repeated line timestamps share a source position. Keep the same timing within each repeat.
                        if (timedLineStarts.TryGetValue(packet->pos, out long firstTime))
                            wordTimeAdjustment += packetTime - firstTime;
                        else
                            timedLineStarts.Add(packet->pos, packetTime);
                    }

                    long timestamp = packetTime - offsetTicks;
                    var cue = tags.Count == 0 ? new LyricsCue(timestamp, text) : ParseTimedLyrics(timestamp, text, tags, wordTimeAdjustment);
                    if (cues.Count > 0 && cues[^1].Timestamp == timestamp)
                    {
                        var previous = cues[^1];
                        if (previous.Text.Length == 0)
                            cues[^1] = cue;
                        else if (cue.Text.Length > 0)
                        {
                            int textOffset = previous.Text.Length + 1;
                            // Keep highlighting on the first timed line when several lines share a timestamp.
                            var segments = previous.Segments ?? cue.Segments?.Select(segment => segment with { Start = segment.Start + textOffset }).ToArray();
                            cues[^1] = new(timestamp, previous.Text + "\n" + cue.Text, segments);
                        }
                    }
                    else
                        cues.Add(cue);
                }

                av_packet_unref(packet);
            }

            if (result != AVERROR_EOF || cues.Count == 0)
                return false;

            Volatile.Write(ref lyrics, cues.ToArray());
            demuxer.Status = Status.Ended;
            return true;
        }
        finally
        {
            stream->discard = discard;
            av_packet_free(&packet);
        }
    }

    static LyricsCue ParseTimedLyrics(long timestamp, string text, MatchCollection tags, long adjustment)
    {
        StringBuilder display = new(text.Length);
        var prefix = text.AsSpan(0, tags[0].Index);
        display.Append(prefix);
        List<LyricSegment> segments = new(tags.Count + 1);
        int prefixLength = prefix.TrimEnd().Length;
        if (prefixLength > 0)
            segments.Add(new(timestamp, 0, prefixLength));

        for (int i = 0; i < tags.Count; i++)
        {
            var tag = tags[i];
            int start = tag.Index + tag.Length;
            int end = i + 1 < tags.Count ? tags[i + 1].Index : text.Length;
            var part = text.AsSpan(start, end - start);
            var trimmedStart = part.TrimStart();
            if (display.Length == 0)
                part = trimmedStart;

            if (int.TryParse(tag.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int minutes))
            {
                int seconds = int.Parse(tag.Groups[2].ValueSpan, CultureInfo.InvariantCulture);
                long wordTime = minutes * TimeSpan.TicksPerMinute + seconds * TimeSpan.TicksPerSecond;
                long place = TimeSpan.TicksPerSecond / 10;
                foreach (char digit in tag.Groups[3].ValueSpan)
                {
                    if (place == 0)
                        break;
                    wordTime += (digit - '0') * place;
                    place /= 10;
                }

                // A trailing timestamp can mark the end of the last word.
                segments.Add(new(wordTime + adjustment, display.Length + part.Length - trimmedStart.Length, trimmedStart.TrimEnd().Length));
            }

            display.Append(part);
        }

        return new(timestamp, display.ToString().TrimEnd(), segments.OrderBy(segment => segment.Timestamp).ToArray());
    }

    internal bool TryGetLyricText(long timestamp, out string text, out (int Start, int Length)? activeSpan,
        out FlyleafLib.Plugins.TranscriptionCue translationCue)
    {
        text = "";
        activeSpan = null;
        translationCue = default;
        var cues = Volatile.Read(ref lyrics);
        if (cues == null)
            return false;

        var position = new LyricsCue(timestamp - Interlocked.Read(ref Delay), "");
        int index = Array.BinarySearch(cues, position);
        if (index < 0)
            index = ~index - 1;
        if (index < 0)
            return true;

        var cue = cues[index];
        text = cue.Text;
        translationCue = new(cue.Timestamp, index + 1 < cues.Length ? cues[index + 1].Timestamp : long.MaxValue, text);
        if (cue.Segments is { } segments)
        {
            for (int i = segments.Length - 1; i >= 0; i--)
            {
                var segment = segments[i];
                if (segment.Timestamp > position.Timestamp)
                    continue;
                if (segment.Length > 0)
                    activeSpan = (segment.Start, segment.Length);
                break;
            }
        }
        return true;
    }

    readonly record struct LyricsCue(long Timestamp, string Text, LyricSegment[] Segments = null) : IComparable<LyricsCue>
    {
        public int CompareTo(LyricsCue other) => Timestamp.CompareTo(other.Timestamp);
    }

    readonly record struct LyricSegment(long Timestamp, int Start, int Length);

    [GeneratedRegex(@"<([0-9]+):([0-5]?[0-9])(?:[.:]([0-9]+))?>", RegexOptions.CultureInvariant)]
    private static partial Regex InlineLyricTimestamp();
}
