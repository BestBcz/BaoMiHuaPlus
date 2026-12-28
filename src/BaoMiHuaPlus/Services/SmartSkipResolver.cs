using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Filmly.Helpers;
using Filmly.Services;

namespace BaoMiHuaPlus.Services;

internal readonly record struct SkipScope(bool Series, string? ItemKey, string? SeasonKey)
{
    internal static SkipScope? From(PlayRelatedInfo info)
    {
        bool series = info.MediaType == EmMediaType.EmMediaType_TVEPISODE;
        if (!series && info.MediaType != EmMediaType.EmMediaType_FILM) return null;

        if (long.TryParse(info.TmdbId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
        {
            if (!series) return new(false, $"movie:{id}", null);
            if (info.SeasonIndex >= 0 && info.EpisodeIndex > 0)
                return new(true, $"episode:{id}:{info.SeasonIndex}:{info.EpisodeIndex}",
                    $"season:{id}:{info.SeasonIndex}");
        }

        // Without reliable episode coordinates only a single file can be remembered.
        // Never use the playback URL, user-visible title or path as an identifier.
        string? file = info.Base_File_Info?.id;
        if (string.IsNullOrWhiteSpace(file) || file == "0") return new(series, null, null);
        var identity = $"{info.MediaType}\0{info.PlaySource}\0{info.MediaId}\0{file}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        return new(series, "file:" + Convert.ToHexString(hash).ToLowerInvariant(), null);
    }
}

internal readonly record struct SkipOffer(SkipRange Range, bool Automatic, bool Native);

internal static class SmartSkipResolver
{
    internal const int TailSeconds = 5;

    internal static SkipRange? ReadNative(PlaybackSkipService service, double position, double duration)
    {
        if (service.CurrentConfig is not { } config) return null;
        SkipRange? result = null;
        if (service.IsIntroTime(position))
            result = new(SkipPart.Intro, config.intro_start, service.IntroEndTime);
        else if (service.IsOutroTime(position, (long)duration))
        {
            // 1.2.6 uses whole seconds and a strict remaining < relative_end.
            // A 30-second outro on a 100-second episode is first offered at 71.
            double firstEligible = config.relative_end is > 0
                ? (long)duration - config.relative_end.Value + 1
                : config.outro_start;
            result = new(SkipPart.Outro, Math.Max(config.outro_start, firstEligible), service.OutroEndTime);
        }
        return ReferenceEquals(service.CurrentConfig, config) ? result : null;
    }

    internal static bool IsValidRule(SkipRule rule, double duration)
    {
        if (!rule.IsValid || !double.IsFinite(duration) || duration <= TailSeconds) return false;
        if (rule.IntroEnd > duration - TailSeconds) return false;
        if (rule.OutroStartRemaining == 0) return true;
        return rule.OutroStartRemaining < duration &&
            rule.OutroStartRemaining > Math.Max(TailSeconds, rule.OutroEndRemaining) &&
            rule.IntroEnd < duration - rule.OutroStartRemaining;
    }

    // A visible host button always owns the manual action. Only add a cancellable
    // countdown to a recognized native range when series automation is opted in.
    internal static SkipOffer? Resolve(SmartSkipSettings settings, SkipScope scope, double position,
        double duration, bool hostVisible, SkipRange? native)
    {
        if (!settings.Enabled || !double.IsFinite(position) || position < 0 || position >= duration)
            return null;
        bool automatic = scope.Series && settings.AutoSeries;
        if (hostVisible)
        {
            if (!automatic || native is not { } marker) return null;
            if (!double.IsFinite(marker.End) || marker.End > duration) return null;
            marker = marker with { End = Math.Min(marker.End, duration - TailSeconds) };
            return marker.IsValid(duration) && position >= marker.Start && position < marker.End
                ? new(marker, true, true) : null;
        }

        if (scope.ItemKey == null) return null;
        var rule = settings.GetRule(scope.ItemKey) ??
            (scope.SeasonKey != null ? settings.GetRule(scope.SeasonKey) : null);
        if (rule == null || !IsValidRule(rule, duration)) return null;
        if ((scope.Series || settings.MovieIntro) && position >= rule.IntroStart && position < rule.IntroEnd)
            return new(new(SkipPart.Intro, rule.IntroStart, rule.IntroEnd), automatic, false);
        double start = duration - rule.OutroStartRemaining;
        double end = duration - Math.Max(TailSeconds, rule.OutroEndRemaining);
        return position >= start && position < end
            ? new(new(SkipPart.Outro, start, end), automatic, false) : null;
    }
}
