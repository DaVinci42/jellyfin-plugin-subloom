using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.SubLoom.Subtitles;

public interface ISourceExtractor
{
    Task<bool> HasAvailableSourceAsync(
        string mediaPath,
        string targetLanguage,
        string? preferredSourceLanguage = null,
        CancellationToken cancellationToken = default);

    Task<ExtractedSourceSubtitle?> ExtractAsync(
        string mediaPath,
        string targetLanguage,
        string? preferredSourceLanguage = null,
        CancellationToken cancellationToken = default);
}

public sealed class SourceExtractor : ISourceExtractor
{
    private static readonly HashSet<string> SupportedSidecarExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".srt",
        ".ass",
        ".ssa",
        ".vtt"
    };

    private static readonly HashSet<string> SupportedTextCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "subrip",
        "srt",
        "ass",
        "ssa",
        "webvtt",
        "vtt",
        "mov_text",
        "text"
    };

    public static bool IsSupportedTextCodec(string? codec) =>
        !string.IsNullOrWhiteSpace(codec) && SupportedTextCodecs.Contains(codec.Trim());

    public static string? FormatBitmapCodecName(string? codec)
    {
        if (string.IsNullOrWhiteSpace(codec))
        {
            return null;
        }

        var trimmed = codec.Trim();
        var normalized = trimmed.ToLowerInvariant();
        return normalized switch
        {
            _ when normalized.Contains("pgs", StringComparison.Ordinal) => "PGS",
            _ when normalized.Contains("dvd", StringComparison.Ordinal) || normalized.Contains("vobsub", StringComparison.Ordinal) => "VobSub",
            _ when normalized.Contains("dvb", StringComparison.Ordinal) => "DVB",
            _ when normalized.Contains("xsub", StringComparison.Ordinal) => "XSUB",
            _ => trimmed.ToUpperInvariant()
        };
    }

    public static SourceAvailability EvaluateAvailability(
        string? mediaPath,
        IEnumerable<SubtitleTrackDescriptor> subtitleTracks,
        string targetLanguage,
        string? preferredSourceLanguage = null)
    {
        if (!string.IsNullOrWhiteSpace(mediaPath) &&
            FindBestSidecar(mediaPath, targetLanguage, preferredSourceLanguage) is not null)
        {
            return new SourceAvailability(SourceAvailabilityKind.Available);
        }

        var hasTargetOnlyText = false;
        var bitmapCodecs = new List<string>();
        var seenBitmap = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var track in subtitleTracks)
        {
            if (track.IsExternal && IsGeneratedSidecarPath(track.Path))
            {
                continue;
            }

            var isSupportedText = track.IsExternal
                ? IsSupportedExternalTrack(track)
                : IsSupportedTextCodec(track.Codec);

            if (isSupportedText)
            {
                var rawLang = ResolveTrackLanguage(track);
                if (!LanguageNormalizer.AreSameFamily(rawLang, targetLanguage))
                {
                    return new SourceAvailability(SourceAvailabilityKind.Available);
                }

                hasTargetOnlyText = true;
                continue;
            }

            if (track.IsTextSubtitleStream == false || !string.IsNullOrWhiteSpace(track.Codec))
            {
                var label = FormatBitmapCodecName(track.Codec) ?? "Bitmap";
                if (seenBitmap.Add(label))
                {
                    bitmapCodecs.Add(label);
                }
            }
        }

        if (bitmapCodecs.Count > 0)
        {
            return new SourceAvailability(SourceAvailabilityKind.BitmapOnly, string.Join("/", bitmapCodecs));
        }

        if (hasTargetOnlyText)
        {
            return new SourceAvailability(SourceAvailabilityKind.TargetLanguageOnly);
        }

        return new SourceAvailability(SourceAvailabilityKind.NoSubtitles);
    }

    private static bool IsGeneratedSidecarPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var fileName = Path.GetFileNameWithoutExtension(path);
        return fileName.Contains(".subloom", StringComparison.OrdinalIgnoreCase) ||
               fileName.Contains(".bilingual", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSupportedExternalTrack(SubtitleTrackDescriptor track)
    {
        if (!string.IsNullOrWhiteSpace(track.Path))
        {
            var ext = Path.GetExtension(track.Path);
            if (!string.IsNullOrWhiteSpace(ext))
            {
                return SupportedSidecarExtensions.Contains(ext);
            }
        }

        return IsSupportedTextCodec(track.Codec);
    }

    private static string ResolveTrackLanguage(SubtitleTrackDescriptor track)
    {
        if (!string.IsNullOrWhiteSpace(track.Language))
        {
            return track.Language;
        }

        if (track.IsExternal && !string.IsNullOrWhiteSpace(track.Path))
        {
            var name = Path.GetFileNameWithoutExtension(track.Path);
            return ExtractLanguageFromSuffix(name);
        }

        return "und";
    }

    private readonly Func<string?> _ffmpegPathProvider;
    private readonly Func<string?> _ffprobePathProvider;

    public SourceExtractor(string? ffmpegPath = null, string? ffprobePath = null)
        : this(() => ffmpegPath, () => ffprobePath)
    {
    }

    public SourceExtractor(Func<string?> ffmpegPathProvider, Func<string?> ffprobePathProvider)
    {
        _ffmpegPathProvider = ffmpegPathProvider;
        _ffprobePathProvider = ffprobePathProvider;
    }

    private string ResolveFfmpegPath()
    {
        var configured = _ffmpegPathProvider();
        return string.IsNullOrWhiteSpace(configured) ? "ffmpeg" : configured;
    }

    private string ResolveFfprobePath()
    {
        var configured = _ffprobePathProvider();
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        var ffmpeg = _ffmpegPathProvider();
        if (!string.IsNullOrWhiteSpace(ffmpeg))
        {
            var dir = Path.GetDirectoryName(ffmpeg);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                var sibling = Path.Combine(dir, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
                if (File.Exists(sibling))
                {
                    return sibling;
                }
            }
        }

        return "ffprobe";
    }

    public async Task<bool> HasAvailableSourceAsync(
        string mediaPath,
        string targetLanguage,
        string? preferredSourceLanguage = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(mediaPath) || !File.Exists(mediaPath))
        {
            return false;
        }

        if (FindBestSidecar(mediaPath, targetLanguage, preferredSourceLanguage) is not null)
        {
            return true;
        }

        var embedded = await ProbeBestEmbeddedSubtitleAsync(
            mediaPath,
            targetLanguage,
            preferredSourceLanguage,
            cancellationToken).ConfigureAwait(false);

        return embedded is not null;
    }

    public async Task<ExtractedSourceSubtitle?> ExtractAsync(
        string mediaPath,
        string targetLanguage,
        string? preferredSourceLanguage = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(mediaPath) || !File.Exists(mediaPath))
        {
            return null;
        }

        var sidecar = FindBestSidecar(mediaPath, targetLanguage, preferredSourceLanguage);
        if (sidecar is not null)
        {
            var srtContent = sidecar.Path.EndsWith(".srt", StringComparison.OrdinalIgnoreCase)
                ? await File.ReadAllTextAsync(sidecar.Path, cancellationToken).ConfigureAwait(false)
                : await ConvertToSrtViaFfmpegAsync(sidecar.Path, null, cancellationToken).ConfigureAwait(false);

            var cues = SrtParser.Parse(srtContent);
            if (cues.Count > 0)
            {
                return new ExtractedSourceSubtitle(
                    sidecar.LanguageCode,
                    cues,
                    ComputeHash(srtContent),
                    $"sidecar:{Path.GetFileName(sidecar.Path)}");
            }
        }

        var embedded = await ProbeBestEmbeddedSubtitleAsync(
            mediaPath,
            targetLanguage,
            preferredSourceLanguage,
            cancellationToken).ConfigureAwait(false);

        if (embedded is null)
        {
            return null;
        }

        var extractedSrt = await ConvertToSrtViaFfmpegAsync(
            mediaPath,
            embedded.StreamIndex,
            cancellationToken).ConfigureAwait(false);

        var embeddedCues = SrtParser.Parse(extractedSrt);
        if (embeddedCues.Count == 0)
        {
            return null;
        }

        return new ExtractedSourceSubtitle(
            embedded.LanguageCode,
            embeddedCues,
            ComputeHash(extractedSrt),
            $"embedded:stream:{embedded.StreamIndex}");
    }

    private sealed record SidecarCandidate(string Path, string LanguageCode, int Priority);

    private sealed record EmbeddedSubtitleStream(int StreamIndex, string LanguageCode, int Priority);

    private static SidecarCandidate? FindBestSidecar(
        string mediaPath,
        string targetLanguage,
        string? preferredSourceLanguage)
    {
        var directory = Path.GetDirectoryName(mediaPath);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return null;
        }

        var mediaStem = Path.GetFileNameWithoutExtension(mediaPath);
        var candidates = new List<SidecarCandidate>();

        foreach (var file in Directory.EnumerateFiles(directory))
        {
            var ext = Path.GetExtension(file);
            if (!SupportedSidecarExtensions.Contains(ext))
            {
                continue;
            }

            var fileNameWithoutExt = Path.GetFileNameWithoutExtension(file);
            if (!fileNameWithoutExt.StartsWith(mediaStem, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var suffix = fileNameWithoutExt[mediaStem.Length..];
            if (suffix.Length > 0 && suffix[0] != '.')
            {
                continue;
            }

            if (IsGeneratedSidecarPath(file))
            {
                continue;
            }

            var langCode = ExtractLanguageFromSuffix(suffix);
            if (LanguageNormalizer.AreSameFamily(langCode, targetLanguage))
            {
                continue;
            }

            var priority = ScoreLanguagePriority(langCode, preferredSourceLanguage, isSrt: ext.Equals(".srt", StringComparison.OrdinalIgnoreCase));
            candidates.Add(new SidecarCandidate(file, LanguageNormalizer.Normalize(langCode).CanonicalCode, priority));
        }

        return candidates.OrderByDescending(static candidate => candidate.Priority).FirstOrDefault();
    }

    private static string ExtractLanguageFromSuffix(string suffix)
    {
        if (string.IsNullOrWhiteSpace(suffix))
        {
            return "und";
        }

        var tokens = suffix.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var token in tokens)
        {
            if (token.Equals("default", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("forced", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("sdh", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("hi", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("cc", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var normalized = LanguageNormalizer.Normalize(token);
            if (normalized.CanonicalCode != "und")
            {
                return normalized.CanonicalCode;
            }
        }

        return "und";
    }

    private async Task<EmbeddedSubtitleStream?> ProbeBestEmbeddedSubtitleAsync(
        string mediaPath,
        string targetLanguage,
        string? preferredSourceLanguage,
        CancellationToken cancellationToken)
    {
        var args = new[]
        {
            "-v", "error",
            "-print_format", "json",
            "-show_streams",
            mediaPath
        };

        var output = await RunProcessCaptureStdoutAsync(ResolveFfprobePath(), args, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        var probe = JsonSerializer.Deserialize<FfprobeOutput>(output);
        if (probe?.Streams is not { Count: > 0 } streams)
        {
            return null;
        }

        var detectedAudioLang = preferredSourceLanguage;
        if (string.IsNullOrWhiteSpace(detectedAudioLang))
        {
            var audioLangs = streams
                .Where(static s => string.Equals(s.CodecType, "audio", StringComparison.OrdinalIgnoreCase))
                .Select(static s => (Lang: s.GetTag("language"), IsDefault: s.GetDisposition("default")))
                .Where(static a => !string.IsNullOrWhiteSpace(a.Lang))
                .ToList();

            detectedAudioLang = audioLangs.Any(static a => LanguageNormalizer.AreSameFamily(a.Lang, "en"))
                ? "en"
                : audioLangs.FirstOrDefault(static a => a.IsDefault).Lang ?? audioLangs.FirstOrDefault().Lang;
        }

        var candidates = new List<EmbeddedSubtitleStream>();
        foreach (var stream in streams)
        {
            if (!string.Equals(stream.CodecType, "subtitle", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(stream.CodecName) ||
                !SupportedTextCodecs.Contains(stream.CodecName) ||
                stream.Index is not { } streamIndex)
            {
                continue;
            }

            var rawLang = stream.GetTag("language");
            if (LanguageNormalizer.AreSameFamily(rawLang, targetLanguage))
            {
                continue;
            }

            var normalized = LanguageNormalizer.Normalize(rawLang);
            var isForced = stream.GetDisposition("forced") ||
                           (stream.GetTag("title")?.Contains("forced", StringComparison.OrdinalIgnoreCase) ?? false);
            var priority = ScoreLanguagePriority(
                normalized.CanonicalCode,
                detectedAudioLang,
                isSrt: stream.CodecName.Equals("subrip", StringComparison.OrdinalIgnoreCase));

            if (isForced)
            {
                priority -= 200;
            }

            candidates.Add(new EmbeddedSubtitleStream(streamIndex, normalized.CanonicalCode, priority));
        }

        return candidates.OrderByDescending(static candidate => candidate.Priority).FirstOrDefault();
    }

    private sealed class FfprobeOutput
    {
        [JsonPropertyName("streams")]
        public List<FfprobeStream>? Streams { get; init; }
    }

    private sealed class FfprobeStream
    {
        [JsonPropertyName("index")]
        public int? Index { get; init; }

        [JsonPropertyName("codec_type")]
        public string? CodecType { get; init; }

        [JsonPropertyName("codec_name")]
        public string? CodecName { get; init; }

        [JsonPropertyName("tags")]
        public Dictionary<string, string>? Tags { get; init; }

        [JsonPropertyName("disposition")]
        public Dictionary<string, int>? Disposition { get; init; }

        public string? GetTag(string key) =>
            Tags is not null && Tags.TryGetValue(key, out var value) ? value : null;

        public bool GetDisposition(string key) =>
            Disposition is not null && Disposition.TryGetValue(key, out var value) && value == 1;
    }

    private static int ScoreLanguagePriority(string candidateLang, string? preferredSourceLang, bool isSrt)
    {
        var score = isSrt ? 5 : 0;

        if (!string.IsNullOrWhiteSpace(preferredSourceLang) &&
            LanguageNormalizer.AreSameFamily(candidateLang, preferredSourceLang))
        {
            score += 100;
        }
        else if (LanguageNormalizer.AreSameFamily(candidateLang, "en"))
        {
            score += 50;
        }
        else if (!string.Equals(candidateLang, "und", StringComparison.OrdinalIgnoreCase))
        {
            score += 20;
        }

        return score;
    }

    private async Task<string> ConvertToSrtViaFfmpegAsync(
        string inputPath,
        int? streamIndex,
        CancellationToken cancellationToken)
    {
        var args = new List<string>
        {
            "-v", "error",
            "-i", inputPath
        };

        if (streamIndex.HasValue)
        {
            args.Add("-map");
            args.Add($"0:{streamIndex.Value}");
        }

        args.Add("-f");
        args.Add("srt");
        args.Add("pipe:1");

        return await RunProcessCaptureStdoutAsync(ResolveFfmpegPath(), args, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> RunProcessCaptureStdoutAsync(
        string fileName,
        IEnumerable<string> arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start process '{fileName}'.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var stdout = await stdoutTask.ConfigureAwait(false);
        _ = await stderrTask.ConfigureAwait(false);

        return process.ExitCode == 0 ? stdout : string.Empty;
    }

    private static string ComputeHash(string content)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexStringLower(bytes);
    }
}
