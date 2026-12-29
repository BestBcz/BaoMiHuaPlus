using Filmly;
using Filmly.Contracts.Services;
using Filmly.Helpers;

namespace BaoMiHuaPlus.Services;

internal static class PosterDetails
{
    internal const int CacheMilliseconds = 30_000;
    private readonly record struct Key(string Account, bool Series, string Id, string? FileId);
    private sealed record Entry(Task<PosterData?> Result, long Started);
    private static readonly Dictionary<Key, Entry> Cache = new();
    private static readonly SemaphoreSlim Slots = new(2);
    private static readonly AsyncLocal<bool> Request = new();
    internal static bool IsPosterRequest => Request.Value;

    private static string? CurrentAccount()
    {
        var local = App.GetService<ILocalSettingsService>();
        return local.IsUerAccountLogged ? local.UserAccountId : null;
    }

    // Called from the card's UI thread. The native API has no cancellation
    // parameter, so cancel queued work and check the binding again on return.
    internal static async Task<PosterData?> Find(string id, bool series, string? fileId,
        Func<bool> visible, CancellationToken token)
    {
        if (!LibraryCatalog.ValidKey((series ? "3:" : "2:") + id)) return null;
        await Task.Delay(200, token);
        if (!visible()) return null;
        var account = CurrentAccount();
        if (string.IsNullOrEmpty(account)) return null;
        var key = new Key(account, series, id, fileId);
        await Slots.WaitAsync(token);
        try
        {
            if (!visible() || account != CurrentAccount()) return null;
            Entry entry;
            lock (Cache)
            {
                long now = Environment.TickCount64;
                if (!Cache.TryGetValue(key, out var existing) ||
                    (existing.Result.IsCompleted && now - existing.Started >= CacheMilliseconds))
                {
                    if (Cache.Count >= 256)
                        Cache.Remove(Cache.Where(p => p.Value.Result.IsCompleted).MinBy(p => p.Value.Started).Key);
                    Cache[key] = entry = new(Fetch(key, visible), now);
                }
                else entry = existing;
            }
            var result = await entry.Result;
            return !token.IsCancellationRequested && account == CurrentAccount() ? result : null;
        }
        finally { Slots.Release(); }
    }

    private static async Task<PosterData?> Fetch(Key key, Func<bool> visible)
    {
        Request.Value = true;
        try
        {
            var timeout = TimeSpan.FromSeconds(8);
            if (!key.Series)
            {
                var movie = await NtHelper.Query_MoviesDetails(key.Id).WaitAsync(timeout);
                return movie?.code == 0 ? PosterData.FromMovie(movie.data, key.Id, key.FileId) : null;
            }

            var tv = await NtHelper.Query_TVSeriesDetails(key.Id).WaitAsync(timeout);
            if (tv?.code != 0 || tv.data?.tmdb_id != key.Id) return null;
            var data = tv.data;
            int season = data.last_played_season is > 0 ? data.last_played_season.Value :
                data.seasons?.FirstOrDefault(s => s?.index > 0)?.index ??
                data.season_index_list?.FirstOrDefault(n => n > 0) ?? 0;
            if (season <= 0) return null;
            var first = PosterData.FromSeries(data, key.Id, key.FileId, season);
            if (first?.File != null || !visible() || key.Account != CurrentAccount()) return first;

            // Some responses contain only the season headers. Load at most
            // the selected season, never scan the series to populate a poster.
            try
            {
                var extra = await NtHelper.Query_TVSeriesSeasonEpisodeList(key.Id, season).WaitAsync(timeout);
                return extra?.code == 0 && extra.data != null
                    ? PosterData.FromSeries(data, key.Id, key.FileId, season, extra.data) ?? first : first;
            }
            catch (Exception) { return first; } // Keep the episode even if the lazy file list fails.
        }
        catch (Exception) { return null; }
        finally { Request.Value = false; }
    }
}
