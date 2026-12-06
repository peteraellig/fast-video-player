using FFmpeg.AutoGen;

namespace CuePlayer;

/// <summary>What a media file holds, read from its header by FFmpeg (no decoding): length, audio tracks, video yes/no.</summary>
internal sealed unsafe record MediaInfo(long DurationMs, List<int> AudioChannels, bool HasVideo, string Tracks)
{
    /// <summary>Null = the file could not be opened / its streams not read (busy drive, NAS, not a media file).</summary>
    public static MediaInfo? Read(string path)
    {
        _ = FfmpegAudio.Status;   // sets ffmpeg.RootPath
        if (!FfmpegAudio.Available) return null;
        AVFormatContext* fmt = null;
        try
        {
            if (ffmpeg.avformat_open_input(&fmt, path, null, null) < 0) return null;
            if (ffmpeg.avformat_find_stream_info(fmt, null) < 0) return null;
            var audio = new List<int>();
            var desc = new List<string>();
            bool video = false;
            long dur = fmt->duration > 0 ? fmt->duration / 1000 : 0;
            for (int i = 0; i < fmt->nb_streams; i++)
            {
                var st = fmt->streams[i];
                var p = st->codecpar;
                string codec = ffmpeg.avcodec_get_name(p->codec_id);
                if (p->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO)
                {
                    int ch = Math.Max(1, p->ch_layout.nb_channels);
                    audio.Add(ch);
                    desc.Add($"audio {codec} {p->sample_rate} Hz {ch} ch");
                }
                else if (p->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO && (st->disposition & ffmpeg.AV_DISPOSITION_ATTACHED_PIC) == 0)
                {
                    video = true;
                    var r = st->avg_frame_rate.num > 0 ? st->avg_frame_rate : st->r_frame_rate;
                    desc.Add($"video {codec} {p->width}x{p->height} {r.num}/{r.den}");
                    if (dur == 0 && st->duration > 0) dur = (long)(st->duration * ffmpeg.av_q2d(st->time_base) * 1000);
                }
            }
            return new MediaInfo(dur, audio, video, string.Join(", ", desc));
        }
        catch { return null; }
        finally { if (fmt != null) ffmpeg.avformat_close_input(&fmt); }
    }
}
